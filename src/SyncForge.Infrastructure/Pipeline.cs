using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Storage.Queues;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SyncForge.Core;

namespace SyncForge.Infrastructure;

public record WorkItem(Guid TransactionId, int Generation);
public record Accepted(Guid Id, TransactionStatus Status, bool Duplicate);

public class Pipeline(SyncDb db, PayloadStore payloads, QueueClient queue, ILogger<Pipeline> logger)
{
    private const int MaxAttempts = 4;
    public const string DuplicateReceipt = "Duplicate receipt ignored";

    public async Task<Accepted> Ingest(Guid partnerId, DocumentType type, byte[] bytes, string actor,
        CancellationToken cancel, bool test = false)
    {
        var partner = await db.Partners.FindAsync([partnerId], cancel);
        if (partner is null || (!partner.Active && !test) || !partner.DocumentTypes.Contains(type))
            throw new DocumentException("partner.configuration", "partnerId", "Select a partner enabled for this document type.");
        var format = Documents.Detect(Documents.Text(bytes));
        if (partner.InputFormat is { } expected && format != expected)
            throw new DocumentException("partner.format", "format", "Input format is disabled for this partner.");
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var existing = test ? null : await Existing();
        if (existing is not null) return await AcknowledgeDuplicate(existing);

        var transaction = new IntegrationTransaction
        {
            PartnerId = partnerId, Type = type, Format = format, Hash = hash, IsTest = test, Status = TransactionStatus.Received
        };
        transaction.Original = await payloads.Put($"original/{partnerId}/{type}/{hash}", bytes, cancel);
        db.Transactions.Add(transaction);
        Schedule(transaction);
        Audit(transaction.Id, actor, test ? "Onboarding test received" : "Transaction received");
        try { await db.SaveChangesAsync(cancel); }
        catch (DbUpdateException ex) when (!test && ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.ChangeTracker.Clear();
            existing = await Existing();
            if (existing is null) throw;
            return await AcknowledgeDuplicate(existing);
        }
        return new(transaction.Id, transaction.Status, false);

        async Task<Accepted> AcknowledgeDuplicate(IntegrationTransaction receipt)
        {
            Audit(receipt.Id, actor, DuplicateReceipt);
            await db.SaveChangesAsync(cancel);
            return new(receipt.Id, receipt.Status, true);
        }

        Task<IntegrationTransaction?> Existing() => db.Transactions.AsNoTracking().FirstOrDefaultAsync(
            t => !t.IsTest && t.PartnerId == partnerId && t.Type == type && t.Hash == hash, cancel);
    }

    public async Task Dispatch(CancellationToken cancel)
    {
        await queue.CreateIfNotExistsAsync(cancellationToken: cancel);
        var now = DateTimeOffset.UtcNow;
        var due = await db.Outbox.AsNoTracking().Where(m => m.SentAt == null && m.DueAt <= now)
            .OrderBy(m => m.DueAt).Take(50).ToListAsync(cancel);
        foreach (var item in due)
        {
            await queue.SendMessageAsync(JsonSerializer.Serialize(new WorkItem(item.TransactionId, item.Generation)), cancel);
            await db.Outbox.Where(m => m.Id == item.Id).ExecuteUpdateAsync(
                setters => setters.SetProperty(m => m.SentAt, DateTimeOffset.UtcNow), cancel);
            await db.Transactions.Where(t => t.Id == item.TransactionId && t.Generation == item.Generation &&
                t.Status == TransactionStatus.Received).ExecuteUpdateAsync(
                setters => setters.SetProperty(t => t.Status, TransactionStatus.Queued), cancel);
        }
    }

    public async Task Recover(CancellationToken cancel)
    {
        var now = DateTimeOffset.UtcNow;
        var expired = await db.Transactions.Where(t => t.Status == TransactionStatus.Processing && t.LeaseUntil < now)
            .Take(50).ToListAsync(cancel);
        foreach (var transaction in expired)
        {
            var attempt = await db.Attempts.SingleOrDefaultAsync(a => a.TransactionId == transaction.Id &&
                a.Generation == transaction.Generation && a.Number == transaction.Attempts, cancel);
            if (attempt is not null)
            {
                attempt.Outcome = "Lease expired";
                attempt.FinishedAt = now;
            }
            FailOrSchedule(transaction, "processing.lease", "Processing lease expired.");
        }
        try { await db.SaveChangesAsync(cancel); }
        catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); }
    }

    public async Task Process(WorkItem message, CancellationToken cancel)
    {
        var claim = await Claim(message, cancel);
        if (claim is null) return;
        var (transaction, attempt) = claim.Value;

        using var activity = IntegrationTelemetry.Activity.StartActivity("document.process");
        activity?.SetTag("transaction.id", transaction.Id.ToString());
        activity?.SetTag("document.type", transaction.Type.ToString());
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = transaction.Id });
        var timer = Stopwatch.StartNew();
        X12Result? interchange = null;
        try
        {
            var partner = await db.Partners.FindAsync([transaction.PartnerId], cancel)
                ?? throw new InvalidOperationException("Missing partner.");
            var source = Documents.Text(await payloads.Get(transaction.Original, cancel));
            JsonObject document;
            if (transaction.Format == Format.X12)
            {
                var parsed = X12.Parse(source, transaction.Type, out interchange);
                document = Documents.Validate(parsed.Canonical, transaction.Type);
            }
            else
            {
                var parsed = Documents.Parse(source, transaction.Format, transaction.Type);
                var approved = await db.Mappings.AsNoTracking().Where(m => m.PartnerId == transaction.PartnerId &&
                    m.Type == transaction.Type && m.Format == transaction.Format &&
                    (transaction.MappingId == null ? m.Active : m.Id == transaction.MappingId)).FirstOrDefaultAsync(cancel);
                if (approved is null)
                {
                    Finish(TransactionStatus.AwaitingMappingApproval);
                    return;
                }
                transaction.MappingId = approved.Id;
                document = Mapping.Apply(parsed, transaction.Type,
                    JsonSerializer.Deserialize<MappingRule[]>(approved.Rules, Documents.Json)!);
            }
            foreach (var field in partner.RequiredFields.Where(Mapping.Targets(transaction.Type).Contains))
            {
                var values = Mapping.Read(document, field).ToArray();
                if (values.Length == 0 || values.Any(value => string.IsNullOrWhiteSpace(value?.ToString())))
                    throw new DocumentException("partner.required", field, "The trading partner requires this field.");
            }
            transaction.BusinessId = (document["orderId"] ?? document["shipmentId"] ?? document["invoiceId"] ?? document["transactionControl"])?.ToString();
            if (transaction.Type is DocumentType.Shipment or DocumentType.Invoice)
            {
                transaction.BusinessId = (document["shipmentId"] ?? document["invoiceId"])?.ToString();
                transaction.RelatedOrderId = document["orderId"]?.ToString();
            }
            var path = $"{transaction.Id}/{transaction.Generation}";
            transaction.Canonical = await Save($"canonical/{path}.json", document.ToJsonString());
            if (interchange is not null && transaction.Type != DocumentType.Acknowledgment)
                await SaveAck(true);
            else
            {
                transaction.OutboundFormat = partner.OutputFormat;
                transaction.Outbound = await Save($"outbound/{path}.{partner.OutputFormat.ToString().ToLowerInvariant()}",
                    DocumentOutput.Write(document, partner.OutputFormat));
            }
            transaction.Errors = null;
            Finish(!transaction.IsTest && partner.Protocol == Protocol.Sftp ? TransactionStatus.DeliveryPending : TransactionStatus.Processed);
        }
        catch (DocumentException ex)
        {
            transaction.Errors = JsonSerializer.Serialize(ex.Issues, Documents.Json);
            if (interchange is not null && transaction.Type != DocumentType.Acknowledgment)
            {
                try { await SaveAck(false); }
                catch (RequestFailedException storageFailure) when (Transient(storageFailure))
                {
                    FailOrSchedule(transaction, "storage.unavailable", "Acknowledgment storage was temporarily unavailable.");
                    return;
                }
            }
            Finish(TransactionStatus.ValidationFailed);
        }
        catch (Exception ex) when (Transient(ex))
        {
            logger.LogWarning("Transient document processing failure ({FailureType})", ex.GetType().Name);
            var database = ex is SqlException;
            FailOrSchedule(transaction, database ? "database.unavailable" : "storage.unavailable",
                database ? "Temporary database error." : "Temporary storage or network error.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Unexpected document processing failure ({FailureType})", ex.GetType().Name);
            transaction.Errors = JsonSerializer.Serialize(new[] { new ValidationIssue("processing.failed", "", "An unexpected processing error occurred.") }, Documents.Json);
            Finish(TransactionStatus.Failed);
        }
        finally
        {
            if (!cancel.IsCancellationRequested)
            {
                transaction.ProcessingMs = timer.ElapsedMilliseconds;
                IntegrationTelemetry.ProcessingDuration.Record(timer.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("status", transaction.Status.ToString()));
                attempt.Outcome = transaction.Status == TransactionStatus.Received ? "Retry scheduled" : transaction.Status.ToString();
                attempt.FinishedAt = DateTimeOffset.UtcNow;
                Audit(transaction.Id, "worker", attempt.Outcome);
                try { await db.SaveChangesAsync(cancel); }
                catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); }
            }
        }

        Task<string> Save(string name, string content) => payloads.Put(name, Encoding.UTF8.GetBytes(content), cancel);
        async Task SaveAck(bool accepted)
        {
            var hash = SHA256.HashData(transaction.Id.ToByteArray());
            var control = (BitConverter.ToUInt32(hash) % 999999999 + 1).ToString("D9", System.Globalization.CultureInfo.InvariantCulture);
            transaction.OutboundFormat = Format.X12;
            transaction.Outbound = await Save($"outbound/{transaction.Id}/{transaction.Generation}/ack.edi", X12.Acknowledge(interchange!, accepted, transaction.CreatedAt, control));
        }
        void Finish(TransactionStatus status)
        {
            transaction.Status = status;
            transaction.LeaseUntil = null;
            transaction.Lease = null;
            transaction.UpdatedAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task<(IntegrationTransaction Transaction, ProcessingAttempt Attempt)?> Claim(WorkItem message, CancellationToken cancel)
    {
        // Commit the lease and its attempt together. The predicate accepts either side of dispatch's Received → Queued update.
        await using var claim = await db.Database.BeginTransactionAsync(cancel);
        var lease = Guid.NewGuid();
        var until = DateTimeOffset.UtcNow.AddMinutes(10);
        var claimed = await db.Transactions.Where(t => t.Id == message.TransactionId && t.Generation == message.Generation &&
                (t.Status == TransactionStatus.Received || t.Status == TransactionStatus.Queued))
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Status, TransactionStatus.Processing)
                .SetProperty(t => t.Lease, lease).SetProperty(t => t.LeaseUntil, until)
                .SetProperty(t => t.Attempts, t => t.Attempts + 1), cancel);
        if (claimed == 0) return null;

        // A dispatch or recovery earlier in this scope may have tracked the row before the SQL update.
        var transaction = db.Transactions.Local.FirstOrDefault(t => t.Id == message.TransactionId);
        if (transaction is null)
            transaction = await db.Transactions.SingleAsync(t => t.Id == message.TransactionId, cancel);
        else
            await db.Entry(transaction).ReloadAsync(cancel);
        var attempt = new ProcessingAttempt
        {
            TransactionId = transaction.Id, Generation = transaction.Generation, Number = transaction.Attempts
        };
        db.Attempts.Add(attempt);
        await db.SaveChangesAsync(cancel);
        await claim.CommitAsync(cancel);
        return (transaction, attempt);
    }

    public void Replay(IntegrationTransaction transaction, string actor)
    {
        if (transaction.Status is not (TransactionStatus.ValidationFailed or TransactionStatus.Failed or
            TransactionStatus.DeadLettered or TransactionStatus.AwaitingMappingApproval))
            throw new DocumentException("transaction.state", "status", "Only failed or awaiting-mapping transactions can be replayed.");
        if (transaction is { Status: TransactionStatus.DeadLettered, DeliveryDeadLetterFrom: { } prior, Outbound: not null })
        {
            transaction.Status = prior;
            transaction.DeliveryDeadLetterFrom = null;
            transaction.DeliveryErrorCode = null;
            transaction.DeliveryAttempts = 0;
            transaction.NextDeliveryAt = null;
            transaction.UpdatedAt = DateTimeOffset.UtcNow;
            Audit(transaction.Id, actor, "Outbound delivery replay requested");
            return;
        }
        if (transaction.Outbound is not null && transaction.OutboundFormat == Format.X12)
            throw new DocumentException("transaction.acknowledged", "status", "Submit a corrected interchange after an acknowledgment has been generated.");
        transaction.Generation++;
        transaction.Attempts = 0;
        transaction.Errors = null;
        transaction.Canonical = null;
        transaction.Outbound = null;
        transaction.OutboundFormat = null;
        transaction.MappingId = null;
        Schedule(transaction);
        Audit(transaction.Id, actor, "Replay requested");
    }

    public void Audit(Guid id, string actor, string action) => db.Audit.Add(new AuditEvent
    {
        SubjectId = id, Actor = actor, Action = action
    });

    private void Schedule(IntegrationTransaction transaction, TimeSpan delay = default)
    {
        transaction.Status = TransactionStatus.Received;
        transaction.UpdatedAt = DateTimeOffset.UtcNow;
        db.Outbox.Add(new OutboxMessage
        {
            TransactionId = transaction.Id, Generation = transaction.Generation, DueAt = DateTimeOffset.UtcNow.Add(delay)
        });
    }

    private void FailOrSchedule(IntegrationTransaction transaction, string code, string reason)
    {
        transaction.Lease = null;
        transaction.LeaseUntil = null;
        transaction.UpdatedAt = DateTimeOffset.UtcNow;
        transaction.Errors = JsonSerializer.Serialize(new[] { new ValidationIssue(code, "", reason) }, Documents.Json);
        transaction.Canonical = null;
        transaction.Outbound = null;
        if (transaction.Attempts < MaxAttempts)
        {
            transaction.Generation++;
            Schedule(transaction, RetryDelay(transaction.Attempts));
        }
        else transaction.Status = TransactionStatus.DeadLettered;
    }

    internal static TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Pow(2, attempt) * 5 * (1 + Random.Shared.NextDouble() * 0.25));

    private static bool Transient(Exception ex) =>
        ex is RequestFailedException { Status: 0 or 408 or 429 or >= 500 } or HttpRequestException or TimeoutException or SqlException { IsTransient: true };
}
