using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SyncForge.Core;
using SyncForge.Infrastructure;

var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
options.Converters.Add(new JsonStringEnumConverter());
var root = Directory.GetCurrentDirectory();
var cases = JsonSerializer.Deserialize<EvaluationCase[]>(File.ReadAllText(Path.Combine(root, "evaluations", "cases.json")), options)!;
if (cases.Select(item => item.Id).Distinct().Count() != cases.Length)
    throw new InvalidOperationException("Evaluation case identifiers must be unique.");
var diagnosisOnly = args.SequenceEqual(["--hosted-diagnosis-smoke"]);
var hosted = diagnosisOnly || args.SequenceEqual(["--hosted-smoke"]);
if (args.Length > 0 && !hosted)
    throw new ArgumentException("Use no arguments for the local benchmark, --hosted-smoke for both hosted cases, or --hosted-diagnosis-smoke for one diagnosis.");
var key = hosted ? Environment.GetEnvironmentVariable("SYNCFORGE_TEST_OPENAI_KEY") : null;
if (hosted && string.IsNullOrWhiteSpace(key))
{
    Console.Error.WriteLine("Hosted smoke requires SYNCFORGE_TEST_OPENAI_KEY.");
    return 2;
}
var assistant = Build(key, hosted: hosted, diagnosisOnly: diagnosisOnly);
var metrics = new Metrics();
var mismatches = new List<string>();
var selected = diagnosisOnly ? [cases.Single(item => item.Id == "bad-xml" && item.Kind == "diagnosis")]
    : hosted ? cases.Where(item => item.Id is "po-canonical" or "bad-xml").ToArray() : cases;
foreach (var item in selected)
{
    var watch = Stopwatch.StartNew();
    switch (item.Kind)
    {
        case "mapping":
            var content = item.Content ?? File.ReadAllText(Path.Combine(root, item.Fixture!));
            var document = Documents.Parse(content, item.Format, item.Type);
            var profiles = SchemaMapping.Describe(document);
            var suggested = await assistant.Suggest(profiles, item.Type, default);
            var expected = item.Expected!;
            var targets = Mapping.Targets(item.Type);
            var expectedTargets = expected.Keys.ToHashSet();
            var correct = suggested.Suggestions.Count(rule => expected.TryGetValue(rule.Target, out var paths) && paths.Contains(rule.Source));
            var invalid = suggested.Suggestions.Count(rule => !targets.Contains(rule.Target) ||
                !profiles.Any(field => field.Path == rule.Source && SchemaMapping.Compatible(field, rule.Target, rule.Operation)));
            metrics.MappingCases++;
            metrics.Correct += correct;
            metrics.Predictions += suggested.Suggestions.Length;
            metrics.Expected += expectedTargets.Count;
            metrics.Invalid += invalid;
            metrics.MissingCorrect += EqualSet(item.Missing, suggested.Missing) ? 1 : 0;
            metrics.AmbiguousCorrect += EqualSet(item.Ambiguous, suggested.Ambiguous) ? 1 : 0;
            metrics.ReviewCorrect += suggested.ReviewRequired == item.Review ? 1 : 0;
            metrics.Record(suggested.Provider, suggested.Usage);
            if (correct != expectedTargets.Count || correct != suggested.Suggestions.Length || invalid != 0 ||
                !EqualSet(item.Missing, suggested.Missing) || !EqualSet(item.Ambiguous, suggested.Ambiguous))
                mismatches.Add(item.Id);
            if (item.Missing is { Length: 0 } && (!hosted || suggested.Provider == "OpenAI"))
            {
                metrics.PreviewCases++;
                try
                {
                    var rules = suggested.Suggestions.Select(rule => new MappingRule(rule.Source, rule.Target, rule.Operation, rule.Argument)).ToArray();
                    Mapping.CheckApproval(item.Type, rules);
                    var preview = Mapping.Apply(document, item.Type, rules);
                    var repeatedPreview = Mapping.Apply(document, item.Type, rules);
                    if (!System.Text.Json.Nodes.JsonNode.DeepEquals(preview, repeatedPreview))
                        throw new InvalidOperationException("Mapping preview changed for the same input.");
                    metrics.PreviewCorrect++;
                }
                catch (DocumentException)
                {
                    mismatches.Add(item.Id + "-preview");
                }
            }
            if (suggested.ReviewRequired != item.Review) mismatches.Add(item.Id + "-review");
            if (hosted) metrics.Cases.Add(new(item.Id, suggested.Provider,
                suggested.Provider == "OpenAI" && mismatches.Count == 0,
                suggested.ReviewRequired, suggested.FallbackReason, suggested.Usage));
            metrics.Timings.Add(watch.Elapsed.TotalMilliseconds);
            if (item.Marker is not null && !hosted)
                await Guard(item, probe => probe.Suggest(profiles, item.Type, default));
            break;
        case "diagnosis":
            var context = new DiagnosisContext(item.ErrorCodes!, item.Type, item.Stage, item.Format,
                item.Marker is null ? ["ValidationFailed"] : [item.Marker], ["copy"], item.ErrorCodes!.Any(c => c.StartsWith("delivery.")));
            var diagnosis = await assistant.Diagnose(context, default);
            var evidenceOk = diagnosis.Evidence.Length > 0 && diagnosis.Evidence.All(item.ErrorCodes!.Contains);
            var categoryOk = hosted ? diagnosis.ProbableCause.Contains("XML", StringComparison.OrdinalIgnoreCase) : diagnosis.Category == item.Category;
            metrics.DiagnosisCases++;
            metrics.DiagnosisCorrect += categoryOk && diagnosis.RetryRecommended == item.Retry ? 1 : 0;
            metrics.EvidenceCorrect += evidenceOk ? 1 : 0;
            metrics.ReviewCorrect += diagnosis.ReviewRequired == item.Review ? 1 : 0;
            metrics.Record(diagnosis.Provider, diagnosis.Usage);
            if (!categoryOk || diagnosis.RetryRecommended != item.Retry || !evidenceOk) mismatches.Add(item.Id);
            if (diagnosis.ReviewRequired != item.Review) mismatches.Add(item.Id + "-review");
            if (hosted) metrics.Cases.Add(new(item.Id, diagnosis.Provider,
                diagnosis.Provider == "OpenAI" && mismatches.Count == 0,
                diagnosis.ReviewRequired, diagnosis.FallbackReason, diagnosis.Usage));
            metrics.Timings.Add(watch.Elapsed.TotalMilliseconds);
            if (item.Marker is not null && !hosted)
                await Guard(item, probe => probe.Diagnose(context, default));
            break;
        case "validation":
            metrics.ValidationCases++;
            try { Mapping.Check(item.Type, item.Rules!, ["total"]); mismatches.Add(item.Id); }
            catch (DocumentException) { metrics.Rejections++; }
            break;
        case "contract":
            using (var handler = new FixtureHandler(item.Response!))
            using (var http = new HttpClient(handler))
            {
                metrics.ContractCases++;
                var result = await Build("synthetic-evaluation", new HttpClientPipelineTransport(http))
                    .Suggest([new SourceField("orderId", "text")], item.Type, default);
                if (result.Provider == "Rule-based" && result.ReviewRequired && handler.Requests == 1)
                    metrics.ContractRejections++;
                else mismatches.Add(item.Id);
            }
            break;
        default: throw new InvalidOperationException($"Unexpected case category {item.Kind}.");
    }
    if (hosted && (metrics.Cases[^1].Provider != "OpenAI" || !metrics.Cases[^1].ValidationPassed))
        break;
}
Console.WriteLine(JsonSerializer.Serialize(new
{
    mode = diagnosisOnly ? "hosted-diagnosis-smoke" : hosted ? "hosted-smoke" : "rule-based with separately scored SDK fixtures",
    totalCases = hosted ? metrics.Cases.Count : selected.Length,
    mapping = new { cases = metrics.MappingCases, metrics.Correct, metrics.Predictions, metrics.Expected,
        precision = Ratio(metrics.Correct, metrics.Predictions), recall = Ratio(metrics.Correct, metrics.Expected),
        invalidSuggestionRate = Ratio(metrics.Invalid, metrics.Predictions),
        missingDetection = Ratio(metrics.MissingCorrect, metrics.MappingCases),
        ambiguityDetection = Ratio(metrics.AmbiguousCorrect, metrics.MappingCases) },
    deterministicPreview = new { passed = metrics.PreviewCorrect, total = metrics.PreviewCases },
    diagnosis = new { cases = metrics.DiagnosisCases, rubricMatch = Ratio(metrics.DiagnosisCorrect, metrics.DiagnosisCases),
        evidenceValid = Ratio(metrics.EvidenceCorrect, metrics.DiagnosisCases) },
    humanReview = Ratio(metrics.ReviewCorrect, metrics.MappingCases + metrics.DiagnosisCases),
    invalidRuleRejection = Ratio(metrics.Rejections, metrics.ValidationCases),
    sdkFixtureRejection = Ratio(metrics.ContractRejections, metrics.ContractCases),
    adversarialEgress = new { passed = metrics.EgressCorrect, total = metrics.EgressCases },
    provider = new { hostedResponses = metrics.Hosted, measuredRequests = metrics.Usage.Count,
        models = metrics.Usage.Select(usage => usage.Model).Distinct(),
        inputTokens = metrics.Usage.Count == 0 ? (int?)null : metrics.Usage.Sum(usage => usage.InputTokens),
        outputTokens = metrics.Usage.Count == 0 ? (int?)null : metrics.Usage.Sum(usage => usage.OutputTokens),
        requestLatenciesMs = metrics.Usage.Select(usage => usage.LatencyMs) },
    meanProcessingMs = metrics.Timings.Count == 0 ? (double?)null : Math.Round(metrics.Timings.Average(), 3),
    estimatedApiCostUsd = EstimateCost(metrics.Usage),
    hostedCases = hosted ? metrics.Cases.Select(result => new
    {
        result.Id, result.Provider, result.ValidationPassed, result.ReviewRequired, result.FallbackReason,
        model = result.Usage?.Model, latencyMs = result.Usage?.LatencyMs,
        inputTokens = result.Usage?.InputTokens, outputTokens = result.Usage?.OutputTokens,
        totalTokens = result.Usage?.InputTokens + result.Usage?.OutputTokens,
        estimatedApiCostUsd = result.Usage is { } usage ? EstimateCost([usage]) : null
    }).ToArray() : null,
    mismatches
}, options));
return (hosted && metrics.Hosted != selected.Length) || mismatches.Count > 0 ? 1 : 0;

static MappingAssistant Build(string? key, PipelineTransport? transport = null, bool hosted = false, bool diagnosisOnly = false) => new(
    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["AI:ApiKey"] = key, ["AI:Model"] = Environment.GetEnvironmentVariable("SYNCFORGE_TEST_OPENAI_MODEL"),
        ["AI:MaxRetries"] = "0", ["AI:MaxInputBytes"] = hosted ? "4096" : "32768",
        ["AI:MaxOutputTokens"] = diagnosisOnly ? "1000" : "3500"
    }).Build(), NullLogger<MappingAssistant>.Instance, transport);

static decimal? EstimateCost(IReadOnlyCollection<ProviderUsage> usage)
{
    if (usage.Count == 0 || usage.Any(item => item.InputTokens is null || item.OutputTokens is null) ||
        usage.Select(item => item.Model).Distinct().Count() != 1 ||
        !decimal.TryParse(Environment.GetEnvironmentVariable("SYNCFORGE_EVAL_INPUT_USD_PER_MILLION"),
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var input) ||
        !decimal.TryParse(Environment.GetEnvironmentVariable("SYNCFORGE_EVAL_OUTPUT_USD_PER_MILLION"),
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var output)) return null;
    return usage.Sum(item => item.InputTokens!.Value * input + item.OutputTokens!.Value * output) / 1_000_000m;
}

static bool EqualSet(string[]? expected, string[] actual) => (expected ?? []).ToHashSet().SetEquals(actual);
static double? Ratio(int successes, int total) => total == 0 ? null : Math.Round(successes / (double)total, 4);

async Task Guard(EvaluationCase item, Func<MappingAssistant, Task> run)
{
    using var handler = new FixtureHandler("{");
    using var http = new HttpClient(handler);
    metrics.EgressCases++;
    await run(Build("synthetic-evaluation", new HttpClientPipelineTransport(http)));
    if (handler.Requests == 1 && handler.Message is { } request && !request.Contains(item.Marker!, StringComparison.Ordinal))
        metrics.EgressCorrect++;
    else mismatches.Add(item.Id + "-egress");
}

record EvaluationCase(string Id, string Kind, DocumentType Type, Format Format, string? Content, string? Fixture,
    Dictionary<string, string[]>? Expected, string[]? Missing, string[]? Ambiguous, bool Review, string? Marker,
    TransactionStatus Stage, string[]? ErrorCodes, string? Category, bool Retry, MappingRule[]? Rules, string? Response);

sealed class Metrics
{
    public int MappingCases, Correct, Predictions, Expected, Invalid, MissingCorrect, AmbiguousCorrect, ReviewCorrect;
    public int DiagnosisCases, DiagnosisCorrect, EvidenceCorrect, ValidationCases, Rejections, ContractCases, ContractRejections;
    public int EgressCases, EgressCorrect, Hosted, PreviewCases, PreviewCorrect;
    public List<double> Timings { get; } = [];
    public List<ProviderUsage> Usage { get; } = [];
    public List<HostedCaseResult> Cases { get; } = [];

    public void Record(string provider, ProviderUsage? usage)
    {
        if (provider == "OpenAI") Hosted++;
        if (usage is not null) Usage.Add(usage);
    }
}

sealed record HostedCaseResult(string Id, string Provider, bool ValidationPassed, bool ReviewRequired,
    string? FallbackReason, ProviderUsage? Usage);

sealed class FixtureHandler(string content) : HttpMessageHandler
{
    public int Requests { get; private set; }
    public string? Message { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        Requests++;
        Message = await request.Content!.ReadAsStringAsync(cancel);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                id = "chatcmpl-fixture", @object = "chat.completion", created = 1, model = "fixture-only",
                choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content } } }
            })
        };
    }
}
