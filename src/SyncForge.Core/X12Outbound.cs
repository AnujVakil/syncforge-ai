using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncForge.Core;

public record X12OutboundOptions(string Sender, string Recipient, int ControlNumber, DateTimeOffset Timestamp, string Unit);

public static class X12Outbound
{
    public static string Generate(JsonObject canonical, DocumentType type, X12OutboundOptions options)
    {
        var sender = Route(options.Sender, "sender");
        var recipient = Route(options.Recipient, "recipient");
        if (options.ControlNumber is < 1 or > 999999999 || options.Timestamp == default)
            throw new DocumentException("x12.outbound", "envelope", "Provide an explicit timestamp and a control number between 1 and 999999999.");
        if (options.Unit is not { Length: 2 } unit || !unit.All(char.IsAsciiLetterUpper))
            throw new DocumentException("x12.outbound", "unit", "Provide a two-letter X12 unit code for the line items.");

        Documents.Validate(canonical, type);
        var stamp = options.Timestamp.ToUniversalTime();
        var clock = stamp.ToString("HHmm", CultureInfo.InvariantCulture);
        var control = options.ControlNumber.ToString("D9", CultureInfo.InvariantCulture);
        var body = new List<string>();
        string code, group;
        switch (type)
        {
            case DocumentType.PurchaseOrder:
                (code, group) = ("850", "PO");
                var order = canonical.Deserialize<PurchaseOrder>(Documents.Json)!;
                Segment("BEG", "00", "SA", order.OrderId, "", Date(order.OrderDate));
                Currency(order.Currency);
                if (order.BuyerId is { } buyer) Segment("N1", "BY", "", "92", buyer);
                if (order.SupplierId is { } supplier) Segment("N1", "SU", "", "92", supplier);
                AddressOf("ST", order.DeliveryAddress);
                Lines("PO1", order.Lines.Select(line => (line.ProductId, line.Quantity, line.UnitPrice)));
                break;
            case DocumentType.Shipment:
                (code, group) = ("856", "SH");
                var shipment = canonical.Deserialize<Shipment>(Documents.Json)!;
                Segment("BSN", "00", shipment.ShipmentId, Date(shipment.ShipmentDate), clock);
                Segment("HL", "1", "", "S");
                if (shipment.Carrier is { } carrier) Segment("TD5", "", "2", carrier);
                if (shipment.TrackingNumber is { } tracking) Segment("REF", "CN", tracking);
                AddressOf("SF", shipment.Origin);
                AddressOf("ST", shipment.Destination);
                Segment("HL", "2", "1", "O");
                Segment("PRF", shipment.OrderId);
                var sequence = 2;
                foreach (var item in shipment.Items)
                {
                    var parent = "2";
                    if (item.PackageId is { } package)
                    {
                        parent = (++sequence).ToString(CultureInfo.InvariantCulture);
                        Segment("HL", parent, "2", "P");
                        Segment("MAN", "GM", package);
                    }
                    Segment("HL", (++sequence).ToString(CultureInfo.InvariantCulture), parent, "I");
                    Segment("LIN", "", "VP", item.ProductId);
                    Segment("SN1", "", Number(item.Quantity), unit);
                }
                break;
            case DocumentType.Invoice:
                (code, group) = ("810", "IN");
                var invoice = canonical.Deserialize<Invoice>(Documents.Json)!;
                Segment("BIG", Date(invoice.InvoiceDate), invoice.InvoiceId, "", invoice.OrderId);
                Currency(invoice.Currency);
                Lines("IT1", (invoice.Lines ?? []).Select(line => (line.ProductId, line.Quantity, line.UnitPrice)));
                if (invoice.Tax is { } tax) Segment("TXI", "ST", Number(tax));
                if (decimal.Round(invoice.Total, 2) != invoice.Total)
                    throw new DocumentException("x12.outbound", "total", "TDS01 requires an exact amount in cents.");
                Segment("TDS", invoice.Total.ToString("0.00", CultureInfo.InvariantCulture).Replace(".", "").TrimStart('0') is { Length: > 0 } cents ? cents : "0");
                break;
            default:
                throw new DocumentException("x12.outbound", "type", "Canonical X12 generation supports 850, 856, and 810.");
        }

        var date = stamp.ToString("yyMMdd", CultureInfo.InvariantCulture);
        var fullDate = stamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return $"ISA*00*          *00*          *ZZ*{sender.PadRight(15)}*ZZ*{recipient.PadRight(15)}*{date}*{clock}*U*00401*{control}*0*T*:~"
            + $"GS*{group}*{sender}*{recipient}*{fullDate}*{clock}*{control}*X*004010~ST*{code}*0001~"
            + string.Join("~", body) + $"~SE*{body.Count + 2}*0001~GE*1*{control}~IEA*1*{control}~";

        void Segment(params string[] fields)
        {
            if (fields.Any(field => field.Any(c => c < ' ' || c > '~' || c is '*' or '~' or ':')))
                throw new DocumentException("x12.outbound", fields[0], "A value contains a delimiter or a character outside the supported X12 set.");
            body.Add(string.Join('*', fields));
        }
        void Currency(string? currency)
        {
            if (currency is not null) Segment("CUR", "BY", currency);
        }
        void Lines(string segment, IEnumerable<(string Product, decimal Quantity, decimal Price)> items)
        {
            var count = 0;
            foreach (var item in items)
                Segment(segment, (++count).ToString(CultureInfo.InvariantCulture), Number(item.Quantity), unit,
                    Number(item.Price), "", "VP", item.Product);
        }
        void AddressOf(string qualifier, Address? address)
        {
            if (address is null) return;
            Segment("N1", qualifier);
            if (address.Street is { } street) Segment("N3", street);
            Segment("N4", address.City ?? "", address.Region ?? "", address.PostalCode ?? "", address.Country ?? "");
        }
    }

    private static string Route(string? input, string field) => input is { Length: > 0 and <= 15 } &&
        input.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? input :
        throw new DocumentException("x12.outbound", field, "Supply an X12 identifier of 1 to 15 letters, digits, dots, hyphens, or underscores.");

    private static string Date(DateOnly value) => value.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    private static string Number(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}
