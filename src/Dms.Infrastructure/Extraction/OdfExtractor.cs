using System.IO.Compression;
using System.Text;
using System.Xml;
using Dms.Core.Domain;
using Dms.Core.Text;

namespace Dms.Infrastructure.Extraction;

/// <summary>Extrahiert Text aus OpenDocument-Dateien (ODT, ODS, ODP) direkt aus content.xml.</summary>
public sealed class OdfExtractor : IDocumentExtractor
{
    private const string TextNs = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private const string TableNs = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private const string DrawNs = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private const string ManifestNs = "urn:oasis:names:tc:opendocument:xmlns:manifest:1.0";
    private const int MaxChars = 2_000_000;

    public bool CanHandle(FileFormat format) => format is FileFormat.Odt or FileFormat.Ods or FileFormat.Odp;

    public Task<ExtractionResult> ExtractAsync(string path, FileFormat format, CancellationToken ct)
    {
        var result = new ExtractionResult { Engine = "ODF-Reader", EngineVersion = "1" };
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (IsEncrypted(zip))
                throw new DocumentProcessingException("Das OpenDocument ist passwortgeschützt.", DocumentProcessingException.Encrypted);
            ReadMeta(zip, result);
            var content = zip.GetEntry("content.xml") ?? throw new DocumentProcessingException("content.xml fehlt – keine gültige OpenDocument-Datei.", DocumentProcessingException.Corrupt);
            using var stream = content.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true });
            var units = ReadUnits(reader, format, ct);
            if (format == FileFormat.Odt)
            {
                var sections = TextPaginator.Split(TextNormalizer.CleanExtractedText(units.FirstOrDefault() ?? string.Empty));
                for (var i = 0; i < sections.Count; i++) result.Pages.Add(new ExtractedPage(i + 1, sections[i], PageTextSource.Office));
                result.HasRealPages = false;
            }
            else
            {
                for (var i = 0; i < units.Count; i++) result.Pages.Add(new ExtractedPage(i + 1, TextNormalizer.CleanExtractedText(units[i]), PageTextSource.Office));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException)
        {
            throw new DocumentProcessingException($"Die OpenDocument-Datei ist beschädigt: {ex.Message}", DocumentProcessingException.Corrupt, ex);
        }
        return Task.FromResult(result);
    }

    private static bool IsEncrypted(ZipArchive zip)
    {
        var manifest = zip.GetEntry("META-INF/manifest.xml");
        if (manifest is null) return false;
        using var stream = manifest.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        while (reader.Read())
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "encryption-data" && reader.NamespaceURI == ManifestNs) return true;
        return false;
    }

    private static void ReadMeta(ZipArchive zip, ExtractionResult result)
    {
        var meta = zip.GetEntry("meta.xml");
        if (meta is null) return;
        using var stream = meta.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;
            switch (reader.LocalName)
            {
                case "title":
                    var title = reader.ReadElementContentAsString().Trim();
                    if (title.Length > 0) result.Title = title;
                    break;
                case "initial-creator":
                    var creator = reader.ReadElementContentAsString().Trim();
                    if (creator.Length > 0) result.Metadata["office_author"] = creator;
                    break;
                case "creation-date":
                    if (DateTimeOffset.TryParse(reader.ReadElementContentAsString(), System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal, out var created))
                        result.CreatedAt = created.ToUniversalTime();
                    break;
            }
        }
    }

    /// <summary>Liest Absätze und Tabellenzeilen. ODS: eine Einheit je Tabelle, ODP: je Folie, ODT: eine Einheit.</summary>
    private static List<string> ReadUnits(XmlReader reader, FileFormat format, CancellationToken ct)
    {
        var units = new List<string>();
        var current = new StringBuilder();
        var row = new List<string>();
        StringBuilder? cell = null;
        var paragraphDepth = 0;
        var total = 0;

        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (total > MaxChars) break;
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if ((format == FileFormat.Ods && reader.LocalName == "table" && reader.NamespaceURI == TableNs) ||
                        (format == FileFormat.Odp && reader.LocalName == "page" && reader.NamespaceURI == DrawNs))
                    {
                        if (current.Length > 0) units.Add(current.ToString());
                        current = new StringBuilder();
                        var name = reader.GetAttribute("name", TableNs) ?? reader.GetAttribute("name", DrawNs);
                        if (format == FileFormat.Ods && name is not null) current.Append("Tabellenblatt: ").AppendLine(name);
                    }
                    else if (reader.NamespaceURI == TableNs && reader.LocalName == "table-row")
                    {
                        row = [];
                    }
                    else if (reader.NamespaceURI == TableNs && reader.LocalName == "table-cell")
                    {
                        cell = new StringBuilder();
                        if (reader.IsEmptyElement)
                        {
                            AddCell(row, cell, reader);
                            cell = null;
                        }
                    }
                    else if (reader.NamespaceURI == TextNs)
                    {
                        var target = cell ?? current;
                        switch (reader.LocalName)
                        {
                            case "p" or "h":
                                if (!reader.IsEmptyElement) paragraphDepth++;
                                else if (cell is null) current.AppendLine();
                                break;
                            case "s": target.Append(' '); break;
                            case "tab": target.Append('\t'); break;
                            case "line-break": target.Append('\n'); break;
                        }
                    }
                    break;
                case XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA:
                    if (paragraphDepth > 0)
                    {
                        (cell ?? current).Append(reader.Value);
                        total += reader.Value.Length;
                    }
                    break;
                case XmlNodeType.EndElement:
                    if (reader.NamespaceURI == TextNs && reader.LocalName is "p" or "h")
                    {
                        paragraphDepth = Math.Max(0, paragraphDepth - 1);
                        if (cell is not null) cell.Append(' ');
                        else current.AppendLine();
                    }
                    else if (reader.NamespaceURI == TableNs && reader.LocalName == "table-cell" && cell is not null)
                    {
                        AddCell(row, cell, reader);
                        cell = null;
                    }
                    else if (reader.NamespaceURI == TableNs && reader.LocalName == "table-row")
                    {
                        while (row.Count > 0 && string.IsNullOrWhiteSpace(row[^1])) row.RemoveAt(row.Count - 1);
                        if (row.Count > 0) current.AppendLine(string.Join(" | ", row));
                    }
                    break;
            }
        }
        if (current.Length > 0) units.Add(current.ToString());
        return units;
    }

    private static void AddCell(List<string> row, StringBuilder cell, XmlReader reader)
    {
        var text = cell.ToString().Trim();
        var repeatAttribute = reader.NodeType == XmlNodeType.Element ? reader.GetAttribute("number-columns-repeated", TableNs) : null;
        var repeat = int.TryParse(repeatAttribute, out var r) ? Math.Clamp(r, 1, 50) : 1;
        if (text.Length == 0) repeat = 1; // leere, vielfach wiederholte Zellen nicht aufblähen
        for (var i = 0; i < repeat; i++) row.Add(text);
    }
}
