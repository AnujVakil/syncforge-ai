using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using SyncForge.Core;

namespace SyncForge.Infrastructure;

public class SftpExchange(SyncDb db, Pipeline pipeline, PayloadStore payloads, IConfiguration configuration,
    ILogger<SftpExchange> logger)
{
    public async Task Poll(CancellationToken cancel)
    {
        var partners = await db.Partners.Where(p => p.Active && p.Protocol == Protocol.Sftp)
            .AsNoTracking().ToListAsync(cancel);
        foreach (var partner in partners)
        {
            try { await Exchange(partner, cancel); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
                logger.LogWarning("SFTP exchange failed for partner {PartnerId} ({FailureType})", partner.Id, ex.GetType().Name);
            }
        }
    }

    private async Task Exchange(TradingPartner partner, CancellationToken cancel)
    {
        var settings = configuration.GetSection($"Sftp:{partner.EndpointKey}");
        var deliveries = await db.Transactions.Where(t => t.PartnerId == partner.Id && !t.IsTest && t.Outbound != null &&
            !t.OutboundDelivered && (t.Status == TransactionStatus.DeliveryPending || t.Status == TransactionStatus.ValidationFailed) &&
            (t.NextDeliveryAt == null || t.NextDeliveryAt <= DateTimeOffset.UtcNow))
            .OrderBy(t => t.NextDeliveryAt).ThenBy(t => t.CreatedAt).Take(30).Select(t => t.Id).ToListAsync(cancel);

        var connection = await Connect(settings, cancel);
        using var client = connection.Client;
        var outbound = Directory(settings, "Outbound", "/upload/outbound");
        foreach (var id in deliveries) await Deliver(id, client, outbound, connection.PermanentError, cancel);
        if (client is null) return;
        var inbound = Directory(settings, "Inbound", "/upload/inbound");
        var archive = Directory(settings, "Archive", "/upload/archive");
        var error = Directory(settings, "Error", "/upload/error");
        if (inbound is null || archive is null || error is null) throw new InvalidOperationException("Invalid SFTP inbox directories.");
        foreach (var dir in new[] { inbound, archive, error }.Distinct())
            if (!client.Exists(dir)) client.CreateDirectory(dir);

        foreach (var file in client.ListDirectory(inbound).Where(f => f.IsRegularFile && !f.IsSymbolicLink &&
            SafeName(f.Name) && !f.Name.EndsWith(".part", StringComparison.Ordinal)).Take(30))
        {
            cancel.ThrowIfCancellationRequested();
            var destination = archive;
            try
            {
                if (file.Length is <= 0 or > Documents.MaxBytes) throw new DocumentException("file.size", "", "Payload size is invalid.");
                using var download = client.OpenRead(file.FullName);
                var bytes = new byte[Documents.MaxBytes + 1];
                var count = 0;
                while (count < bytes.Length)
                {
                    var read = await download.ReadAsync(bytes.AsMemory(count), cancel);
                    if (read == 0) break;
                    count += read;
                }
                var payload = bytes[..count];
                var type = SelectType(file.Name, Documents.Text(payload), partner.DocumentTypes);
                await pipeline.Ingest(partner.Id, type, payload, "sftp", cancel);
            }
            catch (DocumentException) { destination = error; }
            client.RenameFile(file.FullName, $"{destination}/{Guid.NewGuid():N}-{file.Name}");
        }

    }

    private async Task Deliver(Guid id, SftpClient? client, string? outbound, string? connectionError, CancellationToken cancel)
    {
        const int maxAttempts = 4;
        var transaction = await db.Transactions.SingleOrDefaultAsync(t => t.Id == id, cancel);
        var now = DateTimeOffset.UtcNow;
        if (transaction is null || transaction.OutboundDelivered || transaction.NextDeliveryAt > now ||
            transaction.Status is not (TransactionStatus.DeliveryPending or TransactionStatus.ValidationFailed)) return;

        if (transaction.DeliveryAttempts >= maxAttempts)
        {
            DeadLetter("delivery.interrupted");
            await Save();
            return;
        }

        transaction.DeliveryAttempts++;
        // Reserve this attempt before sending. An interrupted attempt becomes due after the reservation expires.
        transaction.NextDeliveryAt = now.AddMinutes(5);
        if (!await Save()) return;

        if (connectionError is not null)
        {
            DeadLetter(connectionError);
            await Save();
            return;
        }
        try
        {
            if (outbound is null) throw new InvalidOperationException("Invalid outbound directory.");
            if (client is not { IsConnected: true }) throw new IOException("SFTP connection unavailable.");
            if (!client.Exists(outbound)) client.CreateDirectory(outbound);
            var extension = transaction.OutboundFormat == Format.X12 ? "edi" : transaction.OutboundFormat!.Value.ToString().ToLowerInvariant();
            var name = $"{outbound}/{id:N}.{extension}";
            if (!client.Exists(name))
            {
                using var stream = new MemoryStream(await payloads.Get(transaction.Outbound!, cancel));
                var temporary = $"{name}.{Guid.NewGuid():N}.part";
                try
                {
                    client.UploadFile(stream, temporary, canOverride: false);
                    client.RenameFile(temporary, name);
                }
                finally
                {
                    try { if (client.IsConnected && client.Exists(temporary)) client.DeleteFile(temporary); }
                    catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or IOException)
                    { logger.LogWarning("Could not remove staged SFTP output for {TransactionId}", id); }
                }
            }
            if (transaction.Status == TransactionStatus.DeliveryPending) transaction.Status = TransactionStatus.Delivered;
            transaction.OutboundDelivered = true;
            transaction.NextDeliveryAt = null;
            transaction.DeliveryErrorCode = null;
            pipeline.Audit(id, "sftp", "Outbound file delivered");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var permanent = ex is Renci.SshNet.Common.SftpPermissionDeniedException or InvalidOperationException
                or Azure.RequestFailedException { Status: 404 };
            var code = permanent ? "delivery.configuration" : "delivery.unavailable";
            if (permanent || transaction.DeliveryAttempts >= maxAttempts) DeadLetter(code);
            else
            {
                transaction.DeliveryErrorCode = code;
                transaction.NextDeliveryAt = DateTimeOffset.UtcNow.Add(Pipeline.RetryDelay(transaction.DeliveryAttempts));
                pipeline.Audit(id, "sftp", $"Delivery retry scheduled ({code})");
            }
            logger.LogWarning("Outbound delivery failed for {TransactionId} ({FailureType})", id, ex.GetType().Name);
        }
        await Save();

        void DeadLetter(string code)
        {
            transaction.DeliveryDeadLetterFrom = transaction.Status;
            transaction.Status = TransactionStatus.DeadLettered;
            transaction.DeliveryErrorCode = code;
            transaction.NextDeliveryAt = null;
            pipeline.Audit(id, "sftp", $"Delivery dead-lettered ({code})");
        }

        async Task<bool> Save()
        {
            transaction.UpdatedAt = DateTimeOffset.UtcNow;
            try { await db.SaveChangesAsync(cancel); return true; }
            catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); return false; }
        }
    }

    private async Task<(SftpClient? Client, string? PermanentError)> Connect(IConfiguration settings, CancellationToken cancel)
    {
        if (settings["Host"] is not { Length: > 0 } host || settings["Username"] is not { Length: > 0 } user ||
            settings["HostKeySha256"] is not { Length: > 0 } fingerprint) return (null, "delivery.configuration");
        var port = int.TryParse(settings["Port"], out var configuredPort) ? configuredPort : 22;
        SftpClient? client = null;
        var rejectedHostKey = false;
        try
        {
            using var key = settings["PrivateKeyPath"] is { } path ? new PrivateKeyFile(path, settings["Passphrase"]) : null;
            client = key is null
                ? new SftpClient(host, port, user, settings["Password"] ?? throw new InvalidOperationException("SFTP authentication is required."))
                : new SftpClient(host, port, user, key);
            client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(10);
            client.OperationTimeout = TimeSpan.FromSeconds(15);
            client.HostKeyReceived += (_, args) =>
            {
                var actual = Convert.ToBase64String(SHA256.HashData(args.HostKey)).TrimEnd('=');
                args.CanTrust = fingerprint == $"SHA256:{actual}";
                rejectedHostKey = !args.CanTrust;
            };
            await client.ConnectAsync(cancel);
            return (client, null);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { client?.Dispose(); throw; }
        catch (Exception ex)
        {
            client?.Dispose();
            logger.LogWarning("SFTP connection failed ({FailureType})", ex.GetType().Name);
            if (rejectedHostKey) return (null, "delivery.host_key");
            return (null, ex is Renci.SshNet.Common.SshAuthenticationException or ArgumentException or
                InvalidOperationException or FileNotFoundException ? "delivery.configuration" : null);
        }
    }

    private static string? Directory(IConfiguration settings, string name, string fallback)
    {
        var directory = settings[name] ?? fallback;
        return directory.StartsWith('/') && directory.Split('/').Skip(1).All(SafeName) ? directory : null;
    }

    private static bool SafeName(string name) =>
        name.Length is > 0 and <= 180 && name is not ("." or "..") &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    internal static DocumentType SelectType(string name, string content, DocumentType[] enabled)
    {
        if (enabled.Length == 1) return enabled[0];
        if (Documents.Detect(content) == Format.X12 && content.Length >= 106)
        {
            var delimiter = content[3];
            var transaction = content.Split(content[105], StringSplitOptions.TrimEntries).ElementAtOrDefault(2)?.Split(delimiter);
            var inferred = transaction?.ElementAtOrDefault(1) switch
            {
                "850" => DocumentType.PurchaseOrder, "856" => DocumentType.Shipment,
                "810" => DocumentType.Invoice, "997" => DocumentType.Acknowledgment, _ => (DocumentType?)null
            };
            if (inferred is { } type && enabled.Contains(type)) return type;
        }
        foreach (var type in enabled)
            if (name.StartsWith(type + "-", StringComparison.OrdinalIgnoreCase)) return type;
        throw new DocumentException("file.type", "", "Prefix the file name with an enabled document type followed by a hyphen.");
    }
}
