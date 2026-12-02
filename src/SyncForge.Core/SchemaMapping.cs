using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncForge.Core;

public record SourceField(string Path, string Type, string? DateFormat = null);

public static class SchemaMapping
{
    private static readonly Dictionary<string, string[]> Aliases = new()
    {
        ["orderId"] = ["orderNumber", "orderNo", "purchaseReference", "poNumber", "poId"],
        ["orderDate"] = ["createdOn", "purchaseDate", "poDate"],
        ["shipmentId"] = ["shipmentNumber", "asnNumber", "dispatchId"],
        ["shipmentDate"] = ["shipDate", "dispatchedOn"],
        ["invoiceId"] = ["invoiceNumber", "invoiceNo", "billingReference"],
        ["invoiceDate"] = ["billingDate", "issuedOn"],
        ["productId"] = ["sku", "itemCode", "productCode", "itemNumber"],
        ["quantity"] = ["qty", "unitCount", "orderedQty", "shippedQty"],
        ["unitPrice"] = ["priceEach", "pricePerUnit"],
        ["total"] = ["invoiceTotal", "grandTotal", "totalAmount"],
        ["currency"] = ["currencyCode"],
        ["trackingNumber"] = ["trackingId", "trackingCode"]
    };

    private static readonly Dictionary<string, string> KnownNames = Enum.GetValues<DocumentType>()
        .SelectMany(Mapping.Targets).Select(Leaf).Distinct().SelectMany(target =>
            new[] { target }.Concat(Aliases.GetValueOrDefault(target) ?? []).Select(name => (name, target)))
        .GroupBy(entry => Normal(entry.name)).Where(group => group.Select(entry => entry.target).Distinct().Count() == 1)
        .ToDictionary(group => group.Key, group => group.First().target);

    public static string Leaf(string path) => path.Split('.')[^1];
    private static string Normal(string name) => new(name.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    public static string? Hint(string path) => KnownNames.GetValueOrDefault(Normal(Leaf(path)));

    public static string TargetType(string path) => Leaf(path) switch
    {
        "quantity" or "unitPrice" or "amount" or "total" or "tax" => "number",
        "orderDate" or "shipmentDate" or "invoiceDate" => "date",
        "accepted" => "boolean",
        _ => "text"
    };

    public static SourceField[] Describe(JsonObject document) => Mapping.Schema(document).Select(path =>
    {
        var values = Mapping.Read(document, path).OfType<JsonValue>().Where(value => !string.IsNullOrWhiteSpace(value.ToString()))
            .Take(32).ToArray();
        var kinds = values.Select(value => value.GetValueKind()).Distinct().ToArray();
        if (kinds.Length != 1) return new SourceField(path, kinds.Length == 0 ? "unobserved" : "mixed");
        if (kinds[0] == JsonValueKind.Number) return new SourceField(path, "number");
        if (kinds[0] is JsonValueKind.True or JsonValueKind.False)
            return new SourceField(path, "boolean");
        if (kinds[0] != JsonValueKind.String) return new SourceField(path, "unknown");
        var texts = values.Select(value => value.ToString()).ToArray();
        var dateFormats = Hint(path) is { } hint && TargetType(hint) == "date"
            ? new[] { "yyyy-MM-dd", "yyyyMMdd", "yyyy/MM/dd" } : ["yyyy-MM-dd", "yyyy/MM/dd"];
        var pattern = dateFormats.FirstOrDefault(format => texts.All(v =>
            DateOnly.TryParseExact(v, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)));
        if (pattern is not null) return new SourceField(path, "date", pattern);
        return new SourceField(path, texts.All(v => decimal.TryParse(v, NumberStyles.AllowLeadingSign |
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)) ? "numericText" : "text");
    }).ToArray();

    public static string? Operation(SourceField source, string target)
    {
        if (target.Contains("[]", StringComparison.Ordinal) &&
            (!source.Path.Contains("[].", StringComparison.Ordinal) || source.Path.Count(c => c == '[') != 1)) return null;
        return (source.Type, TargetType(target)) switch
        {
            ("number", "number") or ("boolean", "boolean") or ("text" or "numericText" or "date", "text") => "copy",
            ("numericText", "number") => "decimal",
            ("date", "date") => source.DateFormat is null or "yyyy-MM-dd" ? "copy" : "date",
            ("unknown", _) => "copy",
            _ => null
        };
    }

    public static bool Compatible(SourceField source, string target, string operation)
    {
        var expected = Operation(source, target);
        if (expected is null) return false;
        if (source.Type == "unknown") return operation == "copy";
        return operation == expected
            || (TargetType(target) == "text" && operation is "trim" or "upper")
            || (source.Type == "number" && TargetType(target) == "number" && operation == "decimal")
            || (source.Type == "date" && operation == "date");
    }

    public static MappingSuggestion Suggest(SourceField[] fields, DocumentType type)
    {
        var suggestions = new List<Suggestion>();
        var ambiguous = new List<string>();
        var warnings = new List<string>();
        foreach (var target in Mapping.Targets(type))
        {
            var candidates = fields.Where(field => Hint(field.Path) == Leaf(target) && Operation(field, target) != null && MatchesContext(field.Path, target)).ToArray();
            var exact = candidates.Where(field => Normal(Leaf(field.Path)) == Normal(Leaf(target))).ToArray();
            if (exact.Length > 0) candidates = exact;
            if (candidates.Length > 1 && candidates.Any(candidate => candidate.Path == target))
                candidates = candidates.Where(candidate => candidate.Path == target).ToArray();
            if (candidates.Length > 1) { ambiguous.Add(target); continue; }
            if (candidates.Length == 0)
            {
                if (fields.Any(field => Hint(field.Path) == Leaf(target)))
                    warnings.Add($"A candidate for {target} has an incompatible type or nesting.");
                continue;
            }
            var source = candidates[0];
            var operation = Operation(source, target)!;
            suggestions.Add(new(source.Path, target, operation, null,
                exact.Length > 0 ? "Matching field name and compatible shape." : "Recognized business field alias.",
                source.Type, TargetType(target), operation == "date" ? source.DateFormat : null));
        }
        return new("Rule-based", suggestions.ToArray(), Missing(type, suggestions), ambiguous.ToArray(), warnings.ToArray(), true);
    }

    private static bool MatchesContext(string path, string target)
    {
        var parent = target.Split('.')[0];
        return parent is not ("origin" or "destination" or "deliveryAddress") ||
            path.Split('.').SkipLast(1).Any(part => Normal(part) == Normal(parent));
    }

    public static string[] Missing(DocumentType type, IEnumerable<Suggestion> suggestions) =>
        Mapping.Required[type].Intersect(Mapping.Targets(type)).Except(suggestions.Select(s => s.Target)).ToArray();
}
