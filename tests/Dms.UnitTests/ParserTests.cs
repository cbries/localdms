using Dms.Core.Domain;
using Dms.Core.Text;

namespace Dms.UnitTests;

public class GermanDateParserTests
{
    [Theory]
    [InlineData("12.03.2024", 2024, 3, 12)]
    [InlineData("1.2.24", 2024, 2, 1)]
    [InlineData("2023-11-05", 2023, 11, 5)]
    [InlineData("5. März 2022", 2022, 3, 5)]
    [InlineData("31.12.49", 2049, 12, 31)]
    [InlineData("01.01.50", 1950, 1, 1)]
    public void ParsesGermanFormats(string input, int y, int m, int d)
    {
        Assert.True(GermanDateParser.TryParse(input, out var date));
        Assert.Equal(new DateOnly(y, m, d), date);
    }

    [Theory]
    [InlineData("31.02.2024")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("irgendwann")]
    public void RejectsInvalidDates(string input) => Assert.False(GermanDateParser.TryParse(input, out _));

    [Fact]
    public void FindsInvoiceDateBeforeOrderDateAndIgnoresDueDate()
    {
        var text = "Bestelldatum: 01.03.2024\nRechnungsdatum: 05.03.2024 Fälligkeitsdatum: 19.03.2024";
        var (date, kind, ambiguous) = GermanDateParser.FindInvoiceDate(text);
        Assert.Equal(new DateOnly(2024, 3, 5), date);
        Assert.Equal("Rechnungsdatum", kind);
        Assert.False(ambiguous);
    }

    [Fact]
    public void InvoiceDateOnNextLineIsFound()
    {
        var (date, _, _) = GermanDateParser.FindInvoiceDate("Rechnungsdatum\n07.08.2023\nSumme");
        Assert.Equal(new DateOnly(2023, 8, 7), date);
    }

    [Fact]
    public void ConflictingInvoiceDatesAreAmbiguous()
    {
        var (date, _, ambiguous) = GermanDateParser.FindInvoiceDate("Rechnungsdatum 01.01.2024\nRechnungsdatum 02.02.2024");
        Assert.Null(date);
        Assert.True(ambiguous);
    }

    [Fact]
    public void FindsDatesWithPositions()
    {
        var matches = GermanDateParser.FindDates("vom 12.03.2024 bis 2024-04-30").ToList();
        Assert.Equal(2, matches.Count);
        Assert.Equal(4, matches[0].Index);
    }

    [Fact]
    public void FindsYear() => Assert.Equal(2023, GermanDateParser.FindYear("Rechnungen aus 2023 bitte"));
}

public class AmountParserTests
{
    [Theory]
    [InlineData("1.234,56", 1234.56)]
    [InlineData("1,234.56", 1234.56)]
    [InlineData("12,50 €", 12.50)]
    [InlineData("EUR 99.90", 99.90)]
    [InlineData("1.500", 1500)]
    [InlineData("-45,00", -45.00)]
    [InlineData("150,-", 150)]
    public void ParsesAmounts(string input, double expected)
    {
        Assert.True(AmountParser.TryParse(input, out var amount));
        Assert.Equal((decimal)expected, amount);
    }

    [Fact]
    public void FindsAmountsWithCurrency()
    {
        var amounts = AmountParser.FindAmounts("Gesamtbetrag: 1.190,00 € inkl. 190,00 EUR MwSt").ToList();
        Assert.Contains(amounts, a => a.Value == 1190.00m && a.Currency == "EUR");
        Assert.Contains(amounts, a => a.Value == 190.00m);
    }
}

public class IdentifierExtractorTests
{
    [Theory]
    [InlineData("DE89370400440532013000", true)]
    [InlineData("DE89 3704 0044 0532 0130 00", true)]
    [InlineData("DE89370400440532013001", false)]
    [InlineData("GB82WEST12345698765432", true)]
    public void ValidatesIbanChecksum(string iban, bool valid) => Assert.Equal(valid, IdentifierExtractor.IsValidIban(iban));

    [Fact]
    public void ExtractsLabelledNumbersIbanAndAmounts()
    {
        var text = "Rechnungsnummer: RE-2024-0815\nKundennummer 4711-0815\nIBAN DE89 3704 0044 0532 0130 00\nGesamt 238,00 €\nDatum 12.03.2024";
        var ids = IdentifierExtractor.Extract([new PageText(1, text)]);
        Assert.Contains(ids, i => i.Kind == IdentifierKind.InvoiceNumber && i.NormalizedValue == "RE20240815");
        Assert.Contains(ids, i => i.Kind == IdentifierKind.CustomerNumber && i.NormalizedValue == "47110815");
        Assert.Contains(ids, i => i.Kind == IdentifierKind.Iban && i.NormalizedValue == "DE89370400440532013000");
        Assert.Contains(ids, i => i.Kind == IdentifierKind.Amount && i.NormalizedValue == "238.00");
        Assert.Contains(ids, i => i.Kind == IdentifierKind.Date && i.NormalizedValue == "2024-03-12");
    }

    [Fact]
    public void InvalidIbanIsIgnored()
    {
        var ids = IdentifierExtractor.Extract([new PageText(1, "IBAN DE89 3704 0044 0532 0130 01")]);
        Assert.DoesNotContain(ids, i => i.Kind == IdentifierKind.Iban);
    }

    [Theory]
    [InlineData("IBAN DEO2 1203 0000 0000 2020 51", "DE02120300000000202051")] // O statt 0 in der Prüfziffer
    [InlineData("IBAN DE02 12O3 0000 0000 2020 5I", "DE02120300000000202051")] // Kontoteil (DE: nur Ziffern)
    [InlineData("IBAN GB8Z WEST 1234 5698 7654 32", "GB82WEST12345698765432")] // Buchstaben im britischen Kontoteil bleiben
    [InlineData("SOLL DE89 3704 0044 0532 0130 00", "DE89370400440532013000")] // vorangestelltes Wort verdeckt die IBAN nicht
    public void TypicalOcrMisreadsInIbansAreCorrected(string text, string expected)
    {
        var iban = Assert.Single(IdentifierExtractor.Extract([new PageText(1, text)]), i => i.Kind == IdentifierKind.Iban);
        Assert.Equal(expected, iban.NormalizedValue);
        Assert.Equal(IdentifierExtractor.FormatIban(expected), iban.Value);
    }

    [Theory]
    [InlineData("IBAN DEO2 1203 0000 0000 2020 52")] // Prüfsumme stimmt auch nach der Korrektur nicht
    [InlineData("IBAN DEO2 12O3 0000 0000 2O20 51")] // mehr als zwei Korrekturen wären Raten
    [InlineData("IBAN GB82 WEST 1234 5698 7654 3Z")] // Kontoteil mit Buchstaben wird nicht korrigiert
    public void IbanCorrectionsNeverInventValues(string text) =>
        Assert.DoesNotContain(IdentifierExtractor.Extract([new PageText(1, text)]), i => i.Kind == IdentifierKind.Iban);

    [Theory]
    [InlineData("RE-2024-0815", true)]
    [InlineData("Heizung", false)]
    public void LooksLikeIdentifier(string term, bool expected) => Assert.Equal(expected, IdentifierExtractor.LooksLikeIdentifier(term));
}
