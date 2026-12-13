using System.Globalization;
using System.Text;

namespace Dms.Infrastructure.Ocr;

public sealed record OcrPageText(int PageNumber, string Text, double? Confidence, int Words);

/// <summary>Wandelt die TSV-Ausgabe von Tesseract in Seitentext (Absätze/Zeilen) und eine mittlere Wortkonfidenz um.</summary>
public static class TesseractTsv
{
    public static IReadOnlyList<OcrPageText> Parse(string tsv, int pageOffset = 0)
    {
        var pages = new SortedDictionary<int, PageBuilder>();
        foreach (var rawLine in tsv.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("level", StringComparison.Ordinal)) continue;
            var cols = line.Split('\t');
            if (cols.Length < 12 || cols[0] != "5") continue;
            var text = cols[11].Trim();
            if (text.Length == 0) continue;
            if (!int.TryParse(cols[1], out var page)) continue;
            int.TryParse(cols[2], out var block);
            int.TryParse(cols[3], out var paragraph);
            int.TryParse(cols[4], out var lineNo);
            var confidence = double.TryParse(cols[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedConfidence)
                ? parsedConfidence
                : -1;
            if (!pages.TryGetValue(page, out var builder)) pages[page] = builder = new PageBuilder();
            builder.Add(block, paragraph, lineNo, text, confidence);
        }
        return pages.Select(p => p.Value.Build(p.Key + pageOffset)).ToList();
    }

    private sealed class PageBuilder
    {
        private readonly StringBuilder _text = new();
        private (int Block, int Paragraph, int Line)? _last;
        private double _weightedConfidence;
        private int _weight;
        private int _words;

        public void Add(int block, int paragraph, int line, string word, double confidence)
        {
            if (_last is { } last)
            {
                if (last.Block != block || last.Paragraph != paragraph) _text.Append("\n\n");
                else if (last.Line != line) _text.Append('\n');
                else _text.Append(' ');
            }
            _text.Append(word);
            _last = (block, paragraph, line);
            _words++;
            if (confidence >= 0)
            {
                _weightedConfidence += confidence * word.Length;
                _weight += word.Length;
            }
        }

        public OcrPageText Build(int pageNumber) =>
            new(pageNumber, _text.ToString(), _weight > 0 ? Math.Round(_weightedConfidence / _weight, 1) : null, _words);
    }
}
