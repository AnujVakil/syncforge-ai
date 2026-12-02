using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SyncForge.Core;
using SyncForge.Infrastructure;

static class Demo
{
    public static async Task Seed(SyncDb db)
    {
        var examples = new[]
        {
            new TradingPartner { Name = "Harbor & Pine Retail", Code = "DEMO-RETAIL", Type = PartnerType.Retailer,
                DocumentTypes = [DocumentType.PurchaseOrder, DocumentType.Invoice], InputFormat = Format.X12, Protocol = Protocol.Sftp,
                EndpointKey = "Retail", Active = true },
            new TradingPartner { Name = "Cobalt Office Supply", Code = "DEMO-SUPPLY", Type = PartnerType.Supplier,
                DocumentTypes = [DocumentType.PurchaseOrder], InputFormat = Format.Json, Active = true },
            new TradingPartner { Name = "Juniper Freight", Code = "DEMO-CARRIER", Type = PartnerType.Carrier,
                DocumentTypes = [DocumentType.Shipment], InputFormat = Format.Xml, Active = true },
            new TradingPartner { Name = "Orchard Fulfillment", Code = "DEMO-WAREHOUSE", Type = PartnerType.Warehouse,
                DocumentTypes = [DocumentType.Shipment], InputFormat = Format.Csv, Active = true }
        };
        foreach (var example in examples)
        {
            var partner = await db.Partners.SingleOrDefaultAsync(p => p.Code == example.Code);
            if (partner is null)
            {
                partner = example;
                partner.Contact = "integration@example.invalid";
                db.Partners.Add(partner);
                db.Audit.Add(new AuditEvent { SubjectId = partner.Id, Actor = "demo-seed", Action = "Synthetic partner created" });
            }
            MappingRule[] rules = example.Type switch
            {
                PartnerType.Supplier =>
                [
                    new("orderId", "orderId"), new("orderDate", "orderDate"), new("buyerId", "buyerId"),
                    new("supplierId", "supplierId"), new("currency", "currency"), new("lines[].productId", "lines[].productId"),
                    new("lines[].quantity", "lines[].quantity", "decimal"), new("lines[].unitPrice", "lines[].unitPrice", "decimal")
                ],
                PartnerType.Carrier =>
                [
                    new("shipmentId", "shipmentId"), new("orderId", "orderId"), new("shipmentDate", "shipmentDate", "date"),
                    new("carrier", "carrier"), new("items[].productId", "items[].productId"),
                    new("items[].quantity", "items[].quantity", "decimal")
                ],
                PartnerType.Warehouse =>
                [
                    new("rows[].shipmentId", "shipmentId"), new("rows[].orderId", "orderId"),
                    new("rows[].shipmentDate", "shipmentDate", "date"), new("rows[].carrier", "carrier"),
                    new("rows[].productId", "items[].productId"), new("rows[].quantity", "items[].quantity", "decimal")
                ],
                _ => []
            };
            if (rules.Length == 0) continue;
            var type = example.DocumentTypes[0];
            var format = example.InputFormat!.Value;
            if (!partner.DocumentTypes.Contains(type) || (partner.InputFormat is not null && partner.InputFormat != format) ||
                await db.Mappings.AnyAsync(m => m.PartnerId == partner.Id && m.Type == type && m.Format == format)) continue;
            db.Mappings.Add(new MappingVersion
            {
                PartnerId = partner.Id, Type = type, Format = format,
                State = "Approved", Active = true, Rules = JsonSerializer.Serialize(rules, Documents.Json)
            });
        }
        await db.SaveChangesAsync();
    }
}
