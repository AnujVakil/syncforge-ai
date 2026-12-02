using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SyncForge.Core;

public record MappingRule(string? Source, string Target, string Operation = "copy", string? Argument = null,
    string? Default = null, bool Required = false);
public record Suggestion(string Source, string Target, string Operation, decimal? Confidence, string Explanation,
    string? SourceType = null, string? TargetType = null, string? Argument = null);
public record ProviderUsage(string Model, long LatencyMs, int? InputTokens, int? OutputTokens);
public record MappingSuggestion(string Provider, Suggestion[] Suggestions, string[] Missing, string[] Ambiguous,
    string[] Warnings, bool ReviewRequired, string? FallbackReason = null, ProviderUsage? Usage = null);

public static partial class Mapping
{
    public static readonly Dictionary<DocumentType, string[]> Required = new()
    {
        [DocumentType.PurchaseOrder] = ["orderId", "orderDate", "lines", "lines[].productId", "lines[].quantity", "lines[].unitPrice"],
        [DocumentType.Shipment] = ["shipmentId", "orderId", "shipmentDate", "items", "items[].productId", "items[].quantity"],
        [DocumentType.Invoice] = ["invoiceId", "orderId", "invoiceDate", "total"],
        [DocumentType.Acknowledgment] = ["groupControl", "transactionControl", "accepted"]
    };

    private static readonly string[] AddressFields = ["street", "city", "region", "postalCode", "country"];
    public static string[] Targets(DocumentType type)
    {
        var optional = type switch
        {
            DocumentType.PurchaseOrder => new[] { "buyerId", "supplierId", "currency", "total", "lines[].amount" }
                .Concat(AddressFields.Select(field => "deliveryAddress." + field)),
            DocumentType.Shipment => new[] { "carrier", "trackingNumber", "status", "items[].packageId" }
                .Concat(AddressFields.SelectMany(field => new[] { "origin." + field, "destination." + field })),
            DocumentType.Invoice => ["currency", "tax", "lines[].productId", "lines[].quantity", "lines[].unitPrice", "lines[].amount"],
            _ => Array.Empty<string>()
        };
        return Required[type].Concat(optional).Where(path => path is not ("lines" or "items")).ToArray();
    }

    public static readonly string[] Operations = ["copy", "trim", "upper", "decimal", "date", "enum", "multiply"];

    [GeneratedRegex(@"^[a-zA-Z_][a-zA-Z0-9_]*(\[\])?(\.[a-zA-Z_][a-zA-Z0-9_]*(\[\])?)*$")]
    private static partial Regex PathPattern();

    public static void Check(DocumentType type, MappingRule[] rules, IReadOnlyCollection<string>? schema = null)
    {
        var targets = Targets(type);
        var used = new HashSet<string>();
        if (rules.Length is 0 or > 128)
            throw new DocumentException("mapping.size", "rules", "Provide between 1 and 128 rules.");
        foreach (var rule in rules)
        {
            if (rule is null || rule.Target is null || !targets.Contains(rule.Target) || !used.Add(rule.Target) ||
                !Operations.Contains(rule.Operation) ||
                (rule.Source is null ? rule.Default is null : rule.Source.Length > 100 || !PathPattern().IsMatch(rule.Source) ||
                    (schema is not null && !schema.Contains(rule.Source))) ||
                (rule.Target.Contains("[]") && !(rule.Source?.Contains("[].") ?? false)))
                throw new DocumentException("mapping.rule", rule?.Target ?? "", "Rule has an invalid path, operation, or duplicate target.");
            if (rule.Target.Contains("[]") && rule.Source!.Count(c => c == '[') != 1)
                throw new DocumentException("mapping.array", rule.Target, "Use one repeated source level for each target line.");
            var typeName = SchemaMapping.TargetType(rule.Target);
            var allowed = rule.Operation switch
            {
                "decimal" or "multiply" => typeName == "number",
                "date" => typeName == "date",
                "trim" or "upper" => typeName == "text",
                _ => true
            };
            if (!allowed || (rule.Operation == "multiply" &&
                (!decimal.TryParse(rule.Argument, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var factor) || factor <= 0)))
                throw new DocumentException("mapping.rule", rule.Target, "Operation is incompatible with the target or requires a positive conversion factor.");
            if (rule.Operation == "enum")
            {
                try
                {
                    if (rule.Argument is not { Length: > 0 and <= 8192 } ||
                        JsonNode.Parse(rule.Argument) is not JsonObject choices || choices.Count is 0 or > 128 ||
                        choices.Any(choice => !MatchesTarget(choice.Value, typeName)))
                        throw new FormatException();
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException or ArgumentException)
                { throw new DocumentException("mapping.rule", rule.Target, "Enumeration mappings require a bounded JSON object with valid target values."); }
            }
            if (rule.Default is not null)
            {
                var value = Convert(null, rule);
                if (!MatchesTarget(value, typeName))
                    throw new DocumentException("mapping.default", rule.Target, "Default does not produce the required target type.");
            }
        }
    }

    private static bool MatchesTarget(JsonNode? value, string typeName) => value is JsonValue scalar && typeName switch
    {
        "number" => scalar.GetValueKind() == System.Text.Json.JsonValueKind.Number,
        "boolean" => scalar.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False,
        "date" => DateOnly.TryParseExact(scalar.ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        _ => scalar.GetValueKind() == System.Text.Json.JsonValueKind.String
    };

    public static void CheckApproval(DocumentType type, MappingRule[] rules)
    {
        Check(type, rules);
        var missing = Required[type].Intersect(Targets(type)).Except(rules.Select(rule => rule.Target)).ToArray();
        if (missing.Length > 0)
            throw new DocumentException(missing.Select(path =>
                new ValidationIssue("mapping.target_required", path, "Supply a rule for this required target before approval.")).ToArray());
    }

    public static IEnumerable<JsonNode?> Read(JsonNode? node, string path)
    {
        if (node is null) yield break;
        var parts = path.Split('.', 2);
        var array = parts[0].EndsWith("[]", StringComparison.Ordinal);
        var key = array ? parts[0][..^2] : parts[0];
        if (node is not JsonObject obj || !obj.TryGetPropertyValue(key, out var value)) yield break;
        IEnumerable<JsonNode?> values = array
            ? value is JsonArray list ? list : value is JsonObject ? new[] { value } : Array.Empty<JsonNode?>()
            : new[] { value };
        foreach (var item in values)
        {
            if (parts.Length == 1) yield return item;
            else foreach (var child in Read(item, parts[1]).DefaultIfEmpty()) yield return child;
        }
    }

    public static string[] Schema(JsonObject obj)
    {
        var fields = new HashSet<string>();
        Visit(obj, "");
        return fields.Order(StringComparer.Ordinal).Take(256).ToArray();

        void Visit(JsonNode? node, string prefix)
        {
            if (node is JsonObject record)
                foreach (var (key, value) in record) Visit(value, prefix.Length == 0 ? key : prefix + "." + key);
            else if (node is JsonArray list)
                foreach (var item in list.Take(32)) Visit(item, prefix + "[]");
            else if (prefix.Length <= 100 && PathPattern().IsMatch(prefix)) fields.Add(prefix);
        }
    }

    public static JsonObject Apply(JsonObject source, DocumentType type, MappingRule[] rules)
    {
        Check(type, rules);
        var output = new JsonObject();
        foreach (var rule in rules)
        {
            var arrayOffset = rule.Source?.IndexOf("[].", StringComparison.Ordinal) ?? -1;
            if (rule.Target.Contains("[]"))
            {
                if (arrayOffset < 0) throw new DocumentException("mapping.array", rule.Target, "Map a field inside the source array.");
                var rows = Read(source, rule.Source![..(arrayOffset + 2)]).ToArray();
                var target = rule.Target.Split("[].", 2);
                if (output[target[0]] is not JsonArray result)
                    output[target[0]] = result = new JsonArray();
                if (result.Count != 0 && result.Count != rows.Length)
                    throw new DocumentException("mapping.array", rule.Target, "Mapped arrays must have matching row counts.");
                for (var i = 0; i < rows.Length; i++)
                {
                    if (result.Count == i) result.Add(new JsonObject());
                    var value = Read(rows[i], rule.Source[(arrayOffset + 3)..]).FirstOrDefault();
                    Assign(result[i]!.AsObject(), target[1], Convert(value, rule));
                }
            }
            else
            {
                var values = rule.Source is null ? [] : Read(source, rule.Source).ToArray();
                var value = values.FirstOrDefault();
                if (values.Skip(1).Any(candidate => !JsonNode.DeepEquals(value, candidate)))
                    throw new DocumentException("mapping.repeated_value", rule.Target, "Repeated source values must agree for a single target field.");
                Assign(output, rule.Target, Convert(value, rule));
            }
        }
        return Documents.Validate(output, type);
    }

    private static void Assign(JsonObject output, string path, JsonNode? value)
    {
        if (value is null) return;
        var parts = path.Split('.');
        foreach (var part in parts[..^1])
        {
            if (output[part] is not JsonObject child) output[part] = child = new JsonObject();
            output = child;
        }
        output[parts[^1]] = value;
    }

    private static JsonNode? Convert(JsonNode? value, MappingRule rule)
    {
        value ??= JsonValue.Create(rule.Default);
        if (value is null)
        {
            if (rule.Required) throw new DocumentException("mapping.required", rule.Target, "Source value is missing.");
            return null;
        }
        var text = value.ToString();
        var culture = CultureInfo.InvariantCulture;
        const NumberStyles decimalStyle = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        try
        {
            return rule.Operation switch
            {
                "copy" => value.DeepClone(),
                "trim" => JsonValue.Create(text.Trim()),
                "upper" => JsonValue.Create(text.ToUpperInvariant()),
                "decimal" => JsonValue.Create(decimal.Parse(text.Trim(), decimalStyle, culture)),
                "date" => JsonValue.Create(DateOnly.ParseExact(text, rule.Argument ?? "yyyy-MM-dd", culture).ToString("yyyy-MM-dd", culture)),
                "multiply" => JsonValue.Create(decimal.Parse(text.Trim(), decimalStyle, culture) * decimal.Parse(rule.Argument ?? "", decimalStyle, culture)),
                "enum" => JsonNode.Parse(rule.Argument ?? "{}")?[text]?.DeepClone() ?? throw new FormatException(),
                _ => throw new FormatException()
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or
            InvalidOperationException or System.Text.Json.JsonException)
        {
            throw new DocumentException("mapping.convert", rule.Target, "Source value could not be converted by the selected rule.");
        }
    }

    public static MappingSuggestion Suggest(string[] fields, DocumentType type)
    {
        var suggestions = new List<Suggestion>();
        var ambiguous = new List<string>();
        foreach (var target in Targets(type))
        {
            var matching = fields.Where(source => Normalize(Leaf(source)) == Normalize(Leaf(target)) &&
                (!target.Contains("[]") || source.Contains("[]"))).ToArray();
            if (matching.Length == 1)
                suggestions.Add(new(matching[0], target, "copy", null, "Source and target field names match."));
            else if (matching.Length > 1)
                ambiguous.Add(target);
        }
        var missing = Required[type].Intersect(Targets(type)).Except(suggestions.Select(s => s.Target)).ToArray();
        return new("Rule-based", suggestions.ToArray(), missing, ambiguous.ToArray(), [], true);

        static string Leaf(string path) => path.Split('.')[^1];
        static string Normalize(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }
}
