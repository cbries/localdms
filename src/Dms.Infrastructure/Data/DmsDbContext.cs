using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Dms.Infrastructure.Data;

public sealed class DmsDbContext(DbContextOptions<DmsDbContext> options)
    : IdentityDbContext<AppUser, AppRole, Guid>(options), IDataProtectionKeyContext
{
    /// <summary>Name der PostgreSQL-Textsuchkonfiguration (deutsch, akzentunabhängig).</summary>
    public const string TextSearchConfig = "dms_german";

    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentSource> Sources => Set<DocumentSource>();
    public DbSet<DocumentLocation> Locations => Set<DocumentLocation>();
    public DbSet<DocumentVersion> Versions => Set<DocumentVersion>();
    public DbSet<DocumentPage> Pages => Set<DocumentPage>();
    public DbSet<DocumentChunk> Chunks => Set<DocumentChunk>();
    public DbSet<EmbeddingModel> EmbeddingModels => Set<EmbeddingModel>();
    public DbSet<DocumentField> Fields => Set<DocumentField>();
    public DbSet<AiAnalysis> AiAnalyses => Set<AiAnalysis>();
    public DbSet<DocumentType> DocumentTypes => Set<DocumentType>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Correspondent> Correspondents => Set<Correspondent>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<DocumentTag> DocumentTags => Set<DocumentTag>();
    public DbSet<ProcessingJob> Jobs => Set<ProcessingJob>();
    public DbSet<ProcessingEvent> Events => Set<ProcessingEvent>();
    public DbSet<DocumentStep> Steps => Set<DocumentStep>();
    public DbSet<SavedSearch> SavedSearches => Set<SavedSearch>();
    public DbSet<ApplicationSetting> Settings => Set<ApplicationSetting>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<RecentView> RecentViews => Set<RecentView>();
    public DbSet<CorrectionRule> CorrectionRules => Set<CorrectionRule>();
    public DbSet<SearchTerm> SearchTerms => Set<SearchTerm>();
    public DbSet<DocumentIdentifier> Identifiers => Set<DocumentIdentifier>();
    public DbSet<WorkerStatus> WorkerStatuses => Set<WorkerStatus>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.HasPostgresExtension("pg_trgm");
        builder.HasPostgresExtension("vector");
        builder.HasPostgresExtension("unaccent");

        // Identity-Tabellen mit sprechenden Namen
        builder.Entity<AppUser>().ToTable("users");
        builder.Entity<AppRole>().ToTable("roles");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserRole<Guid>>().ToTable("user_roles");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserClaim<Guid>>().ToTable("user_claims");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserToken<Guid>>().ToTable("user_tokens");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityRoleClaim<Guid>>().ToTable("role_claims");
        builder.Entity<DataProtectionKey>().ToTable("data_protection_keys");

        builder.Entity<Document>(e =>
        {
            e.ToTable("documents");
            e.HasIndex(d => d.Sha256).IsUnique();
            e.Property(d => d.Sha256).HasMaxLength(64);
            e.Property(d => d.Title).HasMaxLength(500);
            e.Property(d => d.OriginalFileName).HasMaxLength(1000);
            e.Property(d => d.Extension).HasMaxLength(20);
            e.Property(d => d.MimeType).HasMaxLength(200);
            e.Property(d => d.Currency).HasMaxLength(3);
            e.Property(d => d.Language).HasMaxLength(8);
            e.Property(d => d.TaxCategoryKey).HasMaxLength(80);
            e.Property(d => d.AmountGross).HasPrecision(14, 2);
            e.Property(d => d.Metadata).HasColumnType("jsonb");
            e.Property(d => d.Version).IsRowVersion();
            e.HasIndex(d => d.SearchVector).HasMethod("gin");
            e.HasIndex(d => d.Title).HasMethod("gin").HasOperators("gin_trgm_ops").HasDatabaseName("ix_documents_title_trgm");
            e.HasIndex(d => d.OriginalFileName).HasMethod("gin").HasOperators("gin_trgm_ops").HasDatabaseName("ix_documents_original_file_name_trgm");
            e.HasIndex(d => d.DocumentDate);
            e.HasIndex(d => d.ImportedAt);
            e.HasIndex(d => d.Status);
            e.HasIndex(d => d.ReviewStatus);
            e.HasIndex(d => new { d.TaxYear, d.TaxRelevance });
            e.HasIndex(d => d.DeletedAt);
            e.HasOne(d => d.Correspondent).WithMany().HasForeignKey(d => d.CorrespondentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(d => d.DocumentType).WithMany().HasForeignKey(d => d.DocumentTypeId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(d => d.Category).WithMany().HasForeignKey(d => d.CategoryId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<DocumentSource>(e =>
        {
            e.ToTable("document_sources");
            e.HasIndex(s => s.Name).IsUnique();
            e.Property(s => s.Name).HasMaxLength(200);
            e.Property(s => s.RootPath).HasMaxLength(1000);
            e.Property(s => s.LastScanReport).HasColumnType("jsonb");
        });

        builder.Entity<DocumentLocation>(e =>
        {
            e.ToTable("document_locations");
            e.HasIndex(l => new { l.SourceId, l.RelativePath }).IsUnique();
            e.HasIndex(l => l.DocumentId);
            e.HasIndex(l => new { l.SourceId, l.Status });
            e.Property(l => l.RelativePath).HasMaxLength(2000);
            e.HasOne(l => l.Document).WithMany(d => d.Locations).HasForeignKey(l => l.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(l => l.Source).WithMany().HasForeignKey(l => l.SourceId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DocumentVersion>(e =>
        {
            e.ToTable("document_versions");
            e.HasIndex(v => v.DocumentId);
            e.Property(v => v.Kind).HasMaxLength(40);
            e.HasOne(v => v.Document).WithMany(d => d.Versions).HasForeignKey(v => v.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DocumentPage>(e =>
        {
            e.ToTable("document_pages");
            e.HasIndex(p => new { p.DocumentId, p.PageNumber }).IsUnique();
            e.Property(p => p.IsIndexed).HasDefaultValue(true);
            e.Property(p => p.SearchVector)
                .HasComputedColumnSql($"to_tsvector('{TextSearchConfig}'::regconfig, CASE WHEN \"is_indexed\" THEN coalesce(\"text\", '') ELSE '' END)", stored: true);
            e.HasIndex(p => p.SearchVector).HasMethod("gin");
            e.HasOne(p => p.Document).WithMany(d => d.Pages).HasForeignKey(p => p.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DocumentChunk>(e =>
        {
            e.ToTable("document_chunks");
            e.HasIndex(c => new { c.DocumentId, c.ChunkIndex }).IsUnique();
            e.Property(c => c.ChunkingKey).HasMaxLength(60);
            e.HasOne(c => c.Document).WithMany().HasForeignKey(c => c.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<EmbeddingModel>(e =>
        {
            e.ToTable("embedding_models");
            e.HasIndex(m => m.Name).IsUnique();
            e.Property(m => m.Name).HasMaxLength(200);
        });

        builder.Entity<DocumentField>(e =>
        {
            e.ToTable("document_metadata");
            e.HasIndex(f => new { f.DocumentId, f.Key }).IsUnique();
            e.HasIndex(f => new { f.Key, f.Value });
            e.Property(f => f.Key).HasMaxLength(80);
            e.HasOne(f => f.Document).WithMany(d => d.Fields).HasForeignKey(f => f.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<AiAnalysis>(e =>
        {
            e.ToTable("ai_analyses");
            e.HasIndex(a => new { a.DocumentId, a.CreatedAt });
            e.Property(a => a.RawResponse).HasColumnType("jsonb");
            e.Property(a => a.ValidatedResult).HasColumnType("jsonb");
            e.Property(a => a.Warnings).HasColumnType("jsonb");
            e.HasOne<Document>().WithMany().HasForeignKey(a => a.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<DocumentType>(e =>
        {
            e.ToTable("document_types");
            e.HasIndex(t => t.Key).IsUnique();
            e.Property(t => t.Key).HasMaxLength(80);
            e.Property(t => t.Name).HasMaxLength(120);
        });

        builder.Entity<Category>(e =>
        {
            e.ToTable("categories");
            e.HasIndex(c => c.Key).IsUnique();
            e.Property(c => c.Key).HasMaxLength(80);
            e.Property(c => c.Name).HasMaxLength(120);
        });

        builder.Entity<Correspondent>(e =>
        {
            e.ToTable("correspondents");
            e.HasIndex(c => c.NameKey).IsUnique();
            e.HasIndex(c => c.Name).HasMethod("gin").HasOperators("gin_trgm_ops").HasDatabaseName("ix_correspondents_name_trgm");
            e.Property(c => c.Name).HasMaxLength(200);
            e.Property(c => c.NameKey).HasMaxLength(200);
        });

        builder.Entity<Tag>(e =>
        {
            e.ToTable("tags");
            e.HasIndex(t => t.NameKey).IsUnique();
            e.Property(t => t.Name).HasMaxLength(60);
            e.Property(t => t.NameKey).HasMaxLength(60);
        });

        builder.Entity<DocumentTag>(e =>
        {
            e.ToTable("document_tags");
            e.HasKey(t => new { t.DocumentId, t.TagId });
            e.HasIndex(t => t.TagId);
            e.HasOne(t => t.Document).WithMany(d => d.Tags).HasForeignKey(t => t.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(t => t.Tag).WithMany().HasForeignKey(t => t.TagId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ProcessingJob>(e =>
        {
            e.ToTable("processing_jobs");
            e.Property(j => j.Payload).HasColumnType("jsonb");
            e.Property(j => j.DedupKey).HasMaxLength(300);
            e.HasIndex(j => new { j.Status, j.Lane, j.Priority, j.AvailableAt }).HasDatabaseName("ix_processing_jobs_claim");
            e.HasIndex(j => j.DedupKey).IsUnique().HasFilter("status IN (0, 1)").HasDatabaseName("ux_processing_jobs_active_dedup");
            e.HasIndex(j => j.DocumentId);
            e.HasIndex(j => j.FinishedAt);
        });

        builder.Entity<ProcessingEvent>(e =>
        {
            e.ToTable("processing_events");
            e.HasIndex(p => p.Timestamp);
            e.HasIndex(p => p.DocumentId);
            e.HasIndex(p => p.JobId);
            e.Property(p => p.Level).HasMaxLength(20);
            e.Property(p => p.Category).HasMaxLength(200);
            e.Property(p => p.Source).HasMaxLength(60);
        });

        builder.Entity<DocumentStep>(e =>
        {
            e.ToTable("document_steps");
            e.HasIndex(s => new { s.DocumentId, s.Step }).IsUnique();
            e.Property(s => s.Details).HasColumnType("jsonb");
            e.HasOne(s => s.Document).WithMany(d => d.Steps).HasForeignKey(s => s.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SavedSearch>(e =>
        {
            e.ToTable("saved_searches");
            e.HasIndex(s => s.UserId);
            e.Property(s => s.Name).HasMaxLength(120);
        });

        builder.Entity<ApplicationSetting>(e =>
        {
            e.ToTable("application_settings");
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(100);
            e.Property(s => s.Value).HasColumnType("jsonb");
        });

        builder.Entity<AuditEvent>(e =>
        {
            e.ToTable("audit_events");
            e.HasIndex(a => a.Timestamp);
            e.Property(a => a.Action).HasMaxLength(100);
        });

        builder.Entity<RecentView>(e =>
        {
            e.ToTable("recent_views");
            e.HasKey(r => new { r.UserId, r.DocumentId });
            e.HasIndex(r => new { r.UserId, r.ViewedAt });
            e.HasOne(r => r.Document).WithMany().HasForeignKey(r => r.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<CorrectionRule>(e =>
        {
            e.ToTable("correction_rules");
            e.HasIndex(r => r.CorrespondentKey);
        });

        builder.Entity<SearchTerm>(e =>
        {
            e.ToTable("search_terms");
            e.HasKey(t => t.Term);
            e.Property(t => t.Term).HasMaxLength(64);
            e.HasIndex(t => t.Term).HasMethod("gin").HasOperators("gin_trgm_ops").HasDatabaseName("ix_search_terms_term_trgm");
        });

        builder.Entity<DocumentIdentifier>(e =>
        {
            e.ToTable("document_identifiers");
            e.HasIndex(i => i.NormalizedValue, "ix_document_identifiers_normalized_value");
            e.HasIndex(i => i.DocumentId);
            e.HasIndex(i => i.NormalizedValue, "ix_document_identifiers_normalized_value_trgm").HasMethod("gin").HasOperators("gin_trgm_ops")
                .HasDatabaseName("ix_document_identifiers_normalized_value_trgm");
            e.Property(i => i.Value).HasMaxLength(200);
            e.Property(i => i.NormalizedValue).HasMaxLength(200);
            e.HasOne<Document>().WithMany().HasForeignKey(i => i.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<WorkerStatus>(e =>
        {
            e.ToTable("worker_status");
            e.HasKey(w => w.WorkerId);
            e.Property(w => w.Metrics).HasColumnType("jsonb");
            e.Property(w => w.Capabilities).HasColumnType("jsonb");
        });
    }
}
