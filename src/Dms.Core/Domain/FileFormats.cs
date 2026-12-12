using System.Text;

namespace Dms.Core.Domain;

public sealed record FormatInfo(FileFormat Format, string MimeType, string Label);

/// <summary>Erkennt Dokumentformate anhand der Dateiendung und prüft die Signatur (Magic Bytes).</summary>
public static class FileFormats
{
    private static readonly Dictionary<string, FormatInfo> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = new(FileFormat.Pdf, "application/pdf", "PDF"),
        [".jpg"] = new(FileFormat.Image, "image/jpeg", "JPEG-Bild"),
        [".jpeg"] = new(FileFormat.Image, "image/jpeg", "JPEG-Bild"),
        [".png"] = new(FileFormat.Image, "image/png", "PNG-Bild"),
        [".tif"] = new(FileFormat.Image, "image/tiff", "TIFF-Bild"),
        [".tiff"] = new(FileFormat.Image, "image/tiff", "TIFF-Bild"),
        [".webp"] = new(FileFormat.Image, "image/webp", "WebP-Bild"),
        [".bmp"] = new(FileFormat.Image, "image/bmp", "BMP-Bild"),
        [".gif"] = new(FileFormat.Image, "image/gif", "GIF-Bild"),
        [".docx"] = new(FileFormat.Docx, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "Word-Dokument"),
        [".xlsx"] = new(FileFormat.Xlsx, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Excel-Tabelle"),
        [".pptx"] = new(FileFormat.Pptx, "application/vnd.openxmlformats-officedocument.presentationml.presentation", "PowerPoint-Präsentation"),
        [".odt"] = new(FileFormat.Odt, "application/vnd.oasis.opendocument.text", "OpenDocument-Text"),
        [".ods"] = new(FileFormat.Ods, "application/vnd.oasis.opendocument.spreadsheet", "OpenDocument-Tabelle"),
        [".odp"] = new(FileFormat.Odp, "application/vnd.oasis.opendocument.presentation", "OpenDocument-Präsentation"),
        [".txt"] = new(FileFormat.PlainText, "text/plain", "Textdatei"),
        [".md"] = new(FileFormat.Markdown, "text/markdown", "Markdown"),
        [".markdown"] = new(FileFormat.Markdown, "text/markdown", "Markdown"),
        [".csv"] = new(FileFormat.Csv, "text/csv", "CSV-Tabelle"),
        [".html"] = new(FileFormat.Html, "text/html", "HTML-Dokument"),
        [".htm"] = new(FileFormat.Html, "text/html", "HTML-Dokument"),
        [".eml"] = new(FileFormat.Eml, "message/rfc822", "E-Mail"),
        [".msg"] = new(FileFormat.Msg, "application/vnd.ms-outlook", "Outlook-Nachricht"),
        [".doc"] = new(FileFormat.LegacyOffice, "application/msword", "Word-Dokument (alt)"),
        [".xls"] = new(FileFormat.LegacyOffice, "application/vnd.ms-excel", "Excel-Tabelle (alt)"),
        [".ppt"] = new(FileFormat.LegacyOffice, "application/vnd.ms-powerpoint", "PowerPoint (alt)"),
        [".rtf"] = new(FileFormat.Rtf, "application/rtf", "RTF-Dokument"),
    };

    public static IReadOnlyCollection<string> SupportedExtensions => ByExtension.Keys;

    public static FormatInfo? FromExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return null;
        if (!extension.StartsWith('.')) extension = "." + extension;
        return ByExtension.TryGetValue(extension, out var info) ? info : null;
    }

    public static FormatInfo? FromFileName(string fileName) => FromExtension(Path.GetExtension(fileName));

    public static bool IsSupported(string fileName) => FromFileName(fileName) is not null;

    /// <summary>
    /// Prüft, ob der Dateiinhalt zur Endung passt. Liefert null bei Übereinstimmung, sonst eine verständliche Begründung.
    /// </summary>
    public static string? ValidateSignature(FileFormat format, ReadOnlySpan<byte> head)
    {
        bool StartsWith(ReadOnlySpan<byte> data, params byte[] signature) => data.Length >= signature.Length && data[..signature.Length].SequenceEqual(signature);
        bool IsZip(ReadOnlySpan<byte> data) => StartsWith(data, 0x50, 0x4B, 0x03, 0x04);
        bool IsOle(ReadOnlySpan<byte> data) => StartsWith(data, 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1);

        if (head.IsEmpty) return "Die Datei ist leer.";
        switch (format)
        {
            case FileFormat.Pdf:
                var limit = Math.Min(head.Length, 1024);
                return head[..limit].IndexOf("%PDF-"u8) >= 0 ? null : "Die Datei enthält keine gültige PDF-Signatur.";
            case FileFormat.Image:
                if (StartsWith(head, 0xFF, 0xD8, 0xFF) || StartsWith(head, 0x89, 0x50, 0x4E, 0x47) ||
                    StartsWith(head, 0x49, 0x49, 0x2A, 0x00) || StartsWith(head, 0x4D, 0x4D, 0x00, 0x2A) ||
                    StartsWith(head, 0x42, 0x4D) || StartsWith(head, 0x47, 0x49, 0x46, 0x38) ||
                    (head.Length >= 12 && StartsWith(head, 0x52, 0x49, 0x46, 0x46) && head[8..12].SequenceEqual("WEBP"u8)))
                    return null;
                return "Die Datei ist kein unterstütztes Bildformat.";
            case FileFormat.Docx or FileFormat.Xlsx or FileFormat.Pptx:
                if (IsZip(head)) return null;
                return IsOle(head) ? "Das Office-Dokument ist verschlüsselt oder kennwortgeschützt." : "Die Datei ist kein gültiges Office-Open-XML-Dokument.";
            case FileFormat.Odt or FileFormat.Ods or FileFormat.Odp:
                return IsZip(head) ? null : "Die Datei ist kein gültiges OpenDocument-Dokument.";
            case FileFormat.Msg or FileFormat.LegacyOffice:
                return IsOle(head) ? null : "Die Datei hat keine gültige OLE-Signatur.";
            case FileFormat.Rtf:
                return StartsWith(head, "{\\rtf"u8.ToArray()) ? null : "Die Datei ist kein gültiges RTF-Dokument.";
            case FileFormat.PlainText or FileFormat.Markdown or FileFormat.Csv or FileFormat.Html or FileFormat.Eml:
                return LooksBinary(head) ? "Die Datei scheint keine Textdatei zu sein." : null;
            default:
                return "Dateiformat wird nicht unterstützt.";
        }
    }

    /// <summary>Heuristik: NUL-Bytes in den ersten Bytes deuten auf Binärdaten hin (UTF-16 mit BOM ausgenommen).</summary>
    public static bool LooksBinary(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF))) return false;
        var limit = Math.Min(head.Length, 8192);
        for (var i = 0; i < limit; i++)
            if (head[i] == 0) return true;
        return false;
    }

    /// <summary>Formate, die im Browser gefahrlos inline angezeigt werden dürfen (keine aktiven Inhalte).</summary>
    public static bool IsInlineSafe(string mimeType) =>
        mimeType is "application/pdf" or "image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/bmp";

    public static string IconFor(FileFormat format) => format switch
    {
        FileFormat.Pdf => "fa-file-pdf",
        FileFormat.Image => "fa-file-image",
        FileFormat.Docx or FileFormat.Odt or FileFormat.Rtf => "fa-file-word",
        FileFormat.Xlsx or FileFormat.Ods or FileFormat.Csv => "fa-file-excel",
        FileFormat.Pptx or FileFormat.Odp => "fa-file-powerpoint",
        FileFormat.Eml or FileFormat.Msg => "fa-envelope",
        FileFormat.Html => "fa-file-code",
        FileFormat.LegacyOffice => "fa-file-lines",
        _ => "fa-file-lines",
    };

    public static Encoding DetectTextEncoding(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) return new UTF8Encoding(false);
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return Encoding.Unicode;
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF) return Encoding.BigEndianUnicode;
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(data);
            return new UTF8Encoding(false);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1;
        }
    }
}
