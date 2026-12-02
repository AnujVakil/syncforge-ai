using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Microsoft.VisualBasic.FileIO;

namespace SyncForge.Core;

public enum DocumentType { PurchaseOrder, Shipment, Invoice, Acknowledgment }
public enum Format { Json, Xml, Csv, X12 }
public enum TransactionStatus
{
    Received, Queued, Processing, AwaitingMappingApproval, ValidationFailed,
    Processed, DeliveryPending, Delivered, Failed, DeadLettered
}

public record Address(string? Street, string? City, string? Region, string? PostalCode, string? Country);
public record PurchaseOrderLine(string ProductId, decimal Quantity, decimal UnitPrice, decimal? Amount);
public record PurchaseOrder(string OrderId, string? BuyerId, string? SupplierId, DateOnly OrderDate,
    string? Currency, Address? DeliveryAddress, PurchaseOrderLine[] Lines, decimal? Total);
public record ShipmentItem(string ProductId, decimal Quantity, string? PackageId);
public record Shipment(string ShipmentId, string OrderId, string? Carrier, string? TrackingNumber,
    DateOnly ShipmentDate, Address? Origin, Address? Destination, ShipmentItem[] Items, string? Status);
public record InvoiceLine(string ProductId, decimal Quantity, decimal UnitPrice, decimal? Amount);
public record Invoice(string InvoiceId, string OrderId, DateOnly InvoiceDate, string? Currency,
    InvoiceLine[]? Lines, decimal? Tax, decimal Total);

public record FunctionalAcknowledgment(string GroupControl, string TransactionControl, bool Accepted);

public record ValidationIssue(string Code, string Field, string Message);
public sealed class DocumentException(params ValidationIssue[] issues) : Exception("Document validation failed.")
{
    public ValidationIssue[] Issues { get; } = issues;
    public DocumentException(string code, string field, string message) : this(new ValidationIssue(code, field, message)) { }
}

public static class Documents
{
    public const int MaxBytes = 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public static Format Detect(string content) => content.TrimStart() switch
    {
        var s when s.StartsWith("ISA", StringComparison.Ordinal) => Format.X12,
        var s when s.StartsWith('{') => Format.Json,
        var s when s.StartsWith('<') => Format.Xml,
        var s when s.Contains(',') => Format.Csv,
        _ => throw new DocumentException("format.unknown", "", "Use a JSON object, XML, CSV, or X12 interchange.")
    };

    public static JsonObject Parse(string content, Format format, DocumentType type)
    {
        try
        {
            return format switch
            {
                Format.Json => JsonNode.Parse(content)?.AsObject() ?? throw new JsonException(),
                Format.Xml => ReadXml(content),
                Format.Csv => ReadCsv(content),
                Format.X12 => X12.Parse(content, type).Canonical,
                _ => throw new ArgumentOutOfRangeException(nameof(format))
            };
        }
        catch (Exception ex) when (ex is JsonException or XmlException or MalformedLineException or InvalidOperationException)
        {
            throw new DocumentException("parse.invalid", "", $"Malformed {format} document.");
        }
    }

    private static JsonObject ReadXml(string content)
    {
        using var reader = XmlReader.Create(new StringReader(content), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxBytes
        });
        var root = XElement.Load(reader);
        return Node(root, 0) as JsonObject ?? throw new XmlException();

        static JsonNode? Node(XElement element, int depth)
        {
            if (depth >= 32) throw new XmlException();
            if (!element.HasElements) return JsonValue.Create(element.Value);
            var result = new JsonObject();
            foreach (var group in element.Elements().GroupBy(child => child.Name.LocalName))
            {
                var children = group.Select(child => Node(child, depth + 1)).ToArray();
                result[group.Key] = children.Length > 1 ? new JsonArray(children) : children[0];
            }
            return result;
        }
    }

    private static JsonObject ReadCsv(string content)
    {
        using var parser = new TextFieldParser(new StringReader(content));
        parser.SetDelimiters(",");
        var headers = parser.ReadFields() ?? [];
        if (headers.Length > 256)
            throw new DocumentException("csv.limit", "", "CSV supports up to 256 columns.");
        if (headers.Length < 2 || headers.Any(string.IsNullOrWhiteSpace) || headers.Distinct().Count() != headers.Length)
            throw new MalformedLineException();
        var rows = new JsonArray();
        while (!parser.EndOfData)
        {
            if (rows.Count >= 10_000 || (rows.Count + 1) * headers.Length > 100_000)
                throw new DocumentException("csv.limit", "", "CSV supports up to 10,000 rows and 100,000 data cells.");
            var values = parser.ReadFields() ?? [];
            if (values.Length != headers.Length) throw new MalformedLineException();
            var row = new JsonObject();
            for (var i = 0; i < headers.Length; i++) row[headers[i]] = values[i];
            rows.Add(row);
        }
        if (rows.Count == 0) throw new MalformedLineException();
        return new JsonObject { ["rows"] = rows };
    }

    public static JsonObject Validate(JsonObject document, DocumentType type)
    {
        var issues = new List<ValidationIssue>();
        foreach (var path in Mapping.Required[type])
        {
            var values = Mapping.Read(document, path).ToArray();
            if (values.Length == 0 || values.Any(v => v is null || string.IsNullOrWhiteSpace(v.ToString()) || v is JsonArray { Count: 0 }))
                issues.Add(new("field.required", path, "A value is required."));
        }
        if (issues.Count > 0) throw new DocumentException(issues.ToArray());
        try
        {
            switch (type)
            {
                case DocumentType.PurchaseOrder:
                    var order = document.Deserialize<PurchaseOrder>(Json)!;
                    if (order.Lines.Any(line => line.Quantity <= 0 || line.UnitPrice < 0))
                        throw new DocumentException("field.range", "lines", "Purchase order quantities must be positive and unit prices nonnegative.");
                    break;
                case DocumentType.Shipment:
                    var shipment = document.Deserialize<Shipment>(Json)!;
                    if (shipment.Items.Any(item => item.Quantity <= 0))
                        throw new DocumentException("field.range", "items", "Shipment quantities must be positive.");
                    break;
                case DocumentType.Invoice:
                    _ = document.Deserialize<Invoice>(Json);
                    break;
                case DocumentType.Acknowledgment:
                    _ = document.Deserialize<FunctionalAcknowledgment>(Json);
                    break;
            }
        }
        catch (JsonException ex)
        {
            throw new DocumentException("field.type", ex.Path ?? "", "A canonical field has an invalid type or name.");
        }
        return document;
    }

    public static string Text(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxBytes)
            throw new DocumentException("file.size", "", "Payload must contain between 1 byte and 1 MiB.");
        try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { throw new DocumentException("file.encoding", "", "Use UTF-8 encoding."); }
    }
}
