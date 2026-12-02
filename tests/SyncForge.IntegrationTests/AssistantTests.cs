using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SyncForge.Core;
using SyncForge.Infrastructure;
using Xunit;

namespace SyncForge.IntegrationTests;

public class AssistantTests
{
    private static readonly string[] Fields = ["orderId", "lines[].productId"];
    private static readonly DiagnosisContext Failure = new(["parse.invalid"], DocumentType.Shipment,
        TransactionStatus.ValidationFailed, Format.Xml, ["ValidationFailed"], [], false);

    [Fact]
    public async Task OpenAiSdkSendsStrictSchemasAndAcceptsGroundedResponses()
    {
        using var transport = new ContractHandler((schema, message) =>
        {
            if (schema == "mapping")
            {
                Assert.Equal(Fields, message.GetProperty("fields").Deserialize<string[]>());
                return """{"suggestions":[{"source":"orderId","target":"orderId","operation":"copy","confidence":0.95,"explanation":"Exact name match."}],"missing":[],"ambiguous":[],"warnings":[]}""";
            }

            Assert.Equal("Xml", message.GetProperty("format").GetString());
            Assert.Equal("ValidationFailed", message.GetProperty("processingEvents")[0].GetString());
            Assert.False(message.GetProperty("mayRecommendReplay").GetBoolean());
            return """{"probableCause":"Malformed XML.","evidence":["parse.invalid"],"correctiveAction":"Correct XML and resubmit.","retryRecommended":true,"confidence":0.9}""";
        }, (name, schema) =>
        {
            if (name != "diagnosis") return;
            var evidence = schema.GetProperty("properties").GetProperty("evidence");
            Assert.Equal(1, evidence.GetProperty("minItems").GetInt32());
            Assert.Equal(30, evidence.GetProperty("maxItems").GetInt32());
            Assert.Equal(new[] { "parse.invalid" }, evidence.GetProperty("items").GetProperty("enum").Deserialize<string[]>());
        });
        using var http = new HttpClient(transport);
        var assistant = Create("synthetic-sdk-contract", new HttpClientPipelineTransport(http));
        var suggestions = await assistant.Suggest(Fields, DocumentType.PurchaseOrder, default);
        Assert.Equal("OpenAI", suggestions.Provider);
        Assert.Contains("orderDate", suggestions.Missing);
        Assert.True(suggestions.ReviewRequired);
        var diagnosis = await assistant.Diagnose(Failure, default);
        Assert.Equal("OpenAI", diagnosis.Provider);
        Assert.False(diagnosis.RetryRecommended);
        Assert.True(diagnosis.ReviewRequired);
        Assert.Equal(2, transport.Requests);
    }

    [Theory]
    [InlineData("[]", "0.9", "Malformed XML.", "Correct XML.", "missing_evidence")]
    [InlineData("[\"ValidationFailed\"]", "0.9", "Malformed XML.", "Correct XML.", "unknown_evidence_identifier")]
    [InlineData("[\"x12.invalid\"]", "0.9", "Malformed XML.", "Correct XML.", "unknown_evidence_identifier")]
    [InlineData("[\"parse.invalid\"]", "1.1", "Malformed XML.", "Correct XML.", "confidence_out_of_range")]
    [InlineData("[\"parse.invalid\"]", "0.9", "", "Correct XML.", "invalid_probable_cause_length")]
    [InlineData("[\"parse.invalid\"]", "0.9", "Malformed XML.", "", "invalid_corrective_action_length")]
    public async Task InvalidHostedDiagnosisReportsOnlyTheValidationCode(
        string evidence, string confidence, string cause, string action, string expected)
    {
        using var transport = new ContractHandler((_, _) =>
            $$"""{"evidence":{{evidence}},"confidence":{{confidence}},"probableCause":{{JsonSerializer.Serialize(cause)}},"correctiveAction":{{JsonSerializer.Serialize(action)}},"retryRecommended":true}""");
        using var http = new HttpClient(transport);
        var assistant = Create("synthetic-sdk-contract", new HttpClientPipelineTransport(http));
        var diagnosis = await assistant.Diagnose(Failure, default);
        Assert.Equal("Rule-based", diagnosis.Provider);
        Assert.Equal($"OpenAI diagnosis failed local validation ({expected}).", diagnosis.FallbackReason);
        Assert.Equal(new[] { "parse.invalid" }, diagnosis.Evidence);
        Assert.False(diagnosis.RetryRecommended);
        Assert.True(diagnosis.ReviewRequired);
        Assert.Equal("invalidResponse", assistant.Availability().State);
        Assert.Equal(1, transport.Requests);
    }

    [Fact]
    public async Task DiagnosisWithNoSupportedEvidenceSkipsProvider()
    {
        using var transport = new ContractHandler((_, _) => throw new InvalidOperationException("Unexpected hosted request."));
        using var http = new HttpClient(transport);
        var assistant = Create("synthetic-sdk-contract", new HttpClientPipelineTransport(http));
        var diagnosis = await assistant.Diagnose(Failure with { ErrorCodes = ["unknown-private-value"] }, default);
        Assert.Equal("Rule-based", diagnosis.Provider);
        Assert.Empty(diagnosis.Evidence);
        Assert.DoesNotContain("unknown-private-value", diagnosis.FallbackReason);
        Assert.Equal(0, transport.Requests);
    }

    [Fact]
    public async Task UngroundedOrMalformedSdkResponsesFallBackToRules()
    {
        var malformed = false;
        using var transport = new ContractHandler((schema, _) => malformed ? "{" : schema == "mapping"
            ? """{"suggestions":[{"source":"invented","target":"orderId","operation":"copy","confidence":0.9,"explanation":"Invalid source."}],"missing":[],"ambiguous":[],"warnings":[]}"""
            : """{"probableCause":"Unsupported assertion.","evidence":["invented.code"],"correctiveAction":"Investigate.","retryRecommended":false,"confidence":0.9}""");
        using var http = new HttpClient(transport);
        var assistant = Create("synthetic-sdk-contract", new HttpClientPipelineTransport(http));
        var mapping = await assistant.Suggest(Fields, DocumentType.PurchaseOrder, default);
        Assert.Equal("Rule-based", mapping.Provider);
        Assert.All(mapping.Suggestions, item => Assert.Null(item.Confidence));
        Assert.Equal("Rule-based", (await assistant.Diagnose(Failure, default)).Provider);
        malformed = true;
        Assert.Equal("Rule-based", (await assistant.Suggest(Fields, DocumentType.PurchaseOrder, default)).Provider);
        Assert.Equal("Rule-based", (await assistant.Diagnose(Failure, default)).Provider);
    }

    [Fact]
    public async Task OfflineProviderNeverCallsSdkAndHonorsCancellation()
    {
        using var transport = new ContractHandler((_, _) => throw new InvalidOperationException("Unexpected AI call."));
        using var http = new HttpClient(transport);
        var assistant = Create(null, new HttpClientPipelineTransport(http));
        Assert.Equal("Rule-based", (await assistant.Suggest(Fields, DocumentType.PurchaseOrder, default)).Provider);
        var database = await assistant.Diagnose(Failure with
        {
            ErrorCodes = ["database.unavailable"], Stage = TransactionStatus.DeadLettered
        }, default);
        Assert.Equal("retry_exhausted", database.Category);
        Assert.True(database.RetryRecommended);
        Assert.Contains("database.unavailable", database.Evidence);
        var csv = await assistant.Diagnose(Failure with { ErrorCodes = ["csv.limit"], Format = Format.Csv }, default);
        Assert.Equal("invalid_document", csv.Category);
        Assert.False(csv.RetryRecommended);
        Assert.Contains("csv.limit", csv.Evidence);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => assistant.Diagnose(Failure, cancellation.Token));
        Assert.Equal(0, transport.Requests);
    }

    [Theory]
    [InlineData(401, "authenticationFailed")]
    [InlineData(429, "rateLimited")]
    public async Task ProviderErrorsAreLabeledAndThrottleRepeatedRequests(int status, string expected)
    {
        using var handler = new RawHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = JsonContent.Create(new { error = new { message = "sensitive test provider body" } })
        }));
        using var http = new HttpClient(handler);
        var assistant = Configured(http, new Dictionary<string, string?> { ["AI:MaxRetries"] = "0" });
        var mapping = await assistant.Suggest(Fields, DocumentType.PurchaseOrder, default);
        Assert.Equal("Rule-based", mapping.Provider);
        Assert.DoesNotContain("sensitive", mapping.FallbackReason);
        Assert.Equal(expected, assistant.Availability().State);
        await assistant.Suggest(Fields, DocumentType.PurchaseOrder, default);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task ProviderTimeoutFallsBackAndCallerCancellationPropagates()
    {
        using var handler = new RawHandler(async (_, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            throw new InvalidOperationException();
        });
        using var http = new HttpClient(handler);
        var assistant = Configured(http, new Dictionary<string, string?> { ["AI:TimeoutMs"] = "75" });
        var mapping = await assistant.Suggest(Fields, DocumentType.PurchaseOrder, default);
        Assert.Equal("Rule-based", mapping.Provider);
        Assert.Equal("timedOut", assistant.Availability().State);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => assistant.Diagnose(Failure, cancel.Token));
    }

    [Fact]
    public async Task TypedSuggestionsUseOpaqueNamesAndRejectIncompatibleConversions()
    {
        using var transport = new ContractHandler((_, input) =>
        {
            Assert.DoesNotContain("REVEAL_SECRET", input.GetRawText());
            var id = input.GetProperty("fields")[0].GetString();
            return $$"""{"suggestions":[{"source":"{{id}}","target":"orderId","operation":"decimal","confidence":0.99,"explanation":"Invalid conversion."}],"missing":[],"ambiguous":[],"warnings":[]}""";
        });
        using var http = new HttpClient(transport);
        var assistant = Create("synthetic-sdk-contract", new HttpClientPipelineTransport(http));
        var result = await assistant.Suggest([new SourceField("REVEAL_SECRET", "number")], DocumentType.PurchaseOrder, default);
        Assert.Equal("Rule-based", result.Provider);
        Assert.Empty(result.Suggestions);
        Assert.Contains("orderId", result.Missing);
        Assert.Equal(10, result.Usage?.InputTokens);
    }

    [Fact]
    public async Task SizeLimitsRejectInputBeforeTransportAndOversizedStructuredOutput()
    {
        using var handler = new ContractHandler((_, _) => new string(' ', 512));
        using var http = new HttpClient(handler);
        var inputGuard = Configured(http, new Dictionary<string, string?> { ["AI:MaxInputBytes"] = "256" });
        var input = await inputGuard.Suggest(Fields, DocumentType.PurchaseOrder, default);
        Assert.Equal("Rule-based", input.Provider);
        Assert.Contains("size limit", input.FallbackReason);
        Assert.Equal(0, handler.Requests);
        var outputGuard = Configured(http, new Dictionary<string, string?> { ["AI:MaxResponseBytes"] = "128" });
        var output = await outputGuard.Suggest(Fields, DocumentType.PurchaseOrder, default);
        Assert.Equal("Rule-based", output.Provider);
        Assert.Equal("invalidResponse", outputGuard.Availability().State);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task TransientProviderRetriesAreBounded()
    {
        using var handler = new RawHandler((_, _) =>
        {
            var failure = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = JsonContent.Create(new { error = new { message = "synthetic outage" } })
            };
            failure.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(failure);
        });
        using var http = new HttpClient(handler);
        var assistant = Configured(http, new Dictionary<string, string?> { ["AI:MaxRetries"] = "1" });
        Assert.Equal("unverified", assistant.Availability().State);
        var result = await assistant.Suggest(Fields, DocumentType.PurchaseOrder, default);
        Assert.Equal("Rule-based", result.Provider);
        Assert.Equal("unavailable", assistant.Availability().State);
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task SaturatedProviderReturnsFallbackWithoutQueueingAnotherRequest()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new RawHandler(async (_, cancel) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancel);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = JsonContent.Create(new { error = new { message = "synthetic outage" } })
            };
        });
        using var http = new HttpClient(handler);
        var assistant = Configured(http, new Dictionary<string, string?>
            { ["AI:MaxConcurrency"] = "1", ["AI:MaxRetries"] = "0" });
        var ongoing = assistant.Suggest(Fields, DocumentType.PurchaseOrder, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var result = await assistant.Diagnose(Failure, default);
            Assert.Equal("Rule-based", result.Provider);
            Assert.Contains("busy", result.FallbackReason);
            Assert.Equal(1, handler.Requests);
        }
        finally { release.TrySetResult(); }
        await ongoing;
    }

    private static MappingAssistant Configured(HttpClient http, Dictionary<string, string?> settings)
    {
        settings["AI:ApiKey"] = "synthetic-sdk-contract";
        return new(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            NullLogger<MappingAssistant>.Instance, new HttpClientPipelineTransport(http));
    }

    private sealed class RawHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Requests++;
            return send(request, cancel);
        }
    }

    [NeedsService("SYNCFORGE_TEST_OPENAI_KEY")]
    public async Task LiveOpenAiReturnsBothStructuredResults()
    {
        var assistant = Create(Environment.GetEnvironmentVariable("SYNCFORGE_TEST_OPENAI_KEY"));
        var mapping = await assistant.Suggest(Fields, DocumentType.PurchaseOrder, default);
        Assert.Equal("OpenAI", mapping.Provider);
        Assert.NotEmpty(mapping.Suggestions);
        var diagnosis = await assistant.Diagnose(Failure, default);
        Assert.Equal("OpenAI", diagnosis.Provider);
        Assert.Contains("parse.invalid", diagnosis.Evidence);
    }

    private static MappingAssistant Create(string? key, PipelineTransport? transport = null) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AI:ApiKey"] = key, ["AI:Model"] = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_OPENAI_MODEL") ?? "gpt-4.1-mini"
        }).Build(), NullLogger<MappingAssistant>.Instance, transport);

    private sealed class ContractHandler(Func<string, JsonElement, string> response,
        Action<string, JsonElement>? inspectSchema = null) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Requests++;
            Assert.Equal("/v1/chat/completions", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancel));
            var root = body.RootElement;
            var format = root.GetProperty("response_format");
            Assert.Equal("json_schema", format.GetProperty("type").GetString());
            var schema = format.GetProperty("json_schema");
            Assert.True(schema.GetProperty("strict").GetBoolean());
            Assert.False(schema.GetProperty("schema").GetProperty("additionalProperties").GetBoolean());
            inspectSchema?.Invoke(schema.GetProperty("name").GetString()!, schema.GetProperty("schema"));
            using var input = JsonDocument.Parse(root.GetProperty("messages")[1].GetProperty("content").GetString()!);
            var content = response(schema.GetProperty("name").GetString()!, input.RootElement);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    id = "chatcmpl-contract", @object = "chat.completion", created = 1, model = "gpt-4.1-mini",
                    choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content } } },
                    usage = new { prompt_tokens = 10, completion_tokens = 10, total_tokens = 20 }
                })
            };
        }
    }
}
