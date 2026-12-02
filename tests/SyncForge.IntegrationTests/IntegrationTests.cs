using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.TestHost;
using Renci.SshNet;
using SyncForge.Core;
using SyncForge.Infrastructure;
using Xunit;

namespace SyncForge.IntegrationTests;

public sealed class NeedsServiceAttribute : FactAttribute
{
    public NeedsServiceAttribute(params string[] variables)
    {
        var missing = variables.Where(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))).ToArray();
        if (missing.Length > 0) Skip = $"Set {string.Join(", ", missing)} to run this service test.";
    }
}

public class ServiceTests
{
    [NeedsService("SYNCFORGE_TEST_STORAGE")]
    public async Task AzuriteStoresPayloadAndDeliversQueueMessage()
    {
        var storage = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_STORAGE")!;
        var name = $"verify-{Guid.NewGuid():N}";
        var container = new BlobContainerClient(storage, name);
        var queue = new QueueClient(storage, name);
        var payloads = new PayloadStore(container);
        var bytes = Encoding.UTF8.GetBytes("Synthetic document");
        try
        {
            var path = await payloads.Put("original/sample", bytes, default);
            Assert.Equal(bytes, await payloads.Get(path, default));
            var missing = await Assert.ThrowsAsync<RequestFailedException>(() => payloads.Get("original/missing", default));
            Assert.Equal(404, missing.Status);
            await queue.CreateIfNotExistsAsync();
            await queue.SendMessageAsync(path);
            var delivered = Assert.Single((await queue.ReceiveMessagesAsync(1)).Value);
            Assert.Equal(path, delivered.MessageText);
            await queue.DeleteMessageAsync(delivered.MessageId, delivered.PopReceipt);
        }
        finally
        {
            await container.DeleteIfExistsAsync();
            await queue.DeleteIfExistsAsync();
        }
    }

    [NeedsService("SYNCFORGE_TEST_SFTP_PASSWORD")]
    public void SftpTransfersSyntheticPayloadWithPinnedHostKey()
    {
        var password = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_PASSWORD")!;
        var fingerprint = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_FINGERPRINT");
        Assert.False(string.IsNullOrWhiteSpace(fingerprint));
        var port = int.TryParse(Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_PORT"), out var configuredPort) ? configuredPort : 12222;
        using var client = new SftpClient("127.0.0.1", port, "exchange", password);
        client.HostKeyReceived += (_, args) => args.CanTrust = "SHA256:" + args.FingerPrintSHA256 == fingerprint;
        client.Connect();
        var name = $"/upload/{Guid.NewGuid():N}";
        try
        {
            using var data = new MemoryStream(Encoding.UTF8.GetBytes("Synthetic purchase order"));
            client.UploadFile(data, name + ".part", canOverride: false);
            client.RenameFile(name + ".part", name);
            using var result = new MemoryStream();
            client.DownloadFile(name, result);
            Assert.Equal(data.ToArray(), result.ToArray());
        }
        finally
        {
            if (client.Exists(name)) client.DeleteFile(name);
        }
    }
}

public class ApiTests
{
    private const string DevelopmentPassword = "Integration-test-only-184";
    private const string Document = """{"orderId":"TEST-001","orderDate":"2026-11-30","lines":[{"productId":"DEMO-1","quantity":2,"unitPrice":4.5}]}""";

    [Fact]
    public async Task AnonymousRequestsAreRejectedAndOperatorCannotCreatePartner()
    {
        using var host = new TestApi("Server=localhost;Database=NoConnectionNeeded;Integrated Security=true;Connect Timeout=1");
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/partners")).StatusCode);
        await SignIn(client, "operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/partners", Partner())).StatusCode);
    }

    [Fact]
    public async Task ExhaustedReadBudgetDoesNotBlockWritesOrOtherUsers()
    {
        using var host = new TestApi("Server=localhost;Database=NoConnectionNeeded;Integrated Security=true;Connect Timeout=1");
        using var admin = host.CreateClient();
        await SignIn(admin, "admin");
        for (var request = 0; request < 180; request++)
        {
            using var response = await admin.GetAsync("/api/auth/session");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        using var limited = await admin.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        using var @operator = host.CreateClient();
        await SignIn(@operator, "operator");
        using var session = await @operator.GetAsync("/api/auth/session");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        using var logout = await admin.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
    }

    [NeedsService("SYNCFORGE_TEST_SQL")]
    public async Task MigrationIngestionOutboxApprovalReplayAndDuplicateDelivery()
    {
        var connection = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SQL"))
        {
            InitialCatalog = $"SyncForgeTest_{Guid.NewGuid():N}"
        };
        using var host = new TestApi(connection.ConnectionString);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        var token = CancellationToken.None;
        var created = false;
        try
        {
            await using (var scope = host.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<SyncDb>().Database.MigrateAsync(token);
                created = true;
            }
            await SignIn(client, "admin");
            var response = await client.PostAsJsonAsync("/api/partners", Partner(), token);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var partnerId = (await Json(response)).GetProperty("id").GetGuid();
            var input = new { partnerId, type = "PurchaseOrder", content = Document };
            response = await client.PostAsJsonAsync("/api/transactions/ingest", input, token);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var id = (await Json(response)).GetProperty("id").GetGuid();

            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(partnerId.ToString()), "partnerId");
            form.Add(new StringContent("PurchaseOrder"), "type");
            form.Add(new StringContent(Document), "file", "order.json");
            var upload = await client.PostAsync("/api/transactions/upload", form, token);
            Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
            var duplicate = await Json(upload);
            Assert.Equal(id, duplicate.GetProperty("id").GetGuid());
            Assert.True(duplicate.GetProperty("duplicate").GetBoolean());

            host.FailQueuePublish(afterSend: false);
            await using (var scope = host.Services.CreateAsyncScope())
                await Assert.ThrowsAsync<RequestFailedException>(() => scope.ServiceProvider.GetRequiredService<Pipeline>().Dispatch(token));
            Assert.Equal("Received", await State(client, id));

            host.FailQueuePublish(afterSend: true);
            await using (var scope = host.Services.CreateAsyncScope())
            {
                await Assert.ThrowsAsync<RequestFailedException>(() => scope.ServiceProvider.GetRequiredService<Pipeline>().Dispatch(token));
                var db = scope.ServiceProvider.GetRequiredService<SyncDb>();
                var pending = await db.Outbox.SingleAsync(item => item.TransactionId == id, token);
                Assert.Null(pending.SentAt);
                var queue = scope.ServiceProvider.GetRequiredService<QueueClient>();
                var firstPublication = Assert.Single((await queue.PeekMessagesAsync(10, token)).Value);
                Assert.Equal(id, JsonSerializer.Deserialize<WorkItem>(firstPublication.MessageText)!.TransactionId);
            }
            var first = await Dispatch(host, id, token, expectedCopies: 2);
            await Process(host, first, token);
            Assert.Equal("AwaitingMappingApproval", await State(client, id));
            var diagnosisUrl = $"/api/transactions/{id}/diagnose";
            var firstDiagnosis = await Json(await client.PostAsJsonAsync(diagnosisUrl, new { }, token));
            var reusedDiagnosis = await Json(await client.PostAsJsonAsync(diagnosisUrl, new { }, token));
            Assert.Equal("Rule-based", firstDiagnosis.GetProperty("provider").GetString());
            Assert.Equal(firstDiagnosis.GetProperty("probableCause").GetString(), reusedDiagnosis.GetProperty("probableCause").GetString());
            var diagnosed = await Json(await client.GetAsync($"/api/transactions/{id}", token));
            Assert.Single(diagnosed.GetProperty("diagnoses").EnumerateArray());

            var draftInput = new
            {
                partnerId, type = "PurchaseOrder", format = "Json",
                rules = new MappingRule[]
                {
                    new("orderId", "orderId"), new("orderDate", "orderDate"),
                    new("lines[].productId", "lines[].productId"),
                    new("lines[].quantity", "lines[].quantity"),
                    new("lines[].unitPrice", "lines[].unitPrice")
                }
            };
            var unverified = await client.PostAsJsonAsync("/api/mappings", new
            {
                draftInput.partnerId, draftInput.type, draftInput.format, draftInput.rules, assisted = true
            }, token);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unverified.StatusCode);
            var wrongSample = await client.PostAsJsonAsync("/api/mappings", new
            {
                draftInput.partnerId, draftInput.type, draftInput.format, draftInput.rules, assisted = true,
                content = """{"orderId":"fake"}"""
            }, token);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongSample.StatusCode);
            var rejectedDraft = await client.PostAsJsonAsync("/api/mappings", draftInput, token);
            Assert.Equal(HttpStatusCode.Created, rejectedDraft.StatusCode);
            var rejectedId = (await Json(rejectedDraft)).GetProperty("id").GetGuid();
            var rejected = await client.PostAsJsonAsync($"/api/mappings/{rejectedId}/REJECT", new { }, token);
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var rejectedVersion = await Json(rejected);
            Assert.Equal("Rejected", rejectedVersion.GetProperty("state").GetString());
            Assert.False(rejectedVersion.GetProperty("active").GetBoolean());

            response = await client.PostAsJsonAsync("/api/mappings", draftInput, token);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var version = (await Json(response)).GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/mappings/{version}/approve", new { }, token)).StatusCode);
            var replayRequests = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
                client.PostAsJsonAsync($"/api/transactions/{id}/retry", new { }, token)));
            Assert.Single(replayRequests, result => result.StatusCode == HttpStatusCode.Accepted);
            Assert.All(replayRequests, result =>
            {
                using (result)
                    Assert.Contains(result.StatusCode, new[] { HttpStatusCode.Accepted, HttpStatusCode.Conflict, HttpStatusCode.UnprocessableEntity });
            });
            var replay = await Dispatch(host, id, token);
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SyncDb>();
                var claimed = await db.Transactions.SingleAsync(t => t.Id == id, token);
                claimed.Status = TransactionStatus.Processing;
                claimed.Lease = Guid.NewGuid();
                claimed.LeaseUntil = DateTimeOffset.UtcNow.AddSeconds(-1);
                claimed.Attempts = 1;
                db.Attempts.Add(new ProcessingAttempt { TransactionId = id, Generation = replay.Generation, Number = 1 });
                await db.SaveChangesAsync(token);

                await scope.ServiceProvider.GetRequiredService<Pipeline>().Recover(token);
                Assert.Equal(1, claimed.Attempts);
                Assert.Equal(TransactionStatus.Received, claimed.Status);
                Assert.True(claimed.Generation > replay.Generation);
                var pending = await db.Outbox.SingleAsync(message => message.TransactionId == id && message.SentAt == null, token);
                Assert.True(pending.DueAt > DateTimeOffset.UtcNow);
                pending.DueAt = DateTimeOffset.UtcNow.AddSeconds(-1);
                await db.SaveChangesAsync(token);
            }
            var recovered = await Dispatch(host, id, token);
            host.FailNextPayloadRead();
            await Process(host, recovered, token);
            Assert.Equal("Received", await State(client, id));
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SyncDb>();
                var pending = await db.Outbox.SingleAsync(message => message.TransactionId == id && message.SentAt == null, token);
                Assert.True(pending.DueAt > DateTimeOffset.UtcNow.AddSeconds(10));
                pending.DueAt = DateTimeOffset.UtcNow.AddSeconds(-1);
                await db.SaveChangesAsync(token);
            }
            var retried = await Dispatch(host, id, token);
            await Task.WhenAll(Process(host, retried, token), Process(host, retried, token));
            await Process(host, replay, token);
            await Process(host, first, token);
            Assert.Equal("Processed", await State(client, id));
            Assert.Contains("TEST-001", await client.GetStringAsync($"/api/transactions/{id}/payload?kind=canonical", token));
            var detail = await Json(await client.GetAsync($"/api/transactions/{id}", token));
            Assert.Equal(4, detail.GetProperty("attempts").GetArrayLength());
            Assert.Equal(0, detail.GetProperty("issues").GetArrayLength());
            var duplicateDiagnosis = await Json(await client.PostAsJsonAsync($"/api/transactions/{id}/diagnose", new { }, token));
            Assert.Equal("duplicate", duplicateDiagnosis.GetProperty("category").GetString());
            Assert.False(duplicateDiagnosis.GetProperty("retryRecommended").GetBoolean());

            // An operator granted the first partner can work on it but cannot enumerate or address the second.
            var other = await client.PostAsJsonAsync("/api/partners", new
            {
                name = "Isolated Partner", code = "ISOLATED", type = "Supplier", active = true,
                documentTypes = new[] { "PurchaseOrder" }, inputFormat = "Json", outputFormat = "Json", protocol = "Rest"
            }, token);
            Assert.Equal(HttpStatusCode.Created, other.StatusCode);
            var otherPartnerId = (await Json(other)).GetProperty("id").GetGuid();
            var otherDocument = await client.PostAsJsonAsync("/api/transactions/ingest",
                new { partnerId = otherPartnerId, type = "PurchaseOrder", content = Document }, token);
            Assert.Equal(HttpStatusCode.Accepted, otherDocument.StatusCode);
            var otherId = (await Json(otherDocument)).GetProperty("id").GetGuid();
            var otherDraft = await client.PostAsJsonAsync("/api/mappings", new
            {
                partnerId = otherPartnerId, draftInput.type, draftInput.format, draftInput.rules
            }, token);
            Assert.Equal(HttpStatusCode.Created, otherDraft.StatusCode);
            var otherMappingId = (await Json(otherDraft)).GetProperty("id").GetGuid();
            using var operatorClient = host.CreateClient(new() { AllowAutoRedirect = false });
            await SignIn(operatorClient, "operator");
            Assert.Empty((await Json(await operatorClient.GetAsync("/api/partners", token))).EnumerateArray());
            host.Services.GetRequiredService<IConfiguration>()["Auth:OperatorPartners"] = partnerId.ToString();
            foreach (var path in new[] { $"/partners/{otherPartnerId}", $"/partners/{otherPartnerId}/guide",
                $"/transactions/{otherId}", $"/transactions/{otherId}/payload", $"/mappings/{otherMappingId}/history" })
                Assert.Equal(HttpStatusCode.NotFound, (await operatorClient.GetAsync("/api" + path, token)).StatusCode);
            foreach (var operation in new[] { "diagnose", "retry" })
                Assert.Equal(HttpStatusCode.NotFound, (await operatorClient.PostAsJsonAsync($"/api/transactions/{otherId}/{operation}", new { }, token)).StatusCode);
            var edi = new X12OutboundOptions("SYNTHETIC", "AUDIT", 7, DateTimeOffset.UnixEpoch, "EA");
            Assert.Equal(HttpStatusCode.NotFound, (await operatorClient.PostAsJsonAsync(
                $"/api/transactions/{otherId}/generate-x12", edi, token)).StatusCode);
            using var ediDownload = await operatorClient.PostAsJsonAsync($"/api/transactions/{id}/generate-x12", edi, token);
            Assert.Equal(HttpStatusCode.OK, ediDownload.StatusCode);
            Assert.Equal("application/edi-x12", ediDownload.Content.Headers.ContentType?.MediaType);
            Assert.True(ediDownload.Headers.CacheControl?.NoStore);
            Assert.Contains("ST*850*", await ediDownload.Content.ReadAsStringAsync(token));
            Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.GetAsync("/api/health/worker", token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await operatorClient.PostAsJsonAsync("/api/transactions/ingest",
                new { partnerId = otherPartnerId, type = "PurchaseOrder", content = Document }, token)).StatusCode);
            using var crossPartnerForm = new MultipartFormDataContent
            {
                { new StringContent(otherPartnerId.ToString()), "partnerId" },
                { new StringContent("PurchaseOrder"), "type" },
                { new StringContent(Document), "file", "order.json" }
            };
            Assert.Equal(HttpStatusCode.NotFound, (await operatorClient.PostAsync("/api/transactions/upload", crossPartnerForm, token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await operatorClient.PostAsJsonAsync("/api/mappings", new
            {
                partnerId = otherPartnerId, draftInput.type, draftInput.format, draftInput.rules
            }, token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync($"/api/transactions/{id}/payload", token)).StatusCode);
            var visible = await Json(await operatorClient.GetAsync("/api/transactions", token));
            Assert.Equal(1, visible.GetProperty("total").GetInt32());
            var dashboard = await Json(await operatorClient.GetAsync("/api/dashboard/summary", token));
            Assert.Equal(1, dashboard.GetProperty("total").GetInt32());
            Assert.Equal(1, dashboard.GetProperty("activePartners").GetInt32());
            Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/dashboard/trends", token)).StatusCode);
            var audit = await Json(await operatorClient.GetAsync("/api/audit-events", token));
            Assert.NotEmpty(audit.EnumerateArray());
            Assert.DoesNotContain(audit.EnumerateArray(), row => new[] { otherPartnerId, otherId, otherMappingId }
                .Contains(row.GetProperty("subjectId").GetGuid()));
            var partnerCounts = await Json(await operatorClient.GetAsync("/api/dashboard/partner-counts", token));
            var grantedCount = Assert.Single(partnerCounts.GetProperty("partners").EnumerateArray());
            Assert.Equal(partnerId, grantedCount.GetProperty("id").GetGuid());
            var scopedSummary = await Json(await operatorClient.GetAsync($"/api/dashboard/summary?days=7&partnerId={otherPartnerId}", token));
            Assert.Equal(0, scopedSummary.GetProperty("total").GetInt32());
            var filteredAudit = await Json(await operatorClient.GetAsync($"/api/audit-events?category=Transaction&search={id}", token));
            Assert.NotEmpty(filteredAudit.EnumerateArray());
            Assert.All(filteredAudit.EnumerateArray(), row =>
            {
                Assert.Equal(id, row.GetProperty("transactionId").GetGuid());
                Assert.Equal("Transaction", row.GetProperty("category").GetString());
            });
            var mappings = await Json(await operatorClient.GetAsync("/api/mappings", token));
            Assert.All(mappings.EnumerateArray(), row => Assert.Equal(partnerId, row.GetProperty("partnerId").GetGuid()));

            var trends = await client.GetAsync("/api/dashboard/trends", token);
            Assert.Equal(HttpStatusCode.OK, trends.StatusCode);
        }
        finally
        {
            try
            {
                if (created)
                {
                    await using var scope = host.Services.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<SyncDb>().Database.EnsureDeletedAsync();
                }
            }
            finally { await host.DeleteStorage(); }
        }
    }


    [NeedsService("SYNCFORGE_TEST_SQL", "SYNCFORGE_TEST_SFTP_PASSWORD")]
    public async Task SftpOutageBacksOffDeadLettersAndReplaysTheSameAcknowledgment()
    {
        var connection = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SQL"))
        {
            InitialCatalog = $"SyncForgeDelivery_{Guid.NewGuid():N}"
        };
        using var host = new TestApi(connection.ConnectionString);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        var config = host.Services.GetRequiredService<IConfiguration>();
        var directory = "/upload/" + Guid.NewGuid().ToString("N");
        var password = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_PASSWORD")!;
        var fingerprint = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_FINGERPRINT");
        var port = int.TryParse(Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_PORT"), out var parsed) ? parsed : 12222;
        config["Sftp:Delivery:Host"] = "127.0.0.1";
        config["Sftp:Delivery:Username"] = "exchange";
        config["Sftp:Delivery:Password"] = password;
        config["Sftp:Delivery:HostKeySha256"] = fingerprint;
        config["Sftp:Delivery:Port"] = "1";
        config["Sftp:Delivery:Outbound"] = directory;
        // The isolated database must never claim a file from the running worker's inbox.
        foreach (var folder in new[] { "Inbound", "Archive", "Error" })
            config[$"Sftp:Delivery:{folder}"] = $"{directory}/{folder.ToLowerInvariant()}";
        var created = false;
        try
        {
            await using (var scope = host.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<SyncDb>().Database.MigrateAsync();
                created = true;
            }
            await SignIn(client, "admin");
            var response = await client.PostAsJsonAsync("/api/partners", new
            {
                name = "Outbound Trial", code = "OUTBOUND", type = "Retailer", active = true,
                documentTypes = new[] { "PurchaseOrder" }, inputFormat = "X12", outputFormat = "Json",
                protocol = "Sftp", endpointKey = "Delivery"
            });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var partnerId = (await Json(response)).GetProperty("id").GetGuid();
            var duplicateProfile = await client.PostAsJsonAsync("/api/partners", new
            {
                name = "Duplicate SFTP Profile", code = "OTHER-ENDPOINT", type = "Retailer", active = true,
                documentTypes = new[] { "PurchaseOrder" }, inputFormat = "X12", outputFormat = "Json",
                protocol = "Sftp", endpointKey = "Delivery"
            });
            Assert.Equal(HttpStatusCode.Conflict, duplicateProfile.StatusCode);
            var sample = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "samples", "edi", "PurchaseOrder-retail.edi"));
            var content = sample.Replace("SE*8*0001", "SE*7*0001", StringComparison.Ordinal);
            var receipt = await client.PostAsJsonAsync("/api/transactions/ingest", new { partnerId, type = "PurchaseOrder", content });
            Assert.Equal(HttpStatusCode.Accepted, receipt.StatusCode);
            var id = (await Json(receipt)).GetProperty("id").GetGuid();
            await Process(host, await Dispatch(host, id, default), default);
            Assert.Equal("ValidationFailed", await State(client, id));
            var path = $"/api/transactions/{id}/payload?kind=outbound";
            var ack = await client.GetStringAsync(path);
            Assert.Contains("AK5*R", ack);

            for (var attempt = 1; attempt <= 4; attempt++)
            {
                await using var scope = host.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<SyncDb>();
                var exchange = scope.ServiceProvider.GetRequiredService<SftpExchange>();
                await exchange.Poll(default);
                var record = await db.Transactions.SingleAsync(t => t.Id == id);
                Assert.Equal(attempt, record.DeliveryAttempts);
                if (attempt == 4)
                {
                    Assert.Equal(TransactionStatus.DeadLettered, record.Status);
                    Assert.Equal(TransactionStatus.ValidationFailed, record.DeliveryDeadLetterFrom);
                }
                else
                {
                    Assert.True(record.NextDeliveryAt > DateTimeOffset.UtcNow);
                    record.NextDeliveryAt = DateTimeOffset.UtcNow.AddSeconds(-1);
                    await db.SaveChangesAsync();
                }
            }
            Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync($"/api/transactions/{id}/retry", new { })).StatusCode);
            Assert.Equal("ValidationFailed", await State(client, id));
            config["Sftp:Delivery:Port"] = port.ToString();
            if (Environment.GetEnvironmentVariable("SYNCFORGE_TEST_SFTP_KEY") is { Length: > 0 } privateKey)
                config["Sftp:Delivery:PrivateKeyPath"] = privateKey;
            await using (var scope = host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<SftpExchange>().Poll(default);
            Assert.Equal(ack, await client.GetStringAsync(path));
            var details = await Json(await client.GetAsync($"/api/transactions/{id}"));
            Assert.True(details.GetProperty("transaction").GetProperty("outboundDelivered").GetBoolean());
            Assert.Single(details.GetProperty("attempts").EnumerateArray());

            using var sftp = new SftpClient("127.0.0.1", port, "exchange", password);
            sftp.HostKeyReceived += (_, args) => args.CanTrust = "SHA256:" + args.FingerPrintSHA256 == fingerprint;
            sftp.Connect();
            var file = Assert.Single(sftp.ListDirectory(directory), item => item.IsRegularFile);
            Assert.Equal($"{id:N}.edi", file.Name);
            using var output = new MemoryStream();
            sftp.DownloadFile(file.FullName, output);
            Assert.Equal(ack, Encoding.UTF8.GetString(output.ToArray()));
            sftp.DeleteFile(file.FullName);
            foreach (var folder in new[] { "inbound", "archive", "error" })
                sftp.DeleteDirectory($"{directory}/{folder}");
            sftp.DeleteDirectory(directory);
        }
        finally
        {
            if (created)
            {
                await using var scope = host.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SyncDb>().Database.EnsureDeletedAsync();
            }
            await host.DeleteStorage();
        }
    }

    [NeedsService("SYNCFORGE_LIVE_URL")]
    public async Task LiveBlobTriggerProcessesAnUploadedInterchange()
    {
        var address = Environment.GetEnvironmentVariable("SYNCFORGE_LIVE_URL")!;
        var password = Environment.GetEnvironmentVariable("SYNCFORGE_LIVE_PASSWORD");
        Assert.False(string.IsNullOrWhiteSpace(password));
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(address),
            Timeout = TimeSpan.FromSeconds(20)
        };
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var code = $"BLOB-{Guid.NewGuid():N}";
        var created = await client.PostAsJsonAsync("/api/partners", new
        {
            name = "Synthetic Blob Inbox", code, type = "Supplier", active = true,
            documentTypes = new[] { "PurchaseOrder" }, inputFormat = "X12", outputFormat = "Json", protocol = "Blob"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var partnerId = (await Json(created)).GetProperty("id").GetGuid();
        var storage = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_STORAGE") ?? "UseDevelopmentStorage=true";
        var container = new BlobContainerClient(storage, "syncforge-inbox");
        await container.CreateIfNotExistsAsync();
        var blob = container.GetBlobClient($"{partnerId}/PurchaseOrder/PurchaseOrder-retail.edi");
        var fixture = Path.Combine(AppContext.BaseDirectory, "samples", "edi", "PurchaseOrder-retail.edi");
        await blob.UploadAsync(BinaryData.FromBytes(await File.ReadAllBytesAsync(fixture)));
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(85));
            while (!budget.IsCancellationRequested)
            {
                var list = await Json(await client.GetAsync($"/api/transactions?partnerId={partnerId}", budget.Token));
                var records = list.GetProperty("items");
                if (records.GetArrayLength() == 1 && records[0].GetProperty("status").GetString() == "Processed")
                {
                    var id = records[0].GetProperty("id").GetGuid();
                    var canonical = await client.GetStringAsync($"/api/transactions/{id}/payload?kind=canonical", budget.Token);
                    Assert.Contains("PO-RETAIL-100", canonical);
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), budget.Token);
            }
            Assert.Fail("The Functions Blob trigger did not process the interchange before the deadline.");
        }
        finally { await blob.DeleteIfExistsAsync(); }
    }

    private static async Task<WorkItem> Dispatch(TestApi host, Guid id, CancellationToken token, int expectedCopies = 1)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Pipeline>().Dispatch(token);
        var queue = scope.ServiceProvider.GetRequiredService<QueueClient>();
        var messages = (await queue.ReceiveMessagesAsync(32, cancellationToken: token)).Value;
        var received = messages.Where(item => JsonSerializer.Deserialize<WorkItem>(item.MessageText)!.TransactionId == id).ToArray();
        Assert.Equal(expectedCopies, received.Length);
        var item = JsonSerializer.Deserialize<WorkItem>(received[0].MessageText)!;
        foreach (var copy in received)
        {
            Assert.Equal(item, JsonSerializer.Deserialize<WorkItem>(copy.MessageText));
            await queue.DeleteMessageAsync(copy.MessageId, copy.PopReceipt, token);
        }
        return item;
    }

    private static async Task Process(TestApi host, WorkItem item, CancellationToken token)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Pipeline>().Process(item, token);
    }

    private static async Task<string?> State(HttpClient client, Guid id) =>
        (await Json(await client.GetAsync($"/api/transactions/{id}"))).GetProperty("transaction").GetProperty("status").GetString();

    private static async Task SignIn(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { username, password = DevelopmentPassword });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Task<JsonElement> Json(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>();
    private static object Partner() => new { name = "Synthetic Test Partner", code = "TEST", type = "Supplier", active = true,
        documentTypes = new[] { "PurchaseOrder" }, inputFormat = "Json", outputFormat = "Json", protocol = "Rest" };

    private sealed class TestApi(string connection) : WebApplicationFactory<Program>
    {
        private readonly string name = $"verify-api-{Guid.NewGuid():N}";
        private readonly SyntheticStorageOutage outage = new();
        private readonly QueuePublicationFault queueFault = new();
        private BlobContainerClient? payloads;
        private QueueClient? queue;

        public void FailQueuePublish(bool afterSend) => queueFault.Arm(afterSend);

        public void FailNextPayloadRead() => outage.Arm();

        public async Task DeleteStorage()
        {
            if (payloads is not null) await payloads.DeleteIfExistsAsync();
            if (queue is not null) await queue.DeleteIfExistsAsync();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var storage = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_STORAGE") ?? "UseDevelopmentStorage=true";
            var hash = new PasswordHasher<string>().HashPassword("", DevelopmentPassword);
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Sql", connection);
            builder.UseSetting("AzureWebJobsStorage", storage);
            builder.UseSetting("Auth:AdministratorHash", hash);
            builder.UseSetting("Auth:OperatorHash", hash);
            builder.ConfigureTestServices(services =>
            {
                var options = new BlobClientOptions();
                options.AddPolicy(outage, HttpPipelinePosition.PerCall);
                payloads = new BlobContainerClient(storage, name, options);
                var queueOptions = new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 };
                queueOptions.AddPolicy(queueFault, HttpPipelinePosition.PerCall);
                queue = new QueueClient(storage, name, queueOptions);
                services.RemoveAll<PayloadStore>();
                services.RemoveAll<QueueClient>();
                services.AddSingleton(new PayloadStore(payloads));
                services.AddSingleton(queue);
            });
        }
    }
    private sealed class QueuePublicationFault : HttpPipelinePolicy
    {
        private int fault;
        public void Arm(bool afterSend) => Interlocked.Exchange(ref fault, afterSend ? 2 : 1);

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            ProcessNext(message, pipeline);

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            var mode = message.Request.Method == RequestMethod.Post ? Interlocked.Exchange(ref fault, 0) : 0;
            if (mode == 1) throw new RequestFailedException(503, "Synthetic pre-publication outage.");
            await ProcessNextAsync(message, pipeline);
            if (mode == 2) throw new RequestFailedException(503, "Synthetic interruption after queue publication.");
        }
    }

    private sealed class SyntheticStorageOutage : HttpPipelineSynchronousPolicy
    {
        private int pending;

        public void Arm() => Interlocked.Exchange(ref pending, 1);

        public override void OnSendingRequest(HttpMessage message)
        {
            if (message.Request.Method == RequestMethod.Get &&
                message.Request.Uri.Path.Contains("/original/", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref pending, 0) == 1)
                throw new RequestFailedException(503, "Synthetic transient outage for integration testing.");
        }
    }

}
