using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Azure.Functions.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SyncForge.Core;
using SyncForge.Infrastructure;

public class Triggers(Pipeline pipeline, SyncDb db, SftpExchange sftp, PayloadStore payloads, ILogger<Triggers> logger)
{
    [Function("DispatchOutbox")]
    public async Task Dispatch([TimerTrigger("*/5 * * * * *")] TimerInfo timer, CancellationToken cancel)
    {
        await pipeline.Recover(cancel);
        await pipeline.Dispatch(cancel);
        await payloads.Put("operations/worker-heartbeat", Encoding.UTF8.GetBytes(DateTimeOffset.UtcNow.ToString("O")), cancel);
    }

    private static readonly JsonSerializerOptions WorkItemJson = new()
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false
    };

    [Function("ProcessDocument")]
    public Task Process([QueueTrigger(InfrastructureSetup.QueueName)] string message, CancellationToken cancel)
    {
        WorkItem? item;
        try { item = JsonSerializer.Deserialize<WorkItem>(message, WorkItemJson); }
        catch (JsonException)
        {
            // The Functions host logs thrown exceptions. JSON errors can contain untrusted property names.
            throw new JsonException("Queue work item is invalid.");
        }
        if (item is null || item.TransactionId == Guid.Empty || item.Generation < 0)
            throw new JsonException("Queue work item is invalid.");
        return pipeline.Process(item, cancel);
    }

    [Function("PollSftp")]
    public Task Poll([TimerTrigger("%SftpSchedule%")] TimerInfo timer, CancellationToken cancel) => sftp.Poll(cancel);

    [Function("BlobInbox")]
    public async Task Blob([BlobTrigger("syncforge-inbox/{partnerId}/{documentType}/{name}")] Stream stream,
        string partnerId, string documentType, string name, CancellationToken cancel)
    {
        if (!Guid.TryParse(partnerId, out var id) || !Enum.TryParse<DocumentType>(documentType, true, out var type) ||
            !Enum.IsDefined(type)) return;
        if (stream.CanSeek && stream.Length > Documents.MaxBytes)
        {
            logger.LogWarning("Blob inbox rejected an oversized payload for partner {PartnerId}", id);
            return;
        }
        var isBlob = await db.Partners.AnyAsync(p => p.Id == id && p.Protocol == Protocol.Blob, cancel);
        if (!isBlob) return;
        using var content = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancel)) > 0)
        {
            if (content.Length + read > Documents.MaxBytes)
            {
                logger.LogWarning("Blob inbox rejected an oversized payload for partner {PartnerId}", id);
                return;
            }
            await content.WriteAsync(buffer.AsMemory(0, read), cancel);
        }
        try { await pipeline.Ingest(id, type, content.ToArray(), "blob", cancel); }
        catch (DocumentException ex)
        {
            logger.LogWarning("Blob inbox rejected partner {PartnerId} with codes {ErrorCodes}", id,
                string.Join(",", ex.Issues.Select(issue => issue.Code)));
        }
    }

    [Function("PoisonDocument")]
    public async Task Poison([QueueTrigger(InfrastructureSetup.QueueName + "-poison")] string message, CancellationToken cancel)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        await payloads.Put($"operations/poison/{hash}.txt", bytes, cancel);
        WorkItem? item;
        try
        {
            // A rejected envelope can still contain a valid identity. Required members prevent default-generation attribution.
            item = JsonSerializer.Deserialize<WorkItem>(message, new JsonSerializerOptions
            { RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            logger.LogWarning("Uncorrelated poison message archived under hash {MessageHash}", hash);
            return;
        }
        if (item is null || item.TransactionId == Guid.Empty || item.Generation < 0) return;
        var transaction = await db.Transactions.FindAsync([item.TransactionId], cancel);
        if (transaction is null || transaction.Generation != item.Generation ||
            transaction.Status is not (TransactionStatus.Queued or TransactionStatus.Received)) return;
        transaction.Status = TransactionStatus.DeadLettered;
        transaction.UpdatedAt = DateTimeOffset.UtcNow;
        transaction.Errors = JsonSerializer.Serialize(new[] { new ValidationIssue("queue.poison", "", "Queue delivery limit exceeded.") }, Documents.Json);
        pipeline.Audit(transaction.Id, "worker", "Poison message received");
        logger.LogWarning("Poison message {MessageHash} correlated to {CorrelationId}", hash, item.TransactionId);
        await db.SaveChangesAsync(cancel);
    }
}
