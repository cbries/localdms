using Dms.Core.Domain;
using Dms.Core.Text;

namespace Dms.UnitTests;

public class TextNormalizerTests
{
    [Fact]
    public void CleanExtractedText_RemovesSoftHyphensAndJoinsHyphenatedWords()
    {
        var text = "Die Hei-\nzungs\u00ADwartung\r\n\n\n\nwurde   durchgeführt.\0";
        Assert.Equal("Die Heizungswartung\n\nwurde durchgeführt.", TextNormalizer.CleanExtractedText(text));
    }

    [Theory]
    [InlineData("Stadtwerke Musterstadt GmbH", "stadtwerkemusterstadt")]
    [InlineData("Müller & Söhne KG", "muellersoehne")]
    public void NameKey_FoldsUmlautsAndRemovesLegalForms(string input, string expected) =>
        Assert.Equal(expected, TextNormalizer.NameKey(input));

    [Fact]
    public void SafeFileName_ReplacesDangerousCharacters() =>
        Assert.Equal("a_b_c_ d", TextNormalizer.SafeFileName("a/b\\c: d"));
}

public class TextQualityTests
{
    [Fact]
    public void EmptyText_IsEmpty() => Assert.Equal(TextQuality.Empty, TextQualityAnalyzer.Analyze("   ").Quality);

    [Fact]
    public void ShortText_IsPoor() => Assert.Equal(TextQuality.Poor, TextQualityAnalyzer.Analyze("Seite 1").Quality);

    [Fact]
    public void RegularGermanText_IsGood()
    {
        var text = string.Join(' ', Enumerable.Repeat("Sehr geehrte Damen und Herren, anbei erhalten Sie die Rechnung für die Wartung der Heizung.", 4));
        var result = TextQualityAnalyzer.Analyze(text);
        Assert.Equal(TextQuality.Good, result.Quality);
        Assert.True(result.IsUsable);
    }

    [Fact]
    public void BrokenFontEncoding_IsPoor()
    {
        var garbage = string.Concat(Enumerable.Repeat("\uE001\uE002\uE003 \uE004\uE005 abc ", 30));
        Assert.Equal(TextQuality.Poor, TextQualityAnalyzer.Analyze(garbage).Quality);
    }

    [Fact]
    public void SubstitutionCipherTextLayer_IsPoor()
    {
        // Kontoauszug mit defekter ToUnicode-Zuordnung: Satzzeichen werden zu Großbuchstaben, Ziffern zu Buchstaben.
        var garbled = string.Concat(Enumerable.Repeat(
            "hontoauszug vom 2VK04K2023 bis 3NK0RK2023 hontoinhaberW arK Christian oies istK befreitI pbmA iastschrift lankverbindung " +
            "aeutsche _ank mitgeteiltK hartennummerW 4VVV ufer OMOP _etrag in bro hontostand neuW ", 6));
        var result = TextQualityAnalyzer.Analyze(garbled);
        Assert.Equal(TextQuality.Poor, result.Quality);
        Assert.True(result.CasingAnomalyRatio > TextQualityAnalyzer.CasingAnomalyThreshold);
    }

    [Fact]
    public void LegalFormsAndAbbreviations_DoNotCountAsCasingAnomaly()
    {
        var text = string.Join(' ', Enumerable.Repeat(
            "Die Musterfirma GmbH stellt der Beispiel mbH die Rechnung inkl. MwSt zzgl. Versand per SEPA-Lastschrift; der Betrag ist am 30.04.2023 fällig.", 4));
        var result = TextQualityAnalyzer.Analyze(text);
        Assert.Equal(TextQuality.Good, result.Quality);
        Assert.True(result.CasingAnomalyRatio < 0.01, $"Casing-Anomalie {result.CasingAnomalyRatio}");
    }

    [Fact]
    public void RepeatedAbbreviation_DoesNotMakeReadableTextPoor()
    {
        // Steuerberechnung: „EStG“ kommt sehr oft vor, ist aber die einzige auffällige Wortform.
        var text = string.Join(' ', Enumerable.Repeat(
            "Summe der Einkünfte nach § 2 EStG abzüglich Sonderausgaben § 10 EStG ergibt das Einkommen § 32a EStG laut Tabelle.", 6));
        var result = TextQualityAnalyzer.Analyze(text);
        Assert.True(result.CasingAnomalyRatio > TextQualityAnalyzer.CasingAnomalyThreshold, $"Casing-Anomalie {result.CasingAnomalyRatio}");
        Assert.Equal(TextQuality.Good, result.Quality);
    }
}

public class OcrQualityRulesTests
{
    [Theory]
    [InlineData(PageTextSource.Ocr, 49.9, true)]
    [InlineData(PageTextSource.Ocr, 50.0, false)]
    [InlineData(PageTextSource.Ocr, null, false)]
    [InlineData(PageTextSource.Embedded, 10.0, false)]
    public void LowConfidenceOcrIsIdentifiedOnlyBelowThreshold(PageTextSource source, double? confidence, bool expected) =>
        Assert.Equal(expected, OcrQualityRules.IsLowConfidence(source, confidence));
}

public class TokenEstimatorTests
{
    [Fact]
    public void DigitHeavyText_NeedsMoreTokensThanProse()
    {
        var prose = new string('a', 1000);
        var digits = new string('7', 1000);
        Assert.True(Dms.Core.Ai.TokenEstimator.Estimate(digits) > Dms.Core.Ai.TokenEstimator.Estimate(prose));
    }

    [Fact]
    public void Prose_IsEstimatedConservatively()
    {
        var text = string.Join(' ', Enumerable.Repeat("Sehr geehrte Damen und Herren, anbei erhalten Sie die Rechnung.", 50));
        var estimate = Dms.Core.Ai.TokenEstimator.Estimate(text);
        // Deutscher Fließtext liegt real bei etwa 3,5–4 Zeichen je Token; die Schätzung soll darüber, aber nicht absurd hoch liegen.
        Assert.InRange(estimate, text.Length / 4, text.Length / 2);
    }

    [Fact]
    public void Empty_IsZero() => Assert.Equal(0, Dms.Core.Ai.TokenEstimator.Estimate(string.Empty));
}

public class LanguageDetectorTests
{
    [Fact]
    public void DetectsGerman() => Assert.Equal("de", LanguageDetector.Detect("Sehr geehrte Damen und Herren, die Rechnung ist für Sie."));

    [Fact]
    public void DetectsEnglish() => Assert.Equal("en", LanguageDetector.Detect("Dear customer, please find the invoice for your order attached and the amount."));

    [Fact]
    public void ReturnsNullForTooLittleText() => Assert.Null(LanguageDetector.Detect("12345"));
}

public class TextChunkerTests
{
    [Fact]
    public void ChunksKeepPageNumbersAndOverlap()
    {
        var page1 = string.Join(' ', Enumerable.Range(1, 300).Select(i => $"wort{i}"));
        var page2 = string.Join(' ', Enumerable.Range(301, 300).Select(i => $"wort{i}"));
        var chunks = TextChunker.Chunk([new PageText(1, page1), new PageText(2, page2)], 1200, 200);
        Assert.True(chunks.Count >= 4);
        Assert.Equal(1, chunks[0].PageFrom);
        Assert.Equal(2, chunks[^1].PageTo);
        Assert.All(chunks, c => Assert.True(c.Text.Length <= 1200));
        // Überlappung: Ende von Chunk 0 taucht am Anfang von Chunk 1 auf.
        var lastWord = chunks[0].Text.Split(' ')[^1];
        Assert.Contains(lastWord, chunks[1].Text);
    }

    [Fact]
    public void EmptyPagesProduceNoChunks() => Assert.Empty(TextChunker.Chunk([new PageText(1, "  ")]));
}

public class FileFormatTests
{
    [Theory]
    [InlineData("rechnung.PDF", FileFormat.Pdf)]
    [InlineData("scan.jpeg", FileFormat.Image)]
    [InlineData("brief.docx", FileFormat.Docx)]
    [InlineData("mail.eml", FileFormat.Eml)]
    [InlineData("alt.doc", FileFormat.LegacyOffice)]
    public void DetectsFormatFromExtension(string name, FileFormat expected) =>
        Assert.Equal(expected, FileFormats.FromFileName(name)?.Format);

    [Fact]
    public void UnsupportedExtensionReturnsNull() => Assert.Null(FileFormats.FromFileName("programm.exe"));

    [Fact]
    public void PdfSignatureIsValidated()
    {
        Assert.Null(FileFormats.ValidateSignature(FileFormat.Pdf, "%PDF-1.7\n"u8));
        Assert.NotNull(FileFormats.ValidateSignature(FileFormat.Pdf, "<html>"u8));
    }

    [Fact]
    public void EncryptedOfficeFileIsRecognized()
    {
        byte[] ole = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0];
        Assert.Contains("verschlüsselt", FileFormats.ValidateSignature(FileFormat.Docx, ole));
    }

    [Fact]
    public void DetectsLatin1Encoding()
    {
        byte[] latin1 = [0x47, 0x72, 0xFC, 0xDF, 0x65]; // "Grüße" in ISO-8859-1
        Assert.Equal("Grüße", FileFormats.DetectTextEncoding(latin1).GetString(latin1));
    }
}
