using System.Globalization;
using System.Text;
using Dms.Core.Domain;
using Dms.Core.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using A = DocumentFormat.OpenXml.Drawing;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Dms.Infrastructure.Extraction;

/// <summary>Extrahiert Text aus DOCX (mit Seitenumbrüchen), XLSX (je Tabellenblatt) und PPTX (je Folie inkl. Notizen).</summary>
public sealed class OpenXmlExtractor : IDocumentExtractor
{
    private const int MaxSpreadsheetChars = 2_000_000;
    private const int MaxRowsPerSheet = 50_000;

    public bool CanHandle(FileFormat format) => format is FileFormat.Docx or FileFormat.Xlsx or FileFormat.Pptx;

    public Task<ExtractionResult> ExtractAsync(string path, FileFormat format, CancellationToken ct)
    {
        var result = new ExtractionResult { Engine = "OpenXML SDK", EngineVersion = typeof(OpenXmlElement).Assembly.GetName().Version?.ToString(3) };
        try
        {
            switch (format)
            {
                case FileFormat.Docx: ExtractWord(path, result, ct); break;
                case FileFormat.Xlsx: ExtractSpreadsheet(path, result, ct); break;
                case FileFormat.Pptx: ExtractPresentation(path, result, ct); break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DocumentProcessingException and not FileNotFoundException and not UnauthorizedAccessException and not OutOfMemoryException)
        {
            throw new DocumentProcessingException($"Die Office-Datei ist beschädigt, verschlüsselt oder ungültig: {ex.Message}", DocumentProcessingException.Corrupt, ex);
        }
        return Task.FromResult(result);
    }

    private static void ReadProperties(OpenXmlPackage package, ExtractionResult result)
    {
        var props = package.PackageProperties;
        if (!string.IsNullOrWhiteSpace(props.Title)) result.Title = props.Title.Trim();
        if (!string.IsNullOrWhiteSpace(props.Creator)) result.Metadata["office_author"] = props.Creator.Trim();
        if (!string.IsNullOrWhiteSpace(props.Subject)) result.Metadata["office_subject"] = props.Subject.Trim();
        if (props.Created is { } created && created.Year > 1980) result.CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc));
    }

    private static void ExtractWord(string path, ExtractionResult result, CancellationToken ct)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        ReadProperties(doc, result);
        var body = doc.MainDocumentPart?.Document?.Body;
        var pages = new List<StringBuilder> { new() };
        if (body is not null)
        {
            foreach (var block in body.ChildElements)
            {
                ct.ThrowIfCancellationRequested();
                switch (block)
                {
                    case W.Paragraph paragraph:
                        AppendParagraph(paragraph, pages);
                        break;
                    case W.Table table:
                        foreach (var row in table.Descendants<W.TableRow>())
                        {
                            var cells = row.Elements<W.TableCell>().Select(c => string.Join(" ", c.Descendants<W.Paragraph>().Select(p => p.InnerText.Trim())).Trim());
                            pages[^1].AppendLine(string.Join(" | ", cells));
                        }
                        pages[^1].AppendLine();
                        break;
                    case W.SdtBlock sdt:
                        foreach (var paragraph in sdt.Descendants<W.Paragraph>()) AppendParagraph(paragraph, pages);
                        break;
                }
            }
        }

        // Kopf- und Fußzeilen enthalten oft Absender, Bankverbindung oder Steuernummer – einmalig an Seite 1 anhängen.
        var headerFooter = new StringBuilder();
        var parts = (doc.MainDocumentPart?.HeaderParts.Select(h => h.Header?.InnerText) ?? [])
            .Concat(doc.MainDocumentPart?.FooterParts.Select(f => f.Footer?.InnerText) ?? []);
        foreach (var text in parts.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct())
            headerFooter.AppendLine(text!.Trim());
        if (headerFooter.Length > 0) pages[0].AppendLine().AppendLine(headerFooter.ToString());

        var footnotes = doc.MainDocumentPart?.FootnotesPart?.Footnotes?.InnerText;
        if (!string.IsNullOrWhiteSpace(footnotes)) pages[^1].AppendLine().AppendLine(footnotes.Trim());

        var number = 1;
        foreach (var page in pages)
        {
            var text = TextNormalizer.CleanExtractedText(page.ToString());
            if (text.Length == 0 && pages.Count > 1) continue;
            result.Pages.Add(new ExtractedPage(number++, text, PageTextSource.Office));
        }
        result.HasRealPages = pages.Count > 1;
        if (!result.HasRealPages && result.Pages.Count == 1 && result.Pages[0].Text.Length > TextPaginator.DefaultSectionSize)
        {
            var sections = TextPaginator.Split(result.Pages[0].Text);
            result.Pages.Clear();
            for (var i = 0; i < sections.Count; i++) result.Pages.Add(new ExtractedPage(i + 1, sections[i], PageTextSource.Office));
        }
    }

    private static void AppendParagraph(W.Paragraph paragraph, List<StringBuilder> pages)
    {
        var builder = pages[^1];
        foreach (var element in paragraph.Descendants())
        {
            switch (element)
            {
                case W.Text t: builder.Append(t.Text); break;
                case W.TabChar: builder.Append('\t'); break;
                case W.Break br when br.Type?.Value == W.BreakValues.Page:
                    builder = new StringBuilder();
                    pages.Add(builder);
                    break;
                case W.Break: builder.Append('\n'); break;
                case W.LastRenderedPageBreak when builder.Length > 0:
                    builder = new StringBuilder();
                    pages.Add(builder);
                    break;
            }
        }
        builder.AppendLine();
    }

    private static void ExtractSpreadsheet(string path, ExtractionResult result, CancellationToken ct)
    {
        using var doc = SpreadsheetDocument.Open(path, false);
        ReadProperties(doc, result);
        var workbookPart = doc.WorkbookPart;
        if (workbookPart?.Workbook?.Sheets is null) return;
        var sharedStrings = workbookPart.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(s => s.InnerText).ToArray() ?? [];
        var totalChars = 0;
        var pageNumber = 1;
        foreach (var sheet in workbookPart.Workbook.Sheets.Elements<Sheet>())
        {
            ct.ThrowIfCancellationRequested();
            if (sheet.Id?.Value is not { } relId || workbookPart.GetPartById(relId) is not WorksheetPart worksheetPart) continue;
            var builder = new StringBuilder();
            builder.Append("Tabellenblatt: ").AppendLine(sheet.Name?.Value);
            var rows = 0;
            foreach (var row in worksheetPart.Worksheet?.Descendants<Row>() ?? [])
            {
                if (++rows > MaxRowsPerSheet || totalChars + builder.Length > MaxSpreadsheetChars)
                {
                    result.Notes.Add($"Tabellenblatt '{sheet.Name?.Value}' wurde gekürzt.");
                    break;
                }
                var values = row.Elements<Cell>().Select(c => CellText(c, sharedStrings)).ToList();
                while (values.Count > 0 && string.IsNullOrWhiteSpace(values[^1])) values.RemoveAt(values.Count - 1);
                if (values.Count == 0) continue;
                builder.AppendLine(string.Join(" | ", values));
            }
            var text = TextNormalizer.CleanExtractedText(builder.ToString());
            totalChars += text.Length;
            result.Pages.Add(new ExtractedPage(pageNumber++, text, PageTextSource.Office));
        }
    }

    private static string CellText(Cell cell, string[] sharedStrings)
    {
        var raw = cell.CellValue?.Text ?? cell.InlineString?.InnerText ?? string.Empty;
        if (cell.DataType?.Value == CellValues.SharedString && int.TryParse(raw, out var index) && index >= 0 && index < sharedStrings.Length)
            return sharedStrings[index];
        if (cell.DataType?.Value == CellValues.Boolean) return raw == "1" ? "WAHR" : "FALSCH";
        if ((cell.DataType is null || cell.DataType.Value == CellValues.Number) &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return number.ToString("0.##", CultureInfo.GetCultureInfo("de-DE"));
        return raw;
    }

    private static void ExtractPresentation(string path, ExtractionResult result, CancellationToken ct)
    {
        using var doc = PresentationDocument.Open(path, false);
        ReadProperties(doc, result);
        var presentationPart = doc.PresentationPart;
        var slideIds = presentationPart?.Presentation?.SlideIdList?.Elements<DocumentFormat.OpenXml.Presentation.SlideId>() ?? [];
        var number = 1;
        foreach (var slideId in slideIds)
        {
            ct.ThrowIfCancellationRequested();
            if (slideId.RelationshipId?.Value is not { } relId || presentationPart!.GetPartById(relId) is not SlidePart slidePart) continue;
            var builder = new StringBuilder();
            foreach (var paragraph in slidePart.Slide?.Descendants<A.Paragraph>() ?? [])
            {
                var line = string.Concat(paragraph.Descendants<A.Text>().Select(t => t.Text));
                if (!string.IsNullOrWhiteSpace(line)) builder.AppendLine(line);
            }
            var notes = slidePart.NotesSlidePart?.NotesSlide?.Descendants<A.Text>().Select(t => t.Text);
            if (notes is not null)
            {
                var notesText = string.Join(" ", notes).Trim();
                if (notesText.Length > 0) builder.AppendLine().Append("Notizen: ").AppendLine(notesText);
            }
            result.Pages.Add(new ExtractedPage(number++, TextNormalizer.CleanExtractedText(builder.ToString()), PageTextSource.Office));
        }
    }
}
