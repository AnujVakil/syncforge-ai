using System.Security.Claims;
using SyncForge.Infrastructure;

sealed class PartnerAccess(IHttpContextAccessor accessor, IConfiguration configuration)
{
    public IQueryable<TradingPartner> Partners(SyncDb db)
    {
        var user = accessor.HttpContext!.User;
        if (user.IsInRole("Administrator")) return db.Partners;
        var account = user.Identity?.Name ?? "";
        var entries = configuration[account == "operator" ? "Auth:OperatorPartners" : $"Auth:Operators:{account}:Partners"]?
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        var ids = entries.Select(entry => Guid.TryParse(entry, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToArray();
        var demoCodes = configuration.GetValue<bool>("Auth:AllowDemoPartnerCodes")
            ? entries.Where(entry => entry.StartsWith("DEMO-", StringComparison.Ordinal)).ToArray() : [];
        return db.Partners.Where(p => ids.Contains(p.Id) || demoCodes.Contains(p.Code));
    }

    public IQueryable<IntegrationTransaction> Transactions(SyncDb db)
    {
        var partners = Partners(db);
        return db.Transactions.Where(t => partners.Any(p => p.Id == t.PartnerId));
    }

    public IQueryable<MappingVersion> Mappings(SyncDb db)
    {
        var partners = Partners(db);
        return db.Mappings.Where(m => partners.Any(p => p.Id == m.PartnerId));
    }

    public IQueryable<AuditEvent> Audit(SyncDb db)
    {
        if (accessor.HttpContext!.User.IsInRole("Administrator")) return db.Audit;
        var partners = Partners(db);
        var transactions = Transactions(db);
        var mappings = Mappings(db);
        return db.Audit.Where(a => partners.Any(p => p.Id == a.SubjectId) ||
            transactions.Any(t => t.Id == a.SubjectId) || mappings.Any(m => m.Id == a.SubjectId));
    }
}
