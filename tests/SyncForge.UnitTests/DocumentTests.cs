using SyncForge.Core;
using Xunit;

namespace SyncForge.UnitTests;

public class DocumentTests
{
    private static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", name));

    [Fact]
    public void CsvNeutralizesSpreadsheetTextAndPreservesNumbers()
    {
        var document = new System.Text.Json.Nodes.JsonObject
        {
            ["reference"] = " =1+2",
            ["stringNumber"] = "-21",
            ["amount"] = -21,
            ["ordinary"] = "text"
        };
        Assert.EndsWith("\"' =1+2\",\"'-21\",\"-21\",\"text\"\r\n", DocumentOutput.Write(document, Format.Csv));
        var json = System.Text.Json.Nodes.JsonNode.Parse(DocumentOutput.Write(document, Format.Json));
        Assert.Equal(" =1+2", json?["reference"]?.GetValue<string>());
    }

    [Fact]
    public void CsvRejectsExcessiveColumnsBeforeBuildingRows()
    {
        var headers = string.Join(',', Enumerable.Range(0, 257).Select(i => $"column{i}"));
        var error = Assert.Throws<DocumentException>(() => Documents.Parse(headers, Format.Csv, DocumentType.PurchaseOrder));
        Assert.Contains(error.Issues, issue => issue.Code == "csv.limit");
    }

    [Theory]
    [InlineData("json/supplier-purchase-order.json", Format.Json, DocumentType.PurchaseOrder, "orderId", "PO-DEMO-100")]
    [InlineData("xml/carrier-shipment.xml", Format.Xml, DocumentType.Shipment, "shipmentId", "SHIP-CARRIER-100")]
    [InlineData("csv/warehouse-shipment.csv", Format.Csv, DocumentType.Shipment, "rows[].productId", "PAPER-A4")]
    public void DetectsAndParsesSample(string name, Format expected, DocumentType type, string field, string value)
    {
        var text = Sample(name);
        Assert.Equal(expected, Documents.Detect(text));
        Assert.Equal(value, Mapping.Read(Documents.Parse(text, expected, type), field).First()!.ToString());
    }

    [Theory]
    [InlineData("PurchaseOrder-retail", DocumentType.PurchaseOrder, "orderId", "PO-RETAIL-100")]
    [InlineData("Shipment-retail", DocumentType.Shipment, "shipmentId", "SHIP-RETAIL-100")]
    [InlineData("Invoice-retail", DocumentType.Invoice, "total", "51")]
    [InlineData("Acknowledgment-retail", DocumentType.Acknowledgment, "transactionControl", "0001")]
    public void ParsesEverySupportedTransaction(string fixture, DocumentType type, string key, string expected)
    {
        var parsed = X12.Parse(Sample($"edi/{fixture}.edi"), type);
        var valid = Documents.Validate(parsed.Canonical, type);
        Assert.Equal(expected, valid[key]!.ToString());
    }

    [Theory]
    [InlineData("SE*8*0001", "SE*7*0001", "SE01")]
    [InlineData("IEA*1*000000001", "IEA*1*000000002", "control")]
    [InlineData("GE*1*1", "GE*2*1", "envelope")]
    public void RejectsInvalidX12Envelope(string value, string invalid, string field)
    {
        var payload = Sample("edi/PurchaseOrder-retail.edi").Replace(value, invalid);
        var error = Assert.Throws<DocumentException>(() => X12.Parse(payload, DocumentType.PurchaseOrder));
        Assert.Equal(field, Assert.Single(error.Issues).Field);
    }

    [Theory]
    [InlineData("PurchaseOrder-retail", DocumentType.PurchaseOrder)]
    [InlineData("Shipment-retail", DocumentType.Shipment)]
    [InlineData("Invoice-retail", DocumentType.Invoice)]
    public void GeneratedX12ParsesBackToSupportedCanonicalFields(string fixture, DocumentType type)
    {
        var original = X12.Parse(Sample($"edi/{fixture}.edi"), type).Canonical;
        var generated = X12Outbound.Generate(original, type,
            new("SYNTHETIC", "RETAILER", 421, DateTimeOffset.UnixEpoch, "EA"));
        var parsed = X12.Parse(generated, type);
        Assert.Equal("000000421", parsed.GroupControl);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(original, parsed.Canonical));
    }

    [Fact]
    public void MappingDoesNotSilentlyInterpretAmbiguousMonetarySeparators()
    {
        var input = Documents.Parse("""{"total":"1,2"}""", Format.Json, DocumentType.Invoice);
        var error = Assert.Throws<DocumentException>(() => Mapping.Apply(input, DocumentType.Invoice,
            [new MappingRule("total", "total", "decimal")]));
        Assert.Equal("mapping.convert", Assert.Single(error.Issues).Code);
    }

    [Fact]
    public void X12UsesDeclaredDelimiters()
    {
        var sample = Sample("edi/PurchaseOrder-retail.edi").Replace('*', '|').Replace('~', '!').Replace(':', '>');
        Assert.Equal("PO-RETAIL-100", X12.Parse(sample, DocumentType.PurchaseOrder).Canonical["orderId"]!.GetValue<string>());
    }

    [Fact]
    public void X12ShipmentResolvesPackageAndAddressThroughTheHierarchy()
    {
        var sample = Sample("edi/Shipment-retail.edi")
            .Replace("REF*CN*TRACK-DEMO-100~", "REF*CN*TRACK-DEMO-100~N1*ST*Warehouse~N3*25 Market Street~N4*Oakland*CA*94607*US~")
            .Replace("HL*3*2*I~", "HL*3*2*P~MAN*GM*DEMO-PACKAGE~HL*4*3*I~")
            .Replace("CTT*3~", "CTT*4~").Replace("SE*12*", "SE*17*");
        var shipment = X12.Parse(sample, DocumentType.Shipment).Canonical;
        Assert.Equal("DEMO-PACKAGE", shipment["items"]![0]!["packageId"]!.GetValue<string>());
        Assert.Equal("Oakland", shipment["destination"]!["city"]!.GetValue<string>());
        var missingParent = sample.Replace("HL*4*3*I~", "HL*4*99*I~");
        Assert.Equal("HL02", Assert.Single(Assert.Throws<DocumentException>(() =>
            X12.Parse(missingParent, DocumentType.Shipment)).Issues).Field);
    }

    [Fact]
    public void X12RejectsContradictoryAcknowledgmentCounts()
    {
        var sample = Sample("edi/Acknowledgment-retail.edi").Replace("AK9*A*1*1*1", "AK9*A*1*1*0");
        Assert.Equal("AK9", Assert.Single(Assert.Throws<DocumentException>(() =>
            X12.Parse(sample, DocumentType.Acknowledgment)).Issues).Field);
    }

    [Fact]
    public void InvalidTransactionCanBeRejectedWhenEnvelopeIsIntact()
    {
        var payload = Sample("edi/PurchaseOrder-retail.edi").Replace("20261130~", "20261330~");
        X12Result? route = null;
        Assert.Throws<DocumentException>(() => X12.Parse(payload, DocumentType.PurchaseOrder, out route));
        Assert.NotNull(route);
        var rejection = X12.Acknowledge(route, false, DateTimeOffset.UnixEpoch, "000000032");
        Assert.False(X12.Parse(rejection, DocumentType.Acknowledgment).Canonical["accepted"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WritesValidAcknowledgment(bool accepted)
    {
        var source = X12.Parse(Sample("edi/PurchaseOrder-retail.edi"), DocumentType.PurchaseOrder);
        var output = X12.Acknowledge(source, accepted, DateTimeOffset.UnixEpoch, "000000031");
        var ack = X12.Parse(output, DocumentType.Acknowledgment);
        Assert.Equal(accepted, ack.Canonical["accepted"]!.GetValue<bool>());
        Assert.Equal(source.TransactionControl, ack.Canonical["transactionControl"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("<a><b></a>", Format.Xml)]
    [InlineData("<!DOCTYPE a [<!ENTITY entity SYSTEM 'file:///etc/passwd'>]><a><b>&entity;</b></a>", Format.Xml)]
    [InlineData("{bad}", Format.Json)]
    [InlineData("a,b\n1,2,3", Format.Csv)]
    public void RejectsMalformedAndUnsafeInputs(string text, Format format) =>
        Assert.Equal("parse.invalid", Assert.Single(Assert.Throws<DocumentException>(
            () => Documents.Parse(text, format, DocumentType.PurchaseOrder)).Issues).Code);

    [Fact]
    public void MappingConvertsDatesAndDecimalsAndPreservesLinePositions()
    {
        const DocumentType type = DocumentType.PurchaseOrder;
        var parsed = Documents.Parse(Sample("json/unfamiliar-purchase-order.json"), Format.Json, type);
        var result = Mapping.Apply(parsed, type,
        [
            new("purchaseReference", "orderId"), new("createdOn", "orderDate", "date", "yyyyMMdd"),
            new("currency", "currency", "upper"), new("products[].productId", "lines[].productId"),
            new("products[].unitCount", "lines[].quantity", "multiply", "2"),
            new("products[].priceEach", "lines[].unitPrice", "decimal")
        ]);
        Assert.Equal("2026-11-30", result["orderDate"]!.GetValue<string>());
        Assert.Equal("USD", result["currency"]!.GetValue<string>());
        Assert.Equal(14m, result["lines"]![0]!["quantity"]!.GetValue<decimal>());
        Assert.Equal(9.15m, result["lines"]![0]!["unitPrice"]!.GetValue<decimal>());
    }

    [Fact]
    public void MissingRequiredFieldsAreReported()
    {
        var source = Documents.Parse("""{"orderId":"x","orderDate":"2026-11-30","lines":[{"productId":"P","quantity":3}]}""",
            Format.Json, DocumentType.PurchaseOrder);
        Assert.Contains(Assert.Throws<DocumentException>(() => Documents.Validate(source, DocumentType.PurchaseOrder)).Issues,
            issue => issue.Field == "lines[].unitPrice");
    }

    [Fact]
    public void RequiredLineFieldsAreCheckedInEveryRow()
    {
        var source = Documents.Parse(
            """{"orderId":"x","orderDate":"2026-11-30","lines":[{"productId":"P","quantity":3,"unitPrice":4},{"productId":"Q","quantity":1}]}""",
            Format.Json, DocumentType.PurchaseOrder);
        Assert.Contains(Assert.Throws<DocumentException>(() => Documents.Validate(source, DocumentType.PurchaseOrder)).Issues,
            issue => issue.Field == "lines[].unitPrice");
    }

    [Fact]
    public void MappingRejectsConflictingRepeatedValuesForASingleTarget()
    {
        var source = Documents.Parse("id,product\nfirst,A\nsecond,B", Format.Csv, DocumentType.PurchaseOrder);
        var error = Assert.Throws<DocumentException>(() =>
            Mapping.Apply(source, DocumentType.PurchaseOrder, [new("rows[].id", "orderId")]));
        Assert.Equal("mapping.repeated_value", Assert.Single(error.Issues).Code);
    }

    [Fact]
    public void RuleBasedSuggestionsIdentifyAmbiguityAndHaveNoConfidence()
    {
        var suggestion = Mapping.Suggest(["primary.orderId", "alternate.orderId", "orderDate"], DocumentType.PurchaseOrder);
        Assert.Contains("orderId", suggestion.Ambiguous);
        Assert.Contains("lines[].unitPrice", suggestion.Missing);
        Assert.Null(Assert.Single(suggestion.Suggestions).Confidence);
        Assert.True(suggestion.ReviewRequired);
    }

    [Theory]
    [InlineData("missing", "orderId", "copy")]
    [InlineData("orderId", "unknown", "copy")]
    [InlineData("orderId", "orderId", "eval")]
    public void RejectsUnsupportedMappingRules(string source, string target, string operation) =>
        Assert.Throws<DocumentException>(() => Mapping.Check(DocumentType.PurchaseOrder, [new(source, target, operation)], ["orderId"]));
}
