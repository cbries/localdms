using System.Globalization;
using System.Text.RegularExpressions;
using Dms.Core.Domain;
using Dms.Core.Jobs;

namespace Dms.Web.Infrastructure;

public sealed record BadgeInfo(string Label, string Css, string Icon);

/// <summary>Formatierungs- und Darstellungshilfen für die Razor-Seiten (deutsche Formate, Status-Badges, Icons).</summary>
public static partial class Ui
{
    public static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public static string Date(DateOnly? date) => date?.ToString("dd.MM.yyyy", German) ?? "–";

    public static string Date(DateTimeOffset? value) => value is null ? "–" : value.Value.ToLocalTime().ToString("dd.MM.yyyy", German);

    public static string DateTime(DateTimeOffset? value) => value is null ? "–" : value.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm", German);

    public static string Iso(DateTimeOffset? value) => value?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;

    public static string Relative(DateTimeOffset? value, DateTimeOffset? now = null)
    {
        if (value is null) return "–";
        var diff = (now ?? DateTimeOffset.UtcNow) - value.Value;
        if (diff < TimeSpan.Zero) diff = TimeSpan.Zero;
        return diff.TotalSeconds switch
        {
            < 45 => "gerade eben",
            < 90 => "vor 1 Minute",
            < 3600 => $"vor {(int)Math.Round(diff.TotalMinutes)} Minuten",
            < 5400 => "vor 1 Stunde",
            < 86400 => $"vor {(int)Math.Round(diff.TotalHours)} Stunden",
            < 172800 => "gestern",
            < 2592000 => $"vor {(int)Math.Round(diff.TotalDays)} Tagen",
            _ => Date(value),
        };
    }

    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : value.ToString(value >= 100 ? "0" : "0.#", German) + " " + units[unit];
    }

    public static string Amount(decimal? amount, string? currency = "EUR")
    {
        if (amount is null) return "–";
        var symbol = string.IsNullOrWhiteSpace(currency) || currency.Equals("EUR", StringComparison.OrdinalIgnoreCase) ? "€" : currency.ToUpperInvariant();
        return amount.Value.ToString("#,##0.00", German) + " " + symbol;
    }

    public static string Number(long value) => value.ToString("#,##0", German);

    public static string Duration(int? milliseconds)
    {
        if (milliseconds is null) return "–";
        var span = TimeSpan.FromMilliseconds(milliseconds.Value);
        return span.TotalSeconds < 1 ? $"{milliseconds} ms"
            : span.TotalMinutes < 1 ? span.TotalSeconds.ToString("0.#", German) + " s"
            : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min {span.Seconds} s"
            : $"{(int)span.TotalHours} h {span.Minutes} min";
    }

    /// <summary>Nur sichere Hex-Farben zulassen (werden in style-Attributen verwendet).</summary>
    public static string Color(string? color, string fallback = "#64748b") =>
        color is not null && HexColor().IsMatch(color) ? color : fallback;

    /// <summary>Nur Font-Awesome-Klassen der Form „fa-xyz“ zulassen.</summary>
    public static string Icon(string? icon, string fallback = "fa-file-lines") =>
        icon is not null && IconPattern().IsMatch(icon) ? icon : fallback;

    public static BadgeInfo Status(DocumentStatus status) => status switch
    {
        DocumentStatus.Pending => new("Wartet", "badge-gray", "fa-hourglass-start"),
        DocumentStatus.Processing => new("In Verarbeitung", "badge-blue", "fa-spinner fa-spin"),
        DocumentStatus.Searchable => new("Durchsuchbar", "badge-blue", "fa-magnifying-glass"),
        DocumentStatus.Completed => new("Fertig", "badge-green", "fa-circle-check"),
        DocumentStatus.Failed => new("Fehler", "badge-red", "fa-triangle-exclamation"),
        _ => new(status.ToString(), "badge-gray", "fa-circle"),
    };

    public static BadgeInfo Ai(AiStatus status) => status switch
    {
        AiStatus.Pending => new("KI ausstehend", "badge-gray", "fa-wand-magic-sparkles"),
        AiStatus.Completed => new("KI analysiert", "badge-purple", "fa-wand-magic-sparkles"),
        AiStatus.Failed => new("KI-Fehler", "badge-red", "fa-wand-magic-sparkles"),
        AiStatus.Disabled => new("KI deaktiviert", "badge-gray", "fa-power-off"),
        AiStatus.Unavailable => new("KI nicht erreichbar", "badge-yellow", "fa-plug-circle-xmark"),
        AiStatus.Skipped => new("KI übersprungen", "badge-gray", "fa-forward"),
        _ => new(status.ToString(), "badge-gray", "fa-circle"),
    };

    public static BadgeInfo Review(ReviewStatus status) => status switch
    {
        ReviewStatus.New => new("Ungeprüft", "badge-blue", "fa-inbox"),
        ReviewStatus.NeedsReview => new("Prüfen", "badge-yellow", "fa-eye"),
        _ => new("Geprüft", "badge-green", "fa-check"),
    };

    public static BadgeInfo Tax(TaxRelevance relevance) => relevance switch
    {
        TaxRelevance.Potential => new("Evtl. steuerrelevant", "badge-yellow", "fa-scale-unbalanced"),
        TaxRelevance.Confirmed => new("Steuerrelevant", "badge-green", "fa-landmark"),
        TaxRelevance.Rejected => new("Nicht steuerrelevant", "badge-gray", "fa-ban"),
        _ => new("–", "badge-gray", "fa-minus"),
    };

    public static string Ocr(OcrStatus status) => status switch
    {
        OcrStatus.Pending => "ausstehend",
        OcrStatus.NotRequired => "nicht nötig (Textebene vorhanden)",
        OcrStatus.Completed => "abgeschlossen",
        OcrStatus.Partial => "teilweise",
        OcrStatus.Failed => "fehlgeschlagen",
        OcrStatus.Disabled => "deaktiviert",
        OcrStatus.NotApplicable => "nicht anwendbar",
        _ => status.ToString(),
    };

    public static string Step(PipelineStep step) => step switch
    {
        PipelineStep.Import => "Import",
        PipelineStep.Extract => "Textextraktion",
        PipelineStep.Ocr => "OCR",
        PipelineStep.Index => "Suchindex",
        PipelineStep.Thumbnail => "Vorschaubild",
        PipelineStep.Classify => "KI-Analyse",
        PipelineStep.Embed => "Embeddings",
        _ => step.ToString(),
    };

    public static BadgeInfo StepStatus(StepStatus status) => status switch
    {
        Core.Domain.StepStatus.Pending => new("Ausstehend", "badge-gray", "fa-clock"),
        Core.Domain.StepStatus.Running => new("Läuft", "badge-blue", "fa-spinner fa-spin"),
        Core.Domain.StepStatus.Succeeded => new("OK", "badge-green", "fa-check"),
        Core.Domain.StepStatus.Failed => new("Fehler", "badge-red", "fa-xmark"),
        Core.Domain.StepStatus.Skipped => new("Übersprungen", "badge-gray", "fa-forward"),
        _ => new(status.ToString(), "badge-gray", "fa-circle"),
    };

    public static string FormatIcon(FileFormat format) => format switch
    {
        FileFormat.Pdf => "fa-file-pdf text-rose-600",
        FileFormat.Image => "fa-file-image text-amber-600",
        FileFormat.Docx or FileFormat.Odt or FileFormat.Rtf => "fa-file-word text-sky-600",
        FileFormat.Xlsx or FileFormat.Ods or FileFormat.Csv => "fa-file-excel text-emerald-600",
        FileFormat.Pptx or FileFormat.Odp => "fa-file-powerpoint text-orange-600",
        FileFormat.Eml or FileFormat.Msg => "fa-envelope text-violet-600",
        FileFormat.Html => "fa-file-code text-slate-600",
        FileFormat.LegacyOffice => "fa-file text-sky-700",
        _ => "fa-file-lines text-slate-500",
    };

    public static string FormatLabel(FileFormat format) => format switch
    {
        FileFormat.Pdf => "PDF",
        FileFormat.Image => "Bild",
        FileFormat.Docx => "Word",
        FileFormat.Xlsx => "Excel",
        FileFormat.Pptx => "PowerPoint",
        FileFormat.Odt => "ODT",
        FileFormat.Ods => "ODS",
        FileFormat.Odp => "ODP",
        FileFormat.PlainText => "Text",
        FileFormat.Markdown => "Markdown",
        FileFormat.Csv => "CSV",
        FileFormat.Html => "HTML",
        FileFormat.Eml => "E-Mail",
        FileFormat.Msg => "Outlook",
        FileFormat.LegacyOffice => "Office (alt)",
        FileFormat.Rtf => "RTF",
        _ => "Unbekannt",
    };

    public static string SourceKind(SourceKind kind) => kind switch
    {
        Core.Domain.SourceKind.Reference => "Archiv (nur lesen)",
        Core.Domain.SourceKind.Managed => "Verwaltet (Uploads)",
        Core.Domain.SourceKind.Inbox => "Eingangsordner",
        _ => kind.ToString(),
    };

    public static BadgeInfo SourceStatus(SourceStatus status) => status switch
    {
        Core.Domain.SourceStatus.Online => new("Online", "badge-green", "fa-circle-check"),
        Core.Domain.SourceStatus.Offline => new("Offline", "badge-red", "fa-plug-circle-xmark"),
        Core.Domain.SourceStatus.Warning => new("Warnung", "badge-yellow", "fa-triangle-exclamation"),
        Core.Domain.SourceStatus.Error => new("Fehler", "badge-red", "fa-circle-xmark"),
        _ => new("Unbekannt", "badge-gray", "fa-circle-question"),
    };

    public static BadgeInfo Job(JobStatus status) => status switch
    {
        JobStatus.Pending => new(JobRules.DisplayName(status), "badge-gray", "fa-clock"),
        JobStatus.Running => new(JobRules.DisplayName(status), "badge-blue", "fa-spinner fa-spin"),
        JobStatus.Succeeded => new(JobRules.DisplayName(status), "badge-green", "fa-check"),
        JobStatus.Failed => new(JobRules.DisplayName(status), "badge-red", "fa-xmark"),
        JobStatus.Cancelled => new(JobRules.DisplayName(status), "badge-gray", "fa-ban"),
        _ => new(status.ToString(), "badge-gray", "fa-circle"),
    };

    public static string FieldOrigin(FieldOrigin origin) => origin switch
    {
        Core.Domain.FieldOrigin.Extractor => "Erkannt",
        Core.Domain.FieldOrigin.Ai => "KI",
        Core.Domain.FieldOrigin.Rule => "Regel",
        Core.Domain.FieldOrigin.User => "Manuell",
        _ => origin.ToString(),
    };

    public static string Truncate(string? text, int length) =>
        string.IsNullOrEmpty(text) || text.Length <= length ? text ?? string.Empty : text[..(length - 1)].TrimEnd() + "…";

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColor();

    [GeneratedRegex("^fa-[a-z0-9-]{1,40}$")]
    private static partial Regex IconPattern();
}
