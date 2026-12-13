using Dms.Core.Domain;
using Microsoft.AspNetCore.Identity;
using NpgsqlTypes;

namespace Dms.Infrastructure.Data;

public sealed class Document
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    /// <summary>SHA-256 des Originals in Kleinbuchstaben-Hex. Eindeutig: identische Dateien = ein logisches Dokument.</summary>
    public string Sha256 { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public FileFormat Format { get; set; }
    public string MimeType { get; set; } = "application/octet-stream";
    public string Extension { get; set; } = string.Empty;
    public string OriginalFileName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateOnly? DocumentDate { get; set; }
    public Guid? CorrespondentId { get; set; }
    public Correspondent? Correspondent { get; set; }
    public Guid? DocumentTypeId { get; set; }
    public DocumentType? DocumentType { get; set; }
    public Guid? CategoryId { get; set; }
    public Category? Category { get; set; }
    public string? Recipient { get; set; }
    public string? Summary { get; set; }
    public string? Notes { get; set; }
    public int PageCount { get; set; }
    public string? Language { get; set; }
    public DocumentStatus Status { get; set; }
    public OcrStatus OcrStatus { get; set; }
    public AiStatus AiStatus { get; set; }
    public AiStatus EmbeddingStatus { get; set; }
    public ReviewStatus ReviewStatus { get; set; }
    public TaxRelevance TaxRelevance { get; set; }
    public string? TaxCategoryKey { get; set; }
    public int? TaxYear { get; set; }
    public decimal? AmountGross { get; set; }
    public string? Currency { get; set; }
    /// <summary>Feldschlüssel, die manuell gesetzt wurden und von der KI nicht überschrieben werden dürfen.</summary>
    public List<string> LockedFields { get; set; } = [];
    /// <summary>Zusätzliche strukturierte Metadaten (E-Mail-Kopf, Office-Eigenschaften, OCR-Statistik …).</summary>
    public string Metadata { get; set; } = "{}";
    /// <summary>Relativer Pfad der verwalteten Kopie im Datenverzeichnis (null bei reinen Referenzdokumenten).</summary>
    public string? StoragePath { get; set; }
    public string? OcrPdfPath { get; set; }
    public string? PreviewPdfPath { get; set; }
    public string? ThumbnailPath { get; set; }
    public bool HasTextLayer { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset? FileCreatedAt { get; set; }
    public DateTimeOffset? FileModifiedAt { get; set; }
    public DateTimeOffset ImportedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ProcessedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public NpgsqlTsVector? SearchVector { get; set; }
    public uint Version { get; set; }

    public List<DocumentLocation> Locations { get; set; } = [];
    public List<DocumentVersion> Versions { get; set; } = [];
    public List<DocumentPage> Pages { get; set; } = [];
    public List<DocumentTag> Tags { get; set; } = [];
    public List<DocumentField> Fields { get; set; } = [];
    public List<DocumentStep> Steps { get; set; } = [];
}

public sealed class DocumentSource
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = string.Empty;
    public SourceKind Kind { get; set; }
    /// <summary>Pfad im Container (z. B. /sources/archiv). Muss innerhalb der erlaubten Wurzeln liegen.</summary>
    public string RootPath { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool Recursive { get; set; } = true;
    public bool WatchChanges { get; set; } = true;
    public int ScanIntervalMinutes { get; set; } = 60;
    /// <summary>Bei Referenzquellen optional eine verwaltete Sicherheitskopie anlegen.</summary>
    public bool KeepManagedCopy { get; set; }
    public InboxAfterImport AfterImport { get; set; } = InboxAfterImport.Keep;
    public string? IncludePatterns { get; set; }
    public string? ExcludePatterns { get; set; }
    public bool IsSystem { get; set; }
    public SourceStatus Status { get; set; }
    public string? StatusMessage { get; set; }
    public DateTimeOffset? LastScanStartedAt { get; set; }
    public DateTimeOffset? LastScanCompletedAt { get; set; }
    public int LastScanFileCount { get; set; }
    public int LastScanNewCount { get; set; }
    public int LastScanUnsupportedCount { get; set; }
    public int LastScanErrorCount { get; set; }
    /// <summary>Zusammenfassung des letzten Scans (nicht unterstützte Endungen, Fehler mit Pfad) als JSON.</summary>
    public string LastScanReport { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class DocumentLocation
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public Guid SourceId { get; set; }
    public DocumentSource? Source { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTimeOffset? FileModifiedAt { get; set; }
    public LocationStatus Status { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? MissingSince { get; set; }
}

/// <summary>Historie: neue Inhalte am selben Speicherort, Umbenennungen und Verschiebungen.</summary>
public sealed class DocumentVersion
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public string Kind { get; set; } = "imported"; // imported, new-version, moved, renamed, duplicate-found, replaced-by
    public Guid? SourceId { get; set; }
    public string? RelativePath { get; set; }
    public string? PreviousRelativePath { get; set; }
    public Guid? RelatedDocumentId { get; set; }
    public string? Sha256 { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class DocumentPage
{
    public long Id { get; set; }
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public int PageNumber { get; set; }
    public string Text { get; set; } = string.Empty;
    public PageTextSource Source { get; set; }
    public TextQuality Quality { get; set; }
    public double? OcrConfidence { get; set; }
    public bool IsIndexed { get; set; } = true;
    public int CharCount { get; set; }
    public int WordCount { get; set; }
    public string? Language { get; set; }
    public NpgsqlTsVector? SearchVector { get; set; }
}

public sealed class DocumentChunk
{
    public long Id { get; set; }
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public int ChunkIndex { get; set; }
    public int PageFrom { get; set; }
    public int PageTo { get; set; }
    public string Text { get; set; } = string.Empty;
    /// <summary>Kennzeichnet die Chunking-Parameter (Größe/Überlappung/Version), um veraltete Chunks zu erkennen.</summary>
    public string ChunkingKey { get; set; } = string.Empty;
}

public sealed class EmbeddingModel
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Dimensions { get; set; }
    public bool IsActive { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Strukturierte Metadaten je Dokument mit Herkunft (KI, Benutzer, Regel, Extraktor), Bestätigung und Belegstelle.</summary>
public sealed class DocumentField
{
    public long Id { get; set; }
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public string Key { get; set; } = string.Empty;
    public string? Value { get; set; }
    public FieldOrigin Origin { get; set; }
    public EvidenceStatus EvidenceStatus { get; set; }
    public bool IsConfirmed { get; set; }
    public int? PageNumber { get; set; }
    public string? Evidence { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? UpdatedByUserId { get; set; }
}

public sealed class AiAnalysis
{
    public long Id { get; set; }
    public Guid DocumentId { get; set; }
    public string Model { get; set; } = string.Empty;
    public string PromptVersion { get; set; } = string.Empty;
    public string RawResponse { get; set; } = "{}";
    public string ValidatedResult { get; set; } = "{}";
    public string Warnings { get; set; } = "[]";
    public double? Confidence { get; set; }
    public int InputChars { get; set; }
    public bool UsedImages { get; set; }
    public int DurationMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Gemeinsame Form von Dokumenttypen und Kategorien (pflegbar in „Kategorien &amp; Regeln“).</summary>
public interface ICatalogItem
{
    Guid Id { get; }
    string Key { get; set; }
    string Name { get; set; }
    string Icon { get; set; }
    string Color { get; set; }
    string? Description { get; set; }
    bool IsActive { get; set; }
    int SortOrder { get; set; }
}

public sealed class DocumentType : ICatalogItem
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Icon { get; set; } = "fa-file";
    public string Color { get; set; } = "#6b7280";
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}

public sealed class Category : ICatalogItem
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Icon { get; set; } = "fa-folder";
    public string Color { get; set; } = "#6b7280";
    public string? Description { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}

public sealed class Correspondent
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = string.Empty;
    /// <summary>Normalisierter Vergleichsschlüssel (Umlaute gefaltet, Rechtsform entfernt).</summary>
    public string NameKey { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Tag
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = string.Empty;
    public string NameKey { get; set; } = string.Empty;
    public string Color { get; set; } = "#64748b";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class DocumentTag
{
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public Guid TagId { get; set; }
    public Tag? Tag { get; set; }
    public FieldOrigin Origin { get; set; }
}

public sealed class ProcessingJob
{
    public long Id { get; set; }
    public JobType Type { get; set; }
    public JobLane Lane { get; set; }
    public JobStatus Status { get; set; }
    public int Priority { get; set; }
    public Guid? DocumentId { get; set; }
    public Guid? SourceId { get; set; }
    /// <summary>Jobspezifische Parameter als JSON (z. B. Pfad, Force-Flag, Grund).</summary>
    public string Payload { get; set; } = "{}";
    public string DedupKey { get; set; } = string.Empty;
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public DateTimeOffset AvailableAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? LockedBy { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public bool CancelRequested { get; set; }
    public string? LastError { get; set; }
    public string? ProgressMessage { get; set; }
    public int? ProgressPercent { get; set; }
    public int? DurationMs { get; set; }
}

public sealed class ProcessingEvent
{
    public long Id { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string Level { get; set; } = "Information";
    public string Category { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Exception { get; set; }
    public Guid? DocumentId { get; set; }
    public long? JobId { get; set; }
    public string? Source { get; set; } // web oder worker; Ausgaben externer Programme erkennt man an der Kategorie tool:…
}

public sealed class DocumentStep
{
    public long Id { get; set; }
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public PipelineStep Step { get; set; }
    public StepStatus Status { get; set; }
    /// <summary>Version des Verarbeitungsschritts; ändert sich die Pipeline, werden Schritte gezielt erneut ausgeführt.</summary>
    public int PipelineVersion { get; set; }
    public string? Engine { get; set; }
    public string? EngineVersion { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int? DurationMs { get; set; }
    public string? Message { get; set; }
    public string Details { get; set; } = "{}";
}

public sealed class SavedSearch
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Query { get; set; } = string.Empty;
    /// <summary>Serialisierte Filter (Querystring der Dokumentliste).</summary>
    public string Filters { get; set; } = string.Empty;
    public bool ShowOnDashboard { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ApplicationSetting
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = "{}";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AuditEvent
{
    public long Id { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public Guid? UserId { get; set; }
    public string? UserName { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? EntityType { get; set; }
    public string? EntityId { get; set; }
    public string? Details { get; set; }
    public string? IpAddress { get; set; }
}

public sealed class RecentView
{
    public Guid UserId { get; set; }
    public Guid DocumentId { get; set; }
    public Document? Document { get; set; }
    public DateTimeOffset ViewedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class CorrectionRule
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string CorrespondentKey { get; set; } = string.Empty;
    public string CorrespondentName { get; set; } = string.Empty;
    public string? DocumentTypeKey { get; set; }
    public string? SetCategoryKey { get; set; }
    public string? SetDocumentTypeKey { get; set; }
    public List<string> AddTags { get; set; } = [];
    public string? SetTaxCategoryKey { get; set; }
    public bool IsActive { get; set; } = true;
    public int TimesApplied { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? CreatedByUserId { get; set; }
}

/// <summary>Suchlexikon aller indexierten Wörter für Tippfehlertoleranz und Wortzusammensetzungen (Trigramm-Index).</summary>
public sealed class SearchTerm
{
    public string Term { get; set; } = string.Empty;
    public int DocumentCount { get; set; }
}

public sealed class DocumentIdentifier
{
    public long Id { get; set; }
    public Guid DocumentId { get; set; }
    public IdentifierKind Kind { get; set; }
    public string Value { get; set; } = string.Empty;
    public string NormalizedValue { get; set; } = string.Empty;
    public int PageNumber { get; set; }
}

public sealed class WorkerStatus
{
    public string WorkerId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset HeartbeatAt { get; set; }
    public string Version { get; set; } = string.Empty;
    /// <summary>Letzter Metrik-Schnappschuss (CPU, RAM, Datenträger, GPU, Ollama, Warteschlangen) als JSON.</summary>
    public string Metrics { get; set; } = "{}";
    public string Capabilities { get; set; } = "{}";
}

public sealed class AppUser : IdentityUser<Guid>
{
    public string? DisplayName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastLoginAt { get; set; }
    public string Theme { get; set; } = "system";
}

public sealed class AppRole : IdentityRole<Guid>
{
    public AppRole() { }
    public AppRole(string name) : base(name) { Id = Guid.CreateVersion7(); }
}

public static class Roles
{
    public const string Admin = "Admin";
    public const string User = "Benutzer";
    public const string Reader = "Leser";
    public static readonly string[] All = [Admin, User, Reader];
    public const string EditorsPolicy = "Editors";
    public const string AdminPolicy = "Admins";
}
