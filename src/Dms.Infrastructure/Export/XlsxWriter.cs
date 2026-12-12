using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace Dms.Infrastructure.Export;

/// <summary>Betrag mit Währungsformat in XLSX-Exporten.</summary>
public readonly record struct Money(decimal Value);

/// <summary>Schlanker XLSX-Schreiber (OpenXML SDK) für tabellarische Exporte: fette Kopfzeile, Autofilter, fixierte erste Zeile, Datums- und Betragsformate.</summary>
public static class XlsxWriter
{
    public sealed record SheetData(string Name, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<object?>> Rows, IReadOnlyList<double>? Widths = null);

    private const uint StyleHeader = 1;
    private const uint StyleDate = 2;
    private const uint StyleMoney = 3;
    private const uint StyleWrap = 4;

    public static byte[] Write(IReadOnlyList<SheetData> sheets)
    {
        using var memory = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(memory, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();
            var stylesPart = workbookPart.AddNewPart<WorkbookStylesPart>();
            stylesPart.Stylesheet = BuildStylesheet();
            var sheetsElement = workbookPart.Workbook.AppendChild(new Sheets());
            uint sheetId = 1;
            foreach (var sheet in sheets)
            {
                var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
                var data = new DocumentFormat.OpenXml.Spreadsheet.SheetData();
                data.Append(BuildRow(1, sheet.Headers.Cast<object?>().ToList(), header: true));
                uint rowIndex = 2;
                foreach (var row in sheet.Rows) data.Append(BuildRow(rowIndex++, row, header: false));

                var worksheet = new Worksheet();
                worksheet.Append(new SheetViews(new SheetView(new Pane
                {
                    VerticalSplit = 1, TopLeftCell = "A2", ActivePane = PaneValues.BottomLeft, State = PaneStateValues.Frozen,
                })
                { WorkbookViewId = 0 }));
                var columns = new Columns();
                for (var i = 0; i < sheet.Headers.Count; i++)
                {
                    var width = sheet.Widths is not null && i < sheet.Widths.Count ? sheet.Widths[i] : Math.Clamp(sheet.Headers[i].Length + 4, 10, 40);
                    columns.Append(new Column { Min = (uint)(i + 1), Max = (uint)(i + 1), Width = width, CustomWidth = true });
                }
                worksheet.Append(columns);
                worksheet.Append(data);
                if (sheet.Headers.Count > 0)
                    worksheet.Append(new AutoFilter { Reference = $"A1:{ColumnName(sheet.Headers.Count - 1)}{Math.Max(1, sheet.Rows.Count + 1)}" });
                worksheetPart.Worksheet = worksheet;
                sheetsElement.Append(new Sheet { Id = workbookPart.GetIdOfPart(worksheetPart), SheetId = sheetId++, Name = SafeSheetName(sheet.Name) });
            }
            workbookPart.Workbook.Save();
        }
        return memory.ToArray();
    }

    private static Row BuildRow(uint index, IReadOnlyList<object?> values, bool header)
    {
        var row = new Row { RowIndex = index };
        for (var i = 0; i < values.Count; i++)
        {
            var reference = ColumnName(i) + index;
            var cell = values[i] switch
            {
                null => new Cell { CellReference = reference },
                Money m => Number(reference, (double)m.Value, StyleMoney),
                decimal d => Number(reference, (double)d, 0),
                double d => Number(reference, d, 0),
                int n => Number(reference, n, 0),
                long n => Number(reference, n, 0),
                DateOnly date => Number(reference, date.ToDateTime(TimeOnly.MinValue).ToOADate(), StyleDate),
                DateTimeOffset dto => Number(reference, dto.LocalDateTime.Date.ToOADate(), StyleDate),
                _ => Text(reference, Sanitize(values[i]!.ToString() ?? string.Empty), header ? StyleHeader : (values[i]!.ToString()!.Contains('\n') ? StyleWrap : 0)),
            };
            if (header) cell.StyleIndex = StyleHeader;
            row.Append(cell);
        }
        return row;
    }

    private static Cell Number(string reference, double value, uint style) => new()
    {
        CellReference = reference, DataType = CellValues.Number, CellValue = new CellValue(value), StyleIndex = style == 0 ? null : style,
    };

    private static Cell Text(string reference, string value, uint style) => new(new InlineString(new Text(value) { Space = SpaceProcessingModeValues.Preserve }))
    {
        CellReference = reference, DataType = CellValues.InlineString, StyleIndex = style == 0 ? null : style,
    };

    /// <summary>Entfernt in XML unzulässige Steuerzeichen und verhindert Formel-Injection beim Öffnen in Tabellenkalkulationen.</summary>
    internal static string Sanitize(string value)
    {
        var cleaned = new string(value.Where(c => c is '\t' or '\n' or '\r' || !char.IsControl(c)).ToArray());
        if (cleaned.Length > 32000) cleaned = cleaned[..32000];
        return cleaned.Length > 0 && cleaned[0] is '=' or '+' or '-' or '@' && !decimal.TryParse(cleaned, out _) ? "'" + cleaned : cleaned;
    }

    internal static string ColumnName(int index)
    {
        var name = string.Empty;
        index++;
        while (index > 0)
        {
            var rem = (index - 1) % 26;
            name = (char)('A' + rem) + name;
            index = (index - 1) / 26;
        }
        return name;
    }

    private static string SafeSheetName(string name)
    {
        var cleaned = new string(name.Where(c => c is not ('[' or ']' or ':' or '*' or '?' or '/' or '\\')).ToArray());
        return cleaned.Length == 0 ? "Tabelle" : cleaned[..Math.Min(31, cleaned.Length)];
    }

    private static Stylesheet BuildStylesheet() => new(
        new NumberingFormats(
            new NumberingFormat { NumberFormatId = 164, FormatCode = "dd.mm.yyyy" },
            new NumberingFormat { NumberFormatId = 165, FormatCode = "#,##0.00" })
        { Count = 2 },
        new Fonts(
            new Font(new FontSize { Val = 11 }, new FontName { Val = "Calibri" }),
            new Font(new Bold(), new FontSize { Val = 11 }, new FontName { Val = "Calibri" }))
        { Count = 2 },
        new Fills(
            new Fill(new PatternFill { PatternType = PatternValues.None }),
            new Fill(new PatternFill { PatternType = PatternValues.Gray125 }),
            new Fill(new PatternFill(new ForegroundColor { Rgb = "FFE2E8F0" }) { PatternType = PatternValues.Solid }))
        { Count = 3 },
        new Borders(new Border(new LeftBorder(), new RightBorder(), new TopBorder(), new BottomBorder(), new DiagonalBorder())) { Count = 1 },
        new CellFormats(
            new CellFormat { FontId = 0, FillId = 0, BorderId = 0 },
            new CellFormat { FontId = 1, FillId = 2, BorderId = 0, ApplyFont = true, ApplyFill = true },
            new CellFormat { NumberFormatId = 164, FontId = 0, FillId = 0, BorderId = 0, ApplyNumberFormat = true },
            new CellFormat { NumberFormatId = 165, FontId = 0, FillId = 0, BorderId = 0, ApplyNumberFormat = true },
            new CellFormat(new Alignment { WrapText = true, Vertical = VerticalAlignmentValues.Top }) { FontId = 0, FillId = 0, BorderId = 0, ApplyAlignment = true })
        { Count = 5 });
}
