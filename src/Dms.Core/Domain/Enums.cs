namespace Dms.Core.Domain;

/// <summary>Betriebsmodus einer Dokumentenquelle.</summary>
public enum SourceKind
{
    /// <summary>Bestehendes Archiv: Dateien bleiben unverändert am Ursprungsort (read-only).</summary>
    Reference = 0,
    /// <summary>Vom DMS verwalteter Speicher (Uploads und Importe, inhaltsadressiert).</summary>
    Managed = 1,
    /// <summary>Eingangsordner: Dateien werden in den verwalteten Speicher übernommen.</summary>
    Inbox = 2,
}

public enum SourceStatus { Unknown = 0, Online = 1, Offline = 2, Warning = 3, Error = 4 }

public enum InboxAfterImport { Keep = 0, MoveToProcessed = 1 }

public enum LocationStatus
{
    Present = 0,
    /// <summary>Datei wurde bei einem vollständigen, erfolgreichen Scan nicht mehr gefunden.</summary>
    Missing = 1,
}

public enum DocumentStatus
{
    Pending = 0,
    Processing = 1,
    /// <summary>Text ist extrahiert und im Volltextindex – das Dokument ist auffindbar.</summary>
    Searchable = 2,
    Completed = 3,
    Failed = 4,
}

public enum OcrStatus { Pending = 0, NotRequired = 1, Completed = 2, Partial = 3, Failed = 4, Disabled = 5, NotApplicable = 6 }

public enum AiStatus { Pending = 0, Completed = 1, Failed = 2, Disabled = 3, Unavailable = 4, Skipped = 5 }

public enum ReviewStatus { New = 0, NeedsReview = 1, Reviewed = 2 }

public enum TaxRelevance { None = 0, Potential = 1, Confirmed = 2, Rejected = 3 }

public enum FieldOrigin { Extractor = 0, Ai = 1, Rule = 2, User = 3 }

public enum JobType { ScanSource = 0, Import = 1, Extract = 2, Thumbnail = 3, Classify = 4, Embed = 5 }

/// <summary>Ressourcenklasse eines Jobs; jede Lane hat eine eigene, konfigurierbare Parallelität.</summary>
public enum JobLane { Io = 0, Ocr = 1, Ai = 2 }

public enum JobStatus { Pending = 0, Running = 1, Succeeded = 2, Failed = 3, Cancelled = 4 }

public enum StepStatus { Pending = 0, Running = 1, Succeeded = 2, Failed = 3, Skipped = 4 }

public enum PipelineStep { Import = 0, Extract = 1, Ocr = 2, Index = 3, Thumbnail = 4, Classify = 5, Embed = 6 }

public enum FileFormat
{
    Unknown = 0, Pdf, Image, Docx, Xlsx, Pptx, Odt, Ods, Odp, PlainText, Markdown, Csv, Html, Eml, Msg, LegacyOffice, Rtf,
}

public enum PageTextSource { None = 0, Embedded = 1, Ocr = 2, Office = 3, Converted = 4, Plain = 5, Email = 6, Vision = 7 }

public enum TextQuality { Empty = 0, Poor = 1, Fair = 2, Good = 3 }

public enum IdentifierKind { Iban = 0, InvoiceNumber = 1, ContractNumber = 2, CustomerNumber = 3, TaxNumber = 4, Amount = 5, Date = 6, Code = 7, Email = 8 }

public enum EvidenceStatus { Verified = 0, Unverified = 1, Rejected = 2 }

/// <summary>Prioritäten: höhere Werte werden zuerst verarbeitet.</summary>
public static class JobPriority
{
    public const int Upload = 100;
    public const int Manual = 80;
    public const int Inbox = 90;
    public const int NewFile = 50;
    public const int InitialImport = 10;
    public const int Background = 0;
}

public static class JobTypeExtensions
{
    public static JobLane Lane(this JobType type) => type switch
    {
        JobType.Extract => JobLane.Ocr,
        JobType.Classify or JobType.Embed => JobLane.Ai,
        _ => JobLane.Io,
    };
}
