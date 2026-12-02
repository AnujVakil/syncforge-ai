using Microsoft.EntityFrameworkCore;
using SyncForge.Core;

namespace SyncForge.Infrastructure;

public enum PartnerType { Retailer, Supplier, Carrier, Warehouse }
public enum Protocol { Rest, Sftp, Blob }

public class TradingPartner
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public PartnerType Type { get; set; }
    public string Contact { get; set; } = "";
    public bool Active { get; set; }
    public DocumentType[] DocumentTypes { get; set; } = [];
    public Format? InputFormat { get; set; }
    public Format OutputFormat { get; set; }
    public Protocol Protocol { get; set; }
    public string? EndpointKey { get; set; }
    public string[] RequiredFields { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public byte[] Version { get; set; } = [];
}

public class IntegrationTransaction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PartnerId { get; set; }
    public DocumentType Type { get; set; }
    public Format Format { get; set; }
    public bool IsTest { get; set; }
    public string Hash { get; set; } = "";
    public string Original { get; set; } = "";
    public string? Canonical { get; set; }
    public string? Outbound { get; set; }
    public Format? OutboundFormat { get; set; }
    public bool OutboundDelivered { get; set; }
    public int DeliveryAttempts { get; set; }
    public DateTimeOffset? NextDeliveryAt { get; set; }
    public TransactionStatus? DeliveryDeadLetterFrom { get; set; }
    public string? DeliveryErrorCode { get; set; }
    public TransactionStatus Status { get; set; }
    public string? BusinessId { get; set; }
    public string? RelatedOrderId { get; set; }
    public string? Errors { get; set; }
    public Guid? MappingId { get; set; }
    public int Generation { get; set; }
    public int Attempts { get; set; }
    public Guid? Lease { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public long? ProcessingMs { get; set; }
    public byte[] Version { get; set; } = [];
}

public class MappingVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PartnerId { get; set; }
    public DocumentType Type { get; set; }
    public Format Format { get; set; }
    public string Rules { get; set; } = "";
    public string State { get; set; } = "Draft";
    public bool Active { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public byte[] Version { get; set; } = [];
}

public class ProcessingAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TransactionId { get; set; }
    public int Generation { get; set; }
    public int Number { get; set; }
    public string Outcome { get; set; } = "Processing";
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
}

public class OutboxMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TransactionId { get; set; }
    public int Generation { get; set; }
    public DateTimeOffset DueAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SentAt { get; set; }
}

public class AuditEvent
{
    public long Id { get; set; }
    public Guid SubjectId { get; set; }
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class AiDiagnosis
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TransactionId { get; set; }
    public string Provider { get; set; } = "";
    public string Result { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class SyncDb(DbContextOptions<SyncDb> options) : DbContext(options)
{
    public DbSet<TradingPartner> Partners => Set<TradingPartner>();
    public DbSet<IntegrationTransaction> Transactions => Set<IntegrationTransaction>();
    public DbSet<MappingVersion> Mappings => Set<MappingVersion>();
    public DbSet<ProcessingAttempt> Attempts => Set<ProcessingAttempt>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<AuditEvent> Audit => Set<AuditEvent>();
    public DbSet<AiDiagnosis> Diagnoses => Set<AiDiagnosis>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<TradingPartner>().ToTable("TradingPartners").HasIndex(p => p.Code).IsUnique();
        model.Entity<TradingPartner>().Property(p => p.Code).HasMaxLength(40);
        model.Entity<TradingPartner>().Property(p => p.EndpointKey).HasMaxLength(40);
        model.Entity<TradingPartner>().HasIndex(p => p.EndpointKey).HasFilter("[EndpointKey] IS NOT NULL").IsUnique();
        model.Entity<TradingPartner>().Property(p => p.Version).IsRowVersion();
        model.Entity<IntegrationTransaction>().ToTable("IntegrationTransactions")
            .HasIndex(t => new { t.PartnerId, t.Type, t.Hash }).HasFilter("[IsTest] = 0").IsUnique();
        model.Entity<IntegrationTransaction>().HasIndex(t => new { t.Status, t.CreatedAt });
        model.Entity<IntegrationTransaction>().HasIndex(t => t.CreatedAt);
        model.Entity<IntegrationTransaction>().HasIndex(t => new { t.PartnerId, t.Status, t.NextDeliveryAt });
        model.Entity<IntegrationTransaction>().Property(t => t.Hash).HasMaxLength(64);
        model.Entity<IntegrationTransaction>().Property(t => t.Version).IsRowVersion();
        model.Entity<IntegrationTransaction>().HasOne<TradingPartner>().WithMany().HasForeignKey(t => t.PartnerId);
        model.Entity<MappingVersion>().ToTable("MappingVersions").HasIndex(m => new { m.PartnerId, m.Type, m.Format })
            .HasFilter("[Active] = 1").IsUnique();
        model.Entity<MappingVersion>().Property(m => m.Version).IsRowVersion();
        model.Entity<MappingVersion>().HasOne<TradingPartner>().WithMany().HasForeignKey(m => m.PartnerId);
        model.Entity<ProcessingAttempt>().ToTable("ProcessingAttempts")
            .HasIndex(a => new { a.TransactionId, a.Generation, a.Number }).IsUnique();
        model.Entity<ProcessingAttempt>().HasOne<IntegrationTransaction>().WithMany().HasForeignKey(a => a.TransactionId);
        model.Entity<OutboxMessage>().ToTable("OutboxMessages").HasIndex(m => new { m.SentAt, m.DueAt });
        model.Entity<OutboxMessage>().HasOne<IntegrationTransaction>().WithMany().HasForeignKey(m => m.TransactionId);
        model.Entity<AuditEvent>().ToTable("AuditEvents").HasIndex(a => new { a.SubjectId, a.CreatedAt });
        model.Entity<AiDiagnosis>().ToTable("AiDiagnoses");
        model.Entity<AiDiagnosis>().HasOne<IntegrationTransaction>().WithMany().HasForeignKey(a => a.TransactionId);
    }
}
