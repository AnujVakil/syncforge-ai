using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace SyncForge.Core;

public static class DocumentOutput
{
    public static string Write(JsonObject document, Format format) => format switch
    {
        Format.Json => document.ToJsonString(),
        Format.Xml => Element("document", document).ToString(),
        Format.Csv => Csv(document),
        _ => throw new DocumentException("output.format", "format", "X12 output is available as a functional acknowledgment.")
    };

    private static XElement Element(string name, JsonNode? node) => node switch
    {
        JsonObject obj => new XElement(XmlConvert.EncodeLocalName(name), obj.Select(pair => Element(pair.Key, pair.Value))),
        JsonArray array => new XElement(name, array.Select(item => Element("item", item))),
        _ => new XElement(name, node?.ToString())
    };

    private static string Csv(JsonObject document)
    {
        var headers = document.Select(pair => pair.Key);
        var values = document.Select(pair => pair.Value is JsonValue scalar && scalar.TryGetValue<string>(out var text)
            ? Escape(SpreadsheetText(text))
            : Escape(pair.Value?.ToString() ?? ""));
        return string.Join(',', headers.Select(name => Escape(SpreadsheetText(name)))) + "\r\n" + string.Join(',', values) + "\r\n";
    }

    private static string SpreadsheetText(string value)
    {
        var trimmed = value.AsSpan().TrimStart();
        return (value.Length > 0 && value[0] is '\t' or '\r' or '\n') ||
            (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@') ? "'" + value : value;
    }

    private static string Escape(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}
