using System.Text.RegularExpressions;
using Dms.Core.Domain;
using Dms.Core.Text;

namespace Dms.Core.Ai;

public enum AnalyticsKind { None = 0, Sum = 1, Count = 2 }

public sealed record AnalyticsIntent(
    AnalyticsKind Kind,
    int? Year,
    IReadOnlyList<string> CategoryKeys,
    IReadOnlyList<string> DocumentTypeKeys,
    IReadOnlyList<string> TaxCategoryKeys,
    bool TaxRelevantOnly,
    IReadOnlyList<string> Keywords)
{
    public bool HasFilter => CategoryKeys.Count > 0 || DocumentTypeKeys.Count > 0 || TaxCategoryKeys.Count > 0 || TaxRelevantOnly || Keywords.Count > 0;
}

/// <summary>
/// Erkennt Auswertungsfragen ("Wie viel habe ich 2024 für Handwerker ausgegeben?"), damit Summen und Anzahlen
/// deterministisch per SQL berechnet und nicht vom Sprachmodell geschätzt werden.
/// </summary>
public static partial class AnalyticsQuestionParser
{
    private static readonly (string Stem, string? Category, string? DocType, string? TaxCategory)[] Synonyms =
    [
        ("handwerk", null, "handwerkerrechnung", "handwerkerleistungen"),
        ("reparatur", null, "handwerkerrechnung", "handwerkerleistungen"),
        ("renovier", null, "handwerkerrechnung", "handwerkerleistungen"),
        ("sanier", null, "handwerkerrechnung", "handwerkerleistungen"),
        ("heizung", null, null, "handwerkerleistungen"),
        ("haushaltsnah", null, null, "haushaltsnahe-dienstleistungen"),
        ("reinigung", null, null, "haushaltsnahe-dienstleistungen"),
        ("garten", null, null, "haushaltsnahe-dienstleistungen"),
        ("versicherung", "versicherungen", "versicherungspolice", null),
        ("strom", "energie-und-versorgung", null, null),
        ("energie", "energie-und-versorgung", null, null),
        ("gas", "energie-und-versorgung", null, null),
        ("wasser", "energie-und-versorgung", null, null),
        ("nebenkosten", "wohnen", "nebenkostenabrechnung", "nebenkosten"),
        ("miete", "wohnen", "mietvertrag", null),
        ("internet", "telekommunikation", null, null),
        ("handy", "telekommunikation", null, null),
        ("telefon", "telekommunikation", null, null),
        ("mobilfunk", "telekommunikation", null, null),
        ("auto", "fahrzeuge", null, null),
        ("kfz", "fahrzeuge", null, null),
        ("fahrzeug", "fahrzeuge", null, null),
        ("arzt", "gesundheit", "medizinisches-dokument", "medizinische-ausgaben"),
        ("apotheke", "gesundheit", null, "medizinische-ausgaben"),
        ("medizin", "gesundheit", "medizinisches-dokument", "medizinische-ausgaben"),
        ("zahnarzt", "gesundheit", null, "medizinische-ausgaben"),
        ("spende", null, null, "spenden"),
        ("kita", "kinder", null, "kinderbetreuung"),
        ("kindergarten", "kinder", null, "kinderbetreuung"),
        ("kinderbetreuung", "kinder", null, "kinderbetreuung"),
        ("fortbildung", "bildung", null, "fortbildungskosten"),
        ("weiterbildung", "bildung", null, "fortbildungskosten"),
        ("arbeitsmittel", null, null, "arbeitsmittel"),
        ("werbungskosten", null, null, "werbungskosten"),
        ("gehalt", "arbeit-und-gehalt", "gehaltsabrechnung", null),
        ("lohn", "arbeit-und-gehalt", "gehaltsabrechnung", null),
        ("reise", "reisen", null, null),
        ("urlaub", "reisen", null, null),
        ("kredit", "bank", null, "immobilienfinanzierung"),
        ("darlehen", "bank", null, "immobilienfinanzierung"),
        ("rechnung", null, "rechnung", null),
        ("kaufbeleg", null, "kaufbeleg", null),
        ("quittung", "quittungen", "kaufbeleg", null),
        ("gutschrift", null, "gutschrift", null),
    ];

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "wie", "viel", "viele", "wieviel", "wieviele", "habe", "hab", "ich", "wir", "haben", "hat", "im", "in", "jahr", "jahre", "für", "fuer", "an", "den", "die",
        "der", "das", "dem", "des", "ein", "eine", "einen", "insgesamt", "gesamt", "summe", "ausgegeben", "bezahlt", "gezahlt", "kosten", "gekostet", "betrag", "beträge",
        "anzahl", "gab", "es", "gibt", "dokumente", "belege", "von", "vom", "zu", "zum", "zur", "mir", "mein", "meine", "meinen", "alle", "allen", "letztes",
        "letzten", "dieses", "diesem", "vorjahr", "und", "oder", "was", "welche", "welcher", "welches", "waren", "war", "sind", "ist", "euro", "eur", "steuer",
        "steuerlich", "steuerrelevant", "steuerrelevanten", "relevante", "relevanten", "ausgaben", "bisher", "seit", "bis", "mit", "auf", "bei", "aus", "nach",
        "hatte", "hatten", "hast", "hätte", "habt", "gekauft", "bekommen", "erhalten", "bestellt", "überwiesen", "ueberwiesen", "hoch", "gesamtbetrag",
        "jahres", "jahr", "monat", "monate", "uns", "unser", "unsere", "dafür", "dafuer", "davon", "etwa", "ungefähr", "ungefaehr", "zusammen", "kostet",
    };

    public static AnalyticsIntent Parse(string question, DateOnly today)
    {
        var text = question.ToLowerInvariant();
        // "Wie viel" allein ist mehrdeutig ("Wie viel Strom habe ich verbraucht?") – eine Summe wird nur bei Ausgaben-Kontext gebildet.
        var sum = SumPattern().IsMatch(text) && SpendPattern().IsMatch(text);
        var kind = sum ? AnalyticsKind.Sum : CountPattern().IsMatch(text) ? AnalyticsKind.Count : AnalyticsKind.None;

        int? year = GermanDateParser.FindYear(question);
        if (year is null && LastYear().IsMatch(text)) year = today.Year - 1;
        if (year is null && ThisYear().IsMatch(text)) year = today.Year;

        var categories = new List<string>();
        var types = new List<string>();
        var taxes = new List<string>();
        var keywords = new List<string>();
        foreach (var word in WordPattern().Matches(text).Select(m => m.Value))
        {
            var folded = TextNormalizer.FoldGerman(word);
            var matched = false;
            foreach (var (stem, category, docType, tax) in Synonyms)
            {
                if (!Matches(folded, TextNormalizer.FoldGerman(stem))) continue;
                matched = true;
                if (category is not null && !categories.Contains(category)) categories.Add(category);
                if (docType is not null && !types.Contains(docType)) types.Add(docType);
                if (tax is not null && !taxes.Contains(tax)) taxes.Add(tax);
                break;
            }
            if (!matched && !StopWords.Contains(word) && word.Length >= 3 && !word.All(char.IsDigit)) keywords.Add(word);
        }
        var taxOnly = TaxPattern().IsMatch(text);
        return new AnalyticsIntent(kind, year, categories, types, taxes, taxOnly, keywords);
    }

    private static readonly string[] CompoundSuffixes = ["rechnung", "rechnungen", "kosten", "vertrag", "vertraege", "versicherung", "abrechnung", "anbieter", "tarif"];

    /// <summary>Lange Wortstämme dürfen auch innerhalb von Komposita stehen; kurze nur am Wortanfang mit bekannter Endung.</summary>
    private static bool Matches(string word, string stem)
    {
        if (stem.Length >= 5) return word.StartsWith(stem, StringComparison.Ordinal) || (word.Length > stem.Length + 3 && word.Contains(stem, StringComparison.Ordinal));
        if (!word.StartsWith(stem, StringComparison.Ordinal)) return false;
        var rest = word[stem.Length..];
        return rest.Length <= 2 || CompoundSuffixes.Any(s => rest == s || rest == "s" + s);
    }

    [GeneratedRegex(@"\b(wie\s*viel(?!e)|wieviel(?!e)|wie\s+hoch|summe|insgesamt|gesamtbetrag|ausgegeben|bezahlt|gezahlt|gekostet|kosten\s+gesamt)\b")]
    private static partial Regex SumPattern();
    [GeneratedRegex(@"(\b(ausgegeben|bezahlt|gezahlt|gekostet|überwiesen|ueberwiesen|summe|insgesamt|gesamt\w*|ausgaben|kosten|euro|eur)\b|€)")]
    private static partial Regex SpendPattern();
    [GeneratedRegex(@"\b(wie\s*viele|wieviele|anzahl|wie\s+oft)\b")]
    private static partial Regex CountPattern();
    [GeneratedRegex(@"\b(letzt\w*\s+jahr|vorjahr|vergangene\w*\s+jahr)\b")]
    private static partial Regex LastYear();
    [GeneratedRegex(@"\b(dies\w*\s+jahr|aktuell\w*\s+jahr|laufend\w*\s+jahr)\b")]
    private static partial Regex ThisYear();
    [GeneratedRegex(@"\bsteuer(lich|relevant|erklärung|erklaerung)")]
    private static partial Regex TaxPattern();
    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();
}
