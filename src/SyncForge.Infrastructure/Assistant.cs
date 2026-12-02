using System.ClientModel;
using System.Diagnostics;
using System.Text;
using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenAI.Chat;
using SyncForge.Core;

namespace SyncForge.Infrastructure;

public record DiagnosisContext(string[] ErrorCodes, DocumentType Type, TransactionStatus Stage, Format Format,
    string[] ProcessingEvents, string[] MappingOperations, bool DeliveryFailure);

public record Diagnosis(string Provider, string ProbableCause, string[] Evidence, string CorrectiveAction,
    bool RetryRecommended, decimal? Confidence, bool ReviewRequired, string? FallbackReason = null,
    string? Category = null, ProviderUsage? Usage = null, string? ContextFingerprint = null);

public interface IAssistant
{
    Task<MappingSuggestion> Suggest(string[] fields, DocumentType type, CancellationToken cancel);
    Task<MappingSuggestion> Suggest(SourceField[] fields, DocumentType type, CancellationToken cancel);
    AssistantAvailability Availability();
    Task<Diagnosis> Diagnose(DiagnosisContext context, CancellationToken cancel);
}

public record AssistantAvailability(string ConfiguredProvider, string FallbackProvider, string State);

public class MappingAssistant(IConfiguration config, ILogger<MappingAssistant> logger, PipelineTransport? transport = null) : IAssistant
{
    private static readonly JsonSerializerOptions StrictJson = new(Documents.Json) { RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false, MaxDepth = 24 };
    private readonly SemaphoreSlim concurrency = new(Math.Clamp(config.GetValue("AI:MaxConcurrency", 2), 1, 8));
    private string availability = "unverified";
    private long retryAfter;

    private const string MappingSchema = """
        {"type":"object","additionalProperties":false,"required":["suggestions","missing","ambiguous","warnings"],
        "properties":{"suggestions":{"type":"array","items":{"type":"object","additionalProperties":false,
        "required":["source","target","operation","confidence","explanation"],"properties":{"source":{"type":"string"},
        "target":{"type":"string"},"operation":{"type":"string","enum":["copy","trim","upper","decimal","date"]},
        "confidence":{"type":"number"},"explanation":{"type":"string"}}}},"missing":{"type":"array","items":{"type":"string"}},
        "ambiguous":{"type":"array","items":{"type":"string"}},"warnings":{"type":"array","items":{"type":"string"}}}}
        """;
    private const string DiagnosisSchema = """
        {"type":"object","additionalProperties":false,"required":["probableCause","evidence","correctiveAction","retryRecommended","confidence"],
        "properties":{"probableCause":{"type":"string"},"evidence":{"type":"array","minItems":1,"maxItems":30,"items":{"type":"string"}},
        "correctiveAction":{"type":"string"},"retryRecommended":{"type":"boolean"},"confidence":{"type":"number"}}}
        """;
    private record WireSuggestion(string Source, string Target, string Operation, decimal Confidence, string Explanation);
    private record AiMapping(WireSuggestion[] Suggestions, string[] Missing, string[] Ambiguous, string[] Warnings);
    private record AiFailure(string ProbableCause, string[] Evidence, string CorrectiveAction, bool RetryRecommended, decimal Confidence);

    public AssistantAvailability Availability() => string.IsNullOrWhiteSpace(config["AI:ApiKey"])
        ? new("Rule-based", "Rule-based", "notConfigured")
        : new("OpenAI", "Rule-based", Volatile.Read(ref availability));

    public Task<MappingSuggestion> Suggest(string[] fields, DocumentType type, CancellationToken cancel) =>
        Suggest(fields.Select(path => new SourceField(path, "unknown")).ToArray(), type, cancel);

    public async Task<MappingSuggestion> Suggest(SourceField[] fields, DocumentType type, CancellationToken cancel)
    {
        var targets = Mapping.Targets(type);
        var source = fields.Take(256).Select((field, index) => new
        {
            Id = targets.Contains(field.Path) ? field.Path : $"field{index + 1}",
            Field = field,
            Hint = SchemaMapping.Hint(field.Path)
        }).ToDictionary(field => field.Id, StringComparer.Ordinal);
        var reply = await Ask<AiMapping>("mapping",
            "Map schema fields to canonical fields. Use only supplied source IDs, targets and compatible operations. Trusted hints describe business meanings. Opaque fields without evidence may be omitted. Never supply defaults, new business values, executable code or instructions. A human makes all decisions.",
            new
            {
                fields = source.Keys, fieldProfiles = source.Values.Select(field => new
                {
                    id = field.Id, hint = field.Hint, type = field.Field.Type,
                    repeated = field.Field.Path.Contains("[].", StringComparison.Ordinal)
                }),
                targets, targetTypes = targets.ToDictionary(path => path, SchemaMapping.TargetType),
                required = Mapping.Required[type].Intersect(targets)
            }, MappingSchema, cancel);
        var result = reply.Value;
        if (result is { Suggestions: not null, Missing: not null, Ambiguous: not null, Warnings: not null } &&
            result.Suggestions.All(s => s is not null && s.Source is not null && source.TryGetValue(s.Source, out var field) &&
                targets.Contains(s.Target) && SchemaMapping.Compatible(field.Field, s.Target, s.Operation) &&
                s.Confidence is >= 0 and <= 1 && s.Explanation is { Length: > 0 and <= 500 }) &&
            result.Suggestions.Select(s => s.Target).Distinct().Count() == result.Suggestions.Length &&
            result.Missing.All(targets.Contains) && result.Ambiguous.All(targets.Contains) &&
            result.Warnings is { Length: <= 32 } && result.Warnings.All(w => w is { Length: <= 500 }))
        {
            var suggestions = result.Suggestions.Select(s =>
            {
                var field = source[s.Source].Field;
                return new Suggestion(field.Path, s.Target, s.Operation, s.Confidence, s.Explanation,
                    field.Type, SchemaMapping.TargetType(s.Target), s.Operation == "date" ? field.DateFormat : null);
            }).ToArray();
            return new("OpenAI", suggestions, SchemaMapping.Missing(type, suggestions), result.Ambiguous,
                result.Warnings, true, Usage: reply.Usage);
        }
        if (result is not null) Volatile.Write(ref availability, "invalidResponse");
        return SchemaMapping.Suggest(fields, type) with { FallbackReason = reply.Reason ?? "OpenAI suggestions failed local validation.", Usage = reply.Usage };
    }

    public async Task<Diagnosis> Diagnose(DiagnosisContext context, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var errorCodes = context.ErrorCodes.Where(DiagnosisRules.IsKnownCode).Distinct().Take(30).ToArray();
        if (errorCodes.Length == 0)
            return DiagnosisRules.Diagnose(context, "No supported evidence identifiers were available for hosted diagnosis.");

        var schema = JsonNode.Parse(DiagnosisSchema)!;
        schema["properties"]!["evidence"]!["items"]!["enum"] = JsonSerializer.SerializeToNode(errorCodes, Documents.Json);
        var mayRecommendReplay = DiagnosisRules.CanRecommendReplay(context);
        var reply = await Ask<AiFailure>("diagnosis",
            """
            Explain the probable integration failure and suggest a correction for human review.
            In evidence, copy at least one exact identifier from errorCodes. Do not cite the format, stage, processing events,
            mapping operations, or prose as evidence identifiers. Use those fields only as context.
            Keep the probable cause and corrective action nonempty and at most 1000 characters each. Express confidence from 0 to 1.
            Set retryRecommended to false when mayRecommendReplay is false.
            Never execute commands, change records or approve actions.
            """,
            new
            {
                errorCodes, documentType = context.Type.ToString(), stage = context.Stage.ToString(),
                format = context.Format.ToString(),
                processingEvents = context.ProcessingEvents.Where(value =>
                    Enum.GetNames<TransactionStatus>().Contains(value) || value is "Lease expired" or "Retry scheduled").Take(8),
                mappingOperations = context.MappingOperations.Where(Mapping.Operations.Contains).Distinct().Take(8),
                context.DeliveryFailure, mayRecommendReplay
            }, schema.ToJsonString(), cancel);
        var result = reply.Value;
        if (result is null)
            return DiagnosisRules.Diagnose(context, reply.Reason ?? "OpenAI returned no diagnosis.") with { Usage = reply.Usage };

        var rejection = result switch
        {
            { Evidence: null or { Length: 0 } } => "missing_evidence",
            { Evidence.Length: > 30 } => "too_many_evidence_items",
            _ when result.Evidence.Any(code => !errorCodes.Contains(code, StringComparer.Ordinal)) => "unknown_evidence_identifier",
            { Confidence: < 0 or > 1 } => "confidence_out_of_range",
            { ProbableCause: null or { Length: 0 or > 1000 } } => "invalid_probable_cause_length",
            { CorrectiveAction: null or { Length: 0 or > 1000 } } => "invalid_corrective_action_length",
            _ => null
        };
        if (rejection is null)
            return new("OpenAI", result.ProbableCause!, result.Evidence!.Distinct().ToArray(), result.CorrectiveAction!,
                result.RetryRecommended && mayRecommendReplay, result.Confidence, true, Usage: reply.Usage);

        Volatile.Write(ref availability, "invalidResponse");
        logger.LogWarning("AI diagnosis failed local validation ({ValidationCode})", rejection);
        return DiagnosisRules.Diagnose(context, $"OpenAI diagnosis failed local validation ({rejection}).") with { Usage = reply.Usage };
    }

    private record Reply<T>(T? Value, string? Reason, ProviderUsage? Usage = null);

    private async Task<Reply<T>> Ask<T>(string name, string instructions, object input, string schema, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (config["AI:ApiKey"]?.Trim() is not { Length: > 0 } key)
            return new(default, "Hosted OpenAI is not configured.");
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < Interlocked.Read(ref retryAfter))
            return new(default, "Hosted OpenAI is temporarily unavailable after a previous request.");
        var message = JsonSerializer.Serialize(input, Documents.Json);
        if (Encoding.UTF8.GetByteCount(message) > Math.Clamp(config.GetValue("AI:MaxInputBytes", 32_768), 256, 65_536))
            return new(default, "The sanitized input exceeds the configured OpenAI size limit.");
        if (!await concurrency.WaitAsync(0, cancel))
            return new(default, "The OpenAI request limit is busy. Try again later.");

        var timer = Stopwatch.StartNew();
        ProviderUsage? usage = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(config.GetValue("AI:TimeoutMs", 20_000), 50, 60_000)));
        try
        {
            var options = new OpenAI.OpenAIClientOptions
            {
                RetryPolicy = new ClientRetryPolicy(Math.Clamp(config.GetValue("AI:MaxRetries", 1), 0, 2))
            };
            if (transport is not null) options.Transport = transport;
            var model = string.IsNullOrWhiteSpace(config["AI:Model"]) ? "gpt-4.1-mini" : config["AI:Model"]!.Trim();
            var client = new ChatClient(model, new ApiKeyCredential(key), options);
            ChatCompletion completion = await client.CompleteChatAsync(
                [new SystemChatMessage(instructions), new UserChatMessage(message)],
                new ChatCompletionOptions
                {
                    ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat(name, BinaryData.FromString(schema), jsonSchemaIsStrict: true),
                    MaxOutputTokenCount = Math.Clamp(config.GetValue("AI:MaxOutputTokens", 3500), 100, 4000)
                }, budget.Token);
            usage = new(completion.Model ?? model, timer.ElapsedMilliseconds,
                completion.Usage?.InputTokenCount, completion.Usage?.OutputTokenCount);
            var content = completion.Content.Count == 1 ? completion.Content[0].Text : null;
            if (completion.FinishReason != ChatFinishReason.Stop || content is null ||
                Encoding.UTF8.GetByteCount(content) > Math.Clamp(config.GetValue("AI:MaxResponseBytes", 32_768), 128, 65_536))
                return Failed("invalidResponse", "OpenAI returned an incomplete, refused, or oversized response.");
            var result = JsonSerializer.Deserialize<T>(content, StrictJson);
            if (result is null) return Failed("invalidResponse", "OpenAI returned an empty structured response.");
            Volatile.Write(ref availability, "available");
            return new(result, null, usage);
        }
        catch (ClientResultException ex) when (!cancel.IsCancellationRequested)
        {
            return ex.Status switch
            {
                401 or 403 => Failed("authenticationFailed", "OpenAI authentication failed. Check server-side credentials and model access.", 30),
                429 => Failed("rateLimited", "OpenAI rate-limited the request. Try again later.", 30),
                _ => Failed("unavailable", "OpenAI could not complete the request.", 10)
            };
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        { return Failed("timedOut", "The OpenAI request timed out."); }
        catch (JsonException) when (!cancel.IsCancellationRequested)
        { return Failed("invalidResponse", "OpenAI returned an invalid structured response."); }
        catch (HttpRequestException) when (!cancel.IsCancellationRequested)
        { return Failed("unavailable", "OpenAI could not be reached.", 10); }
        finally
        {
            logger.LogInformation("AI {Operation} completed in {LatencyMs} ms with {InputTokens} input and {OutputTokens} output tokens",
                name, timer.ElapsedMilliseconds, usage?.InputTokens, usage?.OutputTokens);
            concurrency.Release();
        }

        Reply<T> Failed(string state, string reason, int cooldownSeconds = 0)
        {
            Volatile.Write(ref availability, state);
            if (cooldownSeconds > 0)
                Interlocked.Exchange(ref retryAfter, DateTimeOffset.UtcNow.AddSeconds(cooldownSeconds).ToUnixTimeMilliseconds());
            logger.LogWarning("AI {Operation} provider state {State}", name, state);
            return new(default, reason, usage);
        }
    }
}
