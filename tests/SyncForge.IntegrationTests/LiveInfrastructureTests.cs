using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Microsoft.EntityFrameworkCore;
using Renci.SshNet;
using SyncForge.Core;
using SyncForge.Infrastructure;
using Xunit;

namespace SyncForge.IntegrationTests;

public sealed class LiveInfrastructureTests
{
    [NeedsService("SYNCFORGE_LIVE_SQL", "SYNCFORGE_TEST_STORAGE")]
    public async Task FunctionsExhaustsActualQueueRetriesAndQuarantinesBothPoisonEnvelopes()
    {
        var options = new DbContextOptionsBuilder<SyncDb>()
            .UseSqlServer(Environment.GetEnvironmentVariable("SYNCFORGE_LIVE_SQL")).Options;
        await using var db = new SyncDb(options);
        var partner = await db.Partners.SingleAsync(p => p.Code == "DEMO-SUPPLY");
        var transaction = new IntegrationTransaction
        {
            PartnerId = partner.Id, Type = DocumentType.PurchaseOrder, Format = Format.Json,
            Hash = Guid.NewGuid().ToString("N"), Original = "fixture/no-document", Status = TransactionStatus.Queued, IsTest = true
        };
        db.Transactions.Add(transaction);
        await db.SaveChangesAsync();
        var malformed = $"invalid-json-{Guid.NewGuid():N}";
        var correlated = JsonSerializer.Serialize(new { TransactionId = transaction.Id, Generation = 0, UnknownField = true });
        var storage = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_STORAGE");
        var queue = new QueueClient(storage, InfrastructureSetup.QueueName, new QueueClientOptions
        { MessageEncoding = QueueMessageEncoding.Base64 });
        var blobs = new BlobContainerClient(storage, "syncforge-payloads");
        await queue.CreateIfNotExistsAsync();
        var clock = Stopwatch.StartNew();
        await queue.SendMessageAsync(malformed);
        await queue.SendMessageAsync(correlated);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(155));
        while (!deadline.IsCancellationRequested)
        {
            var current = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == transaction.Id, deadline.Token);
            if (current.Status == TransactionStatus.DeadLettered &&
                (await blobs.GetBlobClient(Archive(correlated)).ExistsAsync(deadline.Token)).Value &&
                (await blobs.GetBlobClient(Archive(malformed)).ExistsAsync(deadline.Token)).Value)
            {
                Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(60), "A poison message should honor the configured retry visibility delay.");
                Assert.Contains("queue.poison", current.Errors);
                Assert.Equal(0, current.Attempts);
                Assert.True(await db.Audit.AnyAsync(entry => entry.SubjectId == current.Id &&
                    entry.Action == "Poison message received", deadline.Token));
                Assert.Equal(correlated, (await blobs.GetBlobClient(Archive(correlated)).DownloadContentAsync(deadline.Token)).Value.Content.ToString());
                Assert.Equal(malformed, (await blobs.GetBlobClient(Archive(malformed)).DownloadContentAsync(deadline.Token)).Value.Content.ToString());
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
        }
        Assert.Fail("Functions did not quarantine both messages.");

        static string Archive(string message) => $"operations/poison/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message)))}.txt";
    }

    [NeedsService("SYNCFORGE_TEST_SFTP_KEY", "SYNCFORGE_TEST_SFTP_FINGERPRINT")]
    public async Task LiveSftpAcceptsPrivateKeyAndRejectsIncorrectServerFingerprint()
    {
        using var key = new PrivateKeyFile(Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_KEY")!);
        var pin = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_FINGERPRINT");
        var port = int.TryParse(Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_PORT"), out var supplied) ? supplied : 2222;
        using (var rejected = new SftpClient("127.0.0.1", port, "exchange", key))
        {
            var wrongPin = $"{pin}-mismatch";
            rejected.HostKeyReceived += (_, args) => args.CanTrust = "SHA256:" + args.FingerPrintSHA256 == wrongPin;
            await Assert.ThrowsAnyAsync<Renci.SshNet.Common.SshException>(() => rejected.ConnectAsync(default));
        }
        using var client = new SftpClient("127.0.0.1", port, "exchange", key);
        client.HostKeyReceived += (_, args) => args.CanTrust = "SHA256:" + args.FingerPrintSHA256 == pin;
        await client.ConnectAsync(default);
        var path = $"/upload/key-test-{Guid.NewGuid():N}";
        var payload = Encoding.UTF8.GetBytes("Synthetic key-auth transfer");
        try
        {
            using var input = new MemoryStream(payload);
            client.UploadFile(input, path + ".part", canOverride: false);
            client.RenameFile(path + ".part", path);
            using var downloaded = new MemoryStream();
            client.DownloadFile(path, downloaded);
            Assert.Equal(payload, downloaded.ToArray());
        }
        finally
        {
            if (client.Exists(path)) client.DeleteFile(path);
            if (client.Exists(path + ".part")) client.DeleteFile(path + ".part");
        }
    }
}
