using Dms.Core.Domain;

namespace Dms.Core.Text;

public sealed record TextQualityResult(TextQuality Quality, int AlphaNumeric, int Words, double GarbageRatio, double DictionaryRatio, double CasingAnomalyRatio = 0)
{
    public bool IsUsable => Quality >= TextQuality.Fair;
}

/// <summary>
/// Bewertet, ob eingebetteter Text einer PDF-Seite brauchbar ist oder ob OCR nötig ist.
/// Berücksichtigt Menge, Anteil sinnvoller Zeichen und typischen "Zeichensalat" defekter Schriftkodierungen.
/// </summary>
/// <remarks>
/// Neben Ersatzzeichen und Private-Use-Glyphen gibt es Textebenen, die aus lauter normalen Buchstaben bestehen und trotzdem
/// unlesbar sind: Manche Kontoauszüge und Abrechnungen betten Schriften ohne korrekte Unicode-Zuordnung ein, sodass jeder
/// Buchstabe durch einen anderen ersetzt wird („hontoauszug vom 2VK04K2023“). Verräterisch ist dabei, dass Satzzeichen auf
/// Großbuchstaben abgebildet werden – Wörter enden dann massenhaft auf Klein- gefolgt von Großbuchstabe („istK“, „befreitI“),
/// was in echtem Text praktisch nie vorkommt (Ausnahme „GmbH“). Damit ein einzelnes, oft wiederholtes Kürzel wie „EStG“ in
/// einer Steuerberechnung keinen Fehlalarm auslöst, müssen die Auffälligkeiten außerdem auf viele verschiedene Wortformen
/// verteilt sein – bei einer Buchstabenvertauschung ist das zwangsläufig der Fall.
/// </remarks>
public static class TextQualityAnalyzer
{
    public const int MinimumAlphaNumeric = 40;
    /// <summary>Ab diesem Anteil auffällig endender Wörter gilt die Seite als Zeichensalat; echte Dokumente liegen unter 1 %.</summary>
    public const double CasingAnomalyThreshold = 0.08;
    /// <summary>So viele verschiedene auffällig endende Wortformen müssen vorkommen; ein wiederholtes Kürzel („EStG“) reicht nicht.</summary>
    public const int MinimumDistinctCasingAnomalies = 5;
    private const int MinimumWordsForCasingCheck = 20;

    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "der", "die", "das", "und", "in", "zu", "den", "von", "mit", "für", "ist", "auf", "dem", "des", "nicht", "sie", "ein", "eine", "als",
        "auch", "es", "an", "werden", "aus", "er", "hat", "dass", "bei", "oder", "wir", "ihr", "ihre", "nach", "sehr", "vom", "zum", "zur", "bis",
        "rechnung", "datum", "betrag", "summe", "euro", "eur", "nr", "kunde", "seite", "herr", "frau", "straße", "str", "gmbh", "mwst", "ust",
        "the", "and", "of", "to", "for", "is", "on", "with", "by", "from", "at", "this", "that", "invoice", "date", "total", "page", "your",
    };

    public static TextQualityResult Analyze(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(TextQuality.Empty, 0, 0, 0, 0);

        int alnum = 0, garbage = 0, visible = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            visible++;
            if (char.IsLetterOrDigit(c)) alnum++;
            else if (c == '\uFFFD' || char.IsSurrogate(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.PrivateUse
                     or System.Globalization.UnicodeCategory.OtherNotAssigned or System.Globalization.UnicodeCategory.Control)
                garbage++;
        }

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var letterWords = 0;
        var knownWords = 0;
        var casingAnomalies = 0;
        var distinctCasingAnomalies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in words)
        {
            var w = raw.Trim('.', ',', ';', ':', '!', '?', '(', ')', '"', '\'', '«', '»', '„', '“');
            if (w.Length < 2) continue;
            if (w.All(char.IsLetter))
            {
                letterWords++;
                if (CommonWords.Contains(w)) knownWords++;
                if (EndsWithCasingAnomaly(w))
                {
                    casingAnomalies++;
                    distinctCasingAnomalies.Add(w);
                }
            }
        }

        var garbageRatio = visible == 0 ? 0 : (double)garbage / visible;
        var dictionaryRatio = letterWords == 0 ? 0 : (double)knownWords / letterWords;
        var casingAnomalyRatio = letterWords == 0 ? 0 : (double)casingAnomalies / letterWords;
        var garbledCasing = letterWords >= MinimumWordsForCasingCheck
                            && casingAnomalyRatio > CasingAnomalyThreshold
                            && distinctCasingAnomalies.Count >= MinimumDistinctCasingAnomalies;
        var quality = alnum switch
        {
            0 => TextQuality.Empty,
            < MinimumAlphaNumeric => TextQuality.Poor,
            _ when garbageRatio > 0.15 => TextQuality.Poor,
            _ when letterWords >= 20 && dictionaryRatio < 0.01 && garbageRatio > 0.02 => TextQuality.Poor,
            _ when garbledCasing => TextQuality.Poor,
            < 200 => TextQuality.Fair,
            _ => TextQuality.Good,
        };
        return new(quality, alnum, words.Length, garbageRatio, dictionaryRatio, casingAnomalyRatio);
    }

    /// <summary>Wort endet auf Klein- gefolgt von Großbuchstabe („istK“), aber nicht auf die reguläre Rechtsform „GmbH“/„mbH“.</summary>
    private static bool EndsWithCasingAnomaly(string word)
    {
        if (word.Length < 3) return false;
        var last = word[^1];
        var beforeLast = word[^2];
        if (!char.IsUpper(last) || !char.IsLower(beforeLast)) return false;
        return !word.EndsWith("mbH", StringComparison.Ordinal);
    }
}
