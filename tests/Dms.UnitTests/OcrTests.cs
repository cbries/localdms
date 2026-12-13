using Dms.Core.Domain;
using Dms.Infrastructure.Extraction;
using Dms.Infrastructure.Ocr;

namespace Dms.UnitTests;

public class TesseractTsvTests
{
    [Fact]
    public void Parse_UsesCharacterWeightedConfidence()
    {
        const string tsv = """
            level	page_num	block_num	par_num	line_num	word_num	left	top	width	height	conf	text
            5	1	1	1	1	1	0	0	1	1	90	Rechnung
            5	1	1	1	1	2	0	0	1	1	30	ab
            """;

        var page = Assert.Single(TesseractTsv.Parse(tsv));

        Assert.Equal("Rechnung ab", page.Text);
        Assert.Equal(78, page.Confidence);
        Assert.Equal(2, page.Words);
    }

    public class OcrRetryTests
    {
        [Fact]
        public void RetryIsLimitedToWeakOrLowConfidencePages()
        {
            Assert.True(OcrService.NeedsRetry(new(1, "", PageTextSource.Ocr)));
            Assert.True(OcrService.NeedsRetry(new(1, new string('a', 250), PageTextSource.Ocr, 49)));
            Assert.False(OcrService.NeedsRetry(new(1, new string('a', 250), PageTextSource.Ocr, 80)));
        }

        [Fact]
        public void BetterRetryCanReplaceEmptyOrUnreliableText()
        {
            var empty = new ExtractedPage(1, "", PageTextSource.Ocr);
            var weak = new ExtractedPage(1, new string('a', 250), PageTextSource.Ocr, 40);
            var improved = new ExtractedPage(1, new string('b', 230), PageTextSource.Ocr, 80);

            Assert.True(OcrService.IsBetterRetry(improved, empty));
            Assert.True(OcrService.IsBetterRetry(improved, weak));
        }

        [Fact]
        public void RetryDoesNotReplaceExistingTextWithEmptyOrUnindexableText()
        {
            var existing = new ExtractedPage(1, "Ein vorhandener lesbarer kurzer Text", PageTextSource.Ocr);
            var empty = new ExtractedPage(1, "", PageTextSource.Ocr);
            var unindexable = new ExtractedPage(1, new string('a', 250), PageTextSource.Ocr, 30);

            Assert.False(OcrService.IsBetterRetry(empty, existing));
            Assert.False(OcrService.IsBetterRetry(unindexable, existing));
        }
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("-1")]
    public void Parse_LeavesUnavailableConfidenceNull(string confidence)
    {
        var page = Assert.Single(TesseractTsv.Parse($"5\t1\t1\t1\t1\t1\t0\t0\t1\t1\t{confidence}\tText"));

        Assert.Null(page.Confidence);
        Assert.Equal("Text", page.Text);
    }
}
