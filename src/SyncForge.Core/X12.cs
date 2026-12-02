using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncForge.Core;

public record X12Result(JsonObject Canonical, string GroupCode, string GroupControl, string TransactionCode,
    string TransactionControl, string Sender, string Recipient);

public static class X12
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static X12Result Parse(string text, DocumentType type) => Parse(text, type, out _);

    public static X12Result Parse(string text, DocumentType type, out X12Result? acknowledgmentRoute)
    {
        acknowledgmentRoute = null;
        text = text.Trim();
        if (text.Length < 106 || !text.StartsWith("ISA", StringComparison.Ordinal))
            throw Error("ISA", "A fixed-width ISA segment is required.");
        var delimiter = text[3];
        var component = text[104];
        var terminator = text[105];
        if (new[] { delimiter, component, terminator }.Distinct().Count() != 3 ||
            new[] { delimiter, component, terminator }.Any(c => !char.IsPunctuation(c) && !char.IsSymbol(c)))
            throw Error("ISA", "ISA delimiters must be distinct punctuation characters.");
        var segments = text.Split(terminator, StringSplitOptions.TrimEntries);
        if (segments[^1] != "" || segments.Length < 7) throw Error("IEA", "Every segment requires a terminator.");
        var rows = segments[..^1].Select(segment => segment.Split(delimiter)).ToArray();
        var isa = rows[0];
        var gs = rows[1];
        var st = rows[2];
        var se = rows[^3];
        var ge = rows[^2];
        var iea = rows[^1];
        if (isa.Length != 17 || isa[12] != "00401" ||
            !WidthsMatch(isa) || gs.Length != 9 || gs[0] != "GS" || gs[8] != "004010" ||
            st.Length != 3 || st[0] != "ST" || se.Length != 3 || se[0] != "SE" ||
            ge.Length != 3 || ge[0] != "GE" || ge[1] != "1" ||
            iea.Length != 3 || iea[0] != "IEA" || iea[1] != "1")
            throw Error("envelope", "Expected a 004010 interchange with one group and one transaction.");
        if (isa[13] != iea[2] || gs[6] != ge[2] || st[2] != se[2] ||
            new[] { isa[13], gs[6], st[2] }.Any(value => value.Length == 0 || value.Any(c => !char.IsAsciiDigit(c))))
            throw Error("control", "Envelope control numbers must be numeric and match.");
        var body = rows[3..^3];
        if (body.Any(row => row[0] is "ISA" or "GS" or "ST" or "SE" or "GE" or "IEA" or ""))
            throw Error("structure", "Unexpected envelope segment inside the transaction.");
        var expected = type switch
        {
            DocumentType.PurchaseOrder => ("850", "PO"),
            DocumentType.Shipment => ("856", "SH"),
            DocumentType.Invoice => ("810", "IN"),
            _ => ("997", "FA")
        };
        if ((st[1], gs[1]) != expected) throw Error("ST01", "Transaction type and group must match the requested document.");
        var sender = isa[6].Trim();
        var recipient = isa[8].Trim();
        if (!SafeIdentifier(sender) || !SafeIdentifier(recipient))
            throw Error("ISA", "Sender and recipient must use letters, digits, spaces, dots, hyphens, or underscores.");
        acknowledgmentRoute = new(new JsonObject(), gs[1], gs[6], st[1], st[2], sender, recipient);
        if (!int.TryParse(se[1], NumberStyles.None, Culture, out var count) || count != rows.Length - 4)
            throw Error("SE01", "Transaction segment count is incorrect.");

        var header = type switch
        {
            DocumentType.PurchaseOrder => "BEG", DocumentType.Shipment => "BSN",
            DocumentType.Invoice => "BIG", _ => "AK1"
        };
        if (body.Length == 0 || body[0][0] != header || body.Count(row => row[0] == header) != 1)
            throw Error(header, "Expected exactly one leading transaction header.");

        object model = type switch
        {
            DocumentType.PurchaseOrder => new PurchaseOrder(Field("BEG", 3), Partner("BY"), Partner("SU"),
                Date("BEG", 5), Optional("CUR", 2), PartyAddress(body, "ST"),
                body.Where(row => row[0] == "PO1").Select(row => new PurchaseOrderLine(
                    At(row, 7), Number(At(row, 2), "PO102"), Number(At(row, 4), "PO104"), null)).ToArray(), null),
            DocumentType.Shipment => ReadShipment(),
            DocumentType.Invoice => new Invoice(Field("BIG", 2), Field("BIG", 4), Date("BIG", 1), Optional("CUR", 2),
                body.Any(row => row[0] == "IT1") ? body.Where(row => row[0] == "IT1").Select(row =>
                    new InvoiceLine(At(row, 7), Number(At(row, 2), "IT102"), Number(At(row, 4), "IT104"), null)).ToArray() : null,
                Optional("TXI", 2) is { } tax ? Number(tax, "TXI02") : null, Cents(Field("TDS", 1))),
            _ => new { groupControl = Field("AK1", 2), transactionControl = Field("AK2", 2), accepted = ReadAck() }
        };
        var document = JsonSerializer.SerializeToNode(model, Documents.Json)!.AsObject();
        return acknowledgmentRoute with { Canonical = document };

        string Field(string name, int index) => Optional(name, index) ?? throw Error(name, "Required segment element is missing.");
        string? Optional(string name, int index) => body.FirstOrDefault(row => row[0] == name) is { } row &&
            index < row.Length && !string.IsNullOrWhiteSpace(row[index]) ? row[index] : null;
        string? Partner(string qualifier) => body.FirstOrDefault(row => row[0] == "N1" && row.Length > 4 && row[1] == qualifier)?[4];
        DateOnly Date(string name, int index) => DateOnly.TryParseExact(Field(name, index), "yyyyMMdd", Culture,
            DateTimeStyles.None, out var date) ? date : throw Error(name, "Expected a valid CCYYMMDD date.");
        Shipment ReadShipment()
        {
            var loops = new Dictionary<string, (string Level, string? Package)>();
            var items = new List<ShipmentItem>();
            string? order = null;
            string? carrier = null;
            string? tracking = null;
            Address? origin = null;
            Address? destination = null;
            var shipmentSeen = false;
            var orderSeen = false;
            for (var index = 1; index < body.Length;)
            {
                if (body[index][0] == "CTT" && index == body.Length - 1) break;
                var hl = body[index++];
                if (hl[0] != "HL" || hl.Length < 4 || !Digits(hl[1]) || loops.ContainsKey(hl[1]))
                    throw Error("HL", "Expected a unique numeric hierarchical loop identifier.");
                var end = index;
                while (end < body.Length && body[end][0] is not ("HL" or "CTT")) end++;
                var contents = body[index..end];
                index = end;
                var parent = default((string Level, string? Package));
                if (hl[2].Length > 0 && !loops.TryGetValue(hl[2], out parent))
                    throw Error("HL02", "A hierarchical loop must reference an earlier parent.");
                var level = hl[3];
                var package = parent.Package;
                switch (level)
                {
                    case "S" when !shipmentSeen && hl[2].Length == 0:
                        shipmentSeen = true;
                        origin = PartyAddress(contents, "SF");
                        destination = PartyAddress(contents, "ST");
                        carrier = contents.FirstOrDefault(r => r[0] == "TD5" && r.Length > 3)?[3];
                        tracking = contents.FirstOrDefault(r => r[0] == "REF" && r.Length > 2 && r[1] == "CN")?[2];
                        break;
                    case "O" when !orderSeen && parent.Level == "S":
                        orderSeen = true;
                        order = At(One("PRF"), 1);
                        break;
                    case "P" when parent.Level is "O" or "P":
                        var marking = contents.FirstOrDefault(r => r[0] == "MAN" && r.Length > 2);
                        package = marking is null ? null : At(marking, 2);
                        break;
                    case "I" when parent.Level is "O" or "P":
                        var product = One("LIN");
                        var quantity = One("SN1");
                        if (Array.IndexOf(contents, product) > Array.IndexOf(contents, quantity))
                            throw Error("LIN", "LIN must precede SN1 within an item loop.");
                        items.Add(new(At(product, 3), Number(At(quantity, 2), "SN102"), package));
                        break;
                    default:
                        throw Error("HL03", "Expected one shipment, one order, and optional package and item descendants.");
                }
                loops.Add(hl[1], (level, package));

                string[] One(string name)
                {
                    var matches = contents.Where(row => row[0] == name).ToArray();
                    return matches.Length == 1 ? matches[0] : throw Error(name, "Expected one required segment in this loop.");
                }
            }
            if (order is null || items.Count == 0) throw Error("HL", "Shipment requires an order and at least one item loop.");
            return new Shipment(Field("BSN", 2), order, carrier, tracking, Date("BSN", 3), origin, destination, items.ToArray(), null);
        }

        bool ReadAck()
        {
            var expected = new[] { "AK1", "AK2", "AK5", "AK9" };
            if (!body.Select(row => row[0]).SequenceEqual(expected) ||
                !Digits(Field("AK1", 2)) || !Digits(Field("AK2", 2)) ||
                (Field("AK1", 1), Field("AK2", 1)) is not (("PO", "850") or ("SH", "856") or ("IN", "810")))
                throw Error("AK1", "Expected a single acknowledgment of a supported business transaction.");
            var status = Field("AK5", 1);
            if (status is not ("A" or "R") || Field("AK9", 1) != status ||
                Field("AK9", 2) != "1" || Field("AK9", 3) != "1" || Field("AK9", 4) != (status == "A" ? "1" : "0"))
                throw Error("AK9", "Acknowledgment counts and acceptance codes must agree.");
            return status == "A";
        }
    }

    public static string Acknowledge(X12Result source, bool accepted, DateTimeOffset time, string control)
    {
        var status = accepted ? "A" : "R";
        var date = time.ToString("yyMMdd", Culture);
        var clock = time.ToString("HHmm", Culture);
        var fullDate = time.ToString("yyyyMMdd", Culture);
        var sender = source.Recipient.PadRight(15);
        var recipient = source.Sender.PadRight(15);
        var isa = $"ISA*00*          *00*          *ZZ*{sender}*ZZ*{recipient}*{date}*{clock}*U*00401*{control}*0*T*:~";
        return isa + $"GS*FA*{source.Recipient}*{source.Sender}*{fullDate}*{clock}*{control}*X*004010~" +
            $"ST*997*0001~AK1*{source.GroupCode}*{source.GroupControl}~AK2*{source.TransactionCode}*{source.TransactionControl}~" +
            $"AK5*{status}~AK9*{status}*1*1*{(accepted ? 1 : 0)}~SE*6*0001~GE*1*{control}~IEA*1*{control}~";
    }

    private static Address? PartyAddress(string[][] rows, string qualifier)
    {
        var index = Array.FindIndex(rows, row => row.Length > 1 && row[0] == "N1" && row[1] == qualifier);
        if (index < 0) return null;
        var location = rows.Skip(index + 1).TakeWhile(row => row[0] is not ("N1" or "PO1" or "HL")).ToArray();
        var street = Element("N3", 1);
        var city = Element("N4", 1);
        var state = Element("N4", 2);
        var zip = Element("N4", 3);
        var country = Element("N4", 4);
        return street is null && city is null && state is null && zip is null && country is null
            ? null : new Address(street, city, state, zip, country);

        string? Element(string name, int element)
        {
            var value = location.FirstOrDefault(row => row[0] == name)?.ElementAtOrDefault(element);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    private static decimal Cents(string value) =>
        decimal.TryParse(value, NumberStyles.AllowLeadingSign, Culture, out var number)
            ? number / 100m : throw Error("TDS01", "Expected an integer amount in cents.");

    private static bool SafeIdentifier(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '-' or '_');

    private static bool WidthsMatch(string[] isa) =>
        isa.Skip(1).Select(part => part.Length).SequenceEqual(new[] { 2, 10, 2, 10, 2, 15, 2, 15, 6, 4, 1, 5, 9, 1, 1, 1 });
    private static bool Digits(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);

    private static string At(string[] row, int index) => index < row.Length && row[index].Length > 0 ? row[index]
        : throw Error(row[0], "Required element is missing.");
    private static decimal Number(string value, string field) =>
        decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, Culture, out var parsed)
            ? parsed : throw Error(field, "Expected a decimal value.");
    private static DocumentException Error(string field, string message) => new("x12.invalid", field, message);
}
