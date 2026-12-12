using Dms.Core.Domain;
using Dms.Core.Jobs;
using Dms.Core.Scanning;
using Dms.Core.Search;
using Dms.Core.Security;

namespace Dms.UnitTests;

public class SearchQueryParserTests
{
    [Fact]
    public void ParsesPhrasesExclusionsOrAndPrefix()
    {
        var q = SearchQueryParser.Parse("\"heizung wartung\" versich* -angebot strom OR gas");
        Assert.Equal(4, q.Clauses.Count);
        Assert.True(q.Clauses[0].Alternatives[0].IsPhrase);
        Assert.True(q.Clauses[1].Alternatives[0].Prefix);
        Assert.True(q.Clauses[2].Alternatives[0].Excluded);
        Assert.Equal(2, q.Clauses[3].Alternatives.Count);
        Assert.Equal("heizung wartung versich strom gas", q.FreeText);
    }

    [Fact]
    public void ParsesFilters()
    {
        var q = SearchQueryParser.Parse("jahr:2024 typ:rechnung kategorie:\"Energie und Versorgung\" strom");
        Assert.Equal("2024", q.Filters["jahr"]);
        Assert.Equal("rechnung", q.Filters["typ"]);
        Assert.Equal("Energie und Versorgung", q.Filters["kategorie"]);
        Assert.Single(q.Clauses);
    }

    [Fact]
    public void OnlyExclusionsYieldEmptyQuery() => Assert.True(SearchQueryParser.Parse("-foo -bar").IsEmpty);

    [Theory]
    [InlineData("strom -\"stadtwerke musterstadt\"")]
    [InlineData("strom -„Stadtwerke Musterstadt“")]
    public void QuotedPhrasesCanBeExcluded(string input)
    {
        var q = SearchQueryParser.Parse(input);
        var excluded = Assert.Single(q.ExcludedTerms);
        Assert.Equal(["stadtwerke", "musterstadt"], excluded.Words);
        Assert.Equal(["strom"], q.PositiveTerms.SelectMany(t => t.Words));
        Assert.Equal(["Stadtwerke Musterstadt"], q.ExcludedRawTerms, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("strom", q.FreeText);
    }

    [Fact]
    public void ExclusionsAreOrCombinedWithoutSplittingTerms()
    {
        var q = SearchQueryParser.Parse("rechnung -SW-2024-031877 -\"stadtwerke musterstadt\" -steu*");
        Assert.Equal("('sw' <-> '2024' <-> '031877') | ('stadtwerke' <-> 'musterstadt') | 'steu':*", TsQueryBuilder.BuildAny(q.ExcludedTerms));
        Assert.Equal(["SW-2024-031877", "stadtwerke musterstadt", "steu"], q.ExcludedRawTerms);
    }

    [Fact]
    public void BuildsSafeTsQuery()
    {
        var q = SearchQueryParser.Parse("\"heizung wartung\" versich* -angebot strom OR gas");
        Assert.Equal("('heizung' <-> 'wartung') & 'versich':* & !'angebot' & ('strom' | 'gas')", TsQueryBuilder.Build(q));
    }

    [Fact]
    public void InjectionCharactersAreRemoved()
    {
        var q = SearchQueryParser.Parse("foo'):* | !bar & (baz");
        var ts = TsQueryBuilder.Build(q);
        Assert.NotNull(ts);
        Assert.DoesNotContain("'):*", ts);
        Assert.Matches(@"^[\w'&|!():*<>\- ]+$", ts);
    }

    [Fact]
    public void CompoundTokensBecomePhrases()
    {
        var ts = TsQueryBuilder.Build(SearchQueryParser.Parse("RE-2024-0815"));
        Assert.Equal("('re' <-> '2024' <-> '0815')", ts);
    }

    [Fact]
    public void ExpansionsAreOrCombined()
    {
        var ts = TsQueryBuilder.Build(SearchQueryParser.Parse("heizng"), w => w == "heizng" ? ["heizung", "heizungen"] : []);
        Assert.Equal("('heizng' | 'heizung' | 'heizungen')", ts);
    }
}

public class IdentifierQueryTests
{
    private static IdentifierQuery Build(string query) => IdentifierQuery.From(SearchQueryParser.Parse(query));

    [Fact]
    public void NormalizesCodesAmountsAndDates()
    {
        var q = Build("RE-2024/0815 127,62 € 03.12.2024");
        Assert.Contains("RE20240815", q.Exact);
        Assert.Contains("%RE20240815%", q.Like);
        Assert.Equal(["127.62"], q.Amounts);
        Assert.Equal(["2024-12-03"], q.Dates);
    }

    [Fact]
    public void ExcludedTermsFiltersAndOperatorsAreNotSearched()
    {
        var q = Build("Rechnung -RE2024001 jahr:2023 kategorie:\"Haus 2022\" OR Angebot");
        Assert.True(q.IsEmpty, string.Join(',', q.Exact));
    }

    [Fact]
    public void EmailAddressesMatchTheExtractedSpelling()
    {
        var q = Build("<Max.Muster@Example.de>,");
        Assert.Equal(["max.muster@example.de"], q.Exact);
        Assert.Empty(q.Like);
    }

    [Fact]
    public void ExclusionsMatchOnlyWholeIdentifiers()
    {
        var q = IdentifierQuery.ForExclusion(SearchQueryParser.Parse("Rechnung -SW-2024-031877 -Kassenwart@TV-Musterstadt.example -\"DE89 3704 0044 0532 0130 00\" -85,00 -01.04.2024 -Musterstadt").ExcludedRawTerms);
        Assert.Equal(["SW2024031877", "kassenwart@tv-musterstadt.example", "DE89370400440532013000"], q.Exact);
        Assert.Empty(q.Like);
        Assert.Equal(["85.00"], q.Amounts);
        Assert.Equal(["2024-04-01"], q.Dates);
    }
}

public class PathGuardTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "dms-guard-root");

    [Theory]
    [InlineData("a/b.pdf", true)]
    [InlineData("../etc/passwd", false)]
    [InlineData("a/../../x", false)]
    [InlineData("", true)]
    public void ResolveRejectsTraversal(string relative, bool allowed)
    {
        if (allowed) Assert.StartsWith(PathGuard.NormalizeRoot(Root), PathGuard.Resolve(Root, relative));
        else Assert.Throws<UnauthorizedAccessException>(() => PathGuard.Resolve(Root, relative));
    }

    [Fact]
    public void AbsolutePathsAreTreatedRelative() =>
        Assert.StartsWith(PathGuard.NormalizeRoot(Root), PathGuard.Resolve(Root, "/etc/passwd"));

    [Fact]
    public void SiblingWithSamePrefixIsNotWithin() => Assert.False(PathGuard.IsWithin("/data/src", "/data/src2/file"));

    [Fact]
    public void DetectsSymlinks()
    {
        var root = Directory.CreateTempSubdirectory("dms-symlink").FullName;
        try
        {
            var target = Directory.CreateTempSubdirectory("dms-outside").FullName;
            File.WriteAllText(Path.Combine(target, "secret.txt"), "x");
            Directory.CreateSymbolicLink(Path.Combine(root, "link"), target);
            Assert.True(PathGuard.ContainsSymlink(root, Path.Combine(root, "link", "secret.txt")));
            Assert.Throws<UnauthorizedAccessException>(() => PathGuard.ResolveExisting(root, "link/secret.txt"));
            Directory.Delete(target, true);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("~$brief.docx", true)]
    [InlineData(".~lock.tabelle.ods#", true)]
    [InlineData("rechnung.pdf", false)]
    public void IgnoresTemporaryFiles(string name, bool ignored) => Assert.Equal(ignored, PathGuard.IsIgnoredFileName(name));
}

public class JobRulesTests
{
    [Fact]
    public void BackoffGrowsAndIsCapped()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), JobRules.RetryDelay(1));
        Assert.Equal(TimeSpan.FromMinutes(2), JobRules.RetryDelay(2));
        Assert.Equal(TimeSpan.FromHours(2), JobRules.RetryDelay(20));
    }

    [Theory]
    [InlineData(JobStatus.Pending, JobStatus.Running, true)]
    [InlineData(JobStatus.Succeeded, JobStatus.Running, false)]
    [InlineData(JobStatus.Failed, JobStatus.Pending, true)]
    [InlineData(JobStatus.Cancelled, JobStatus.Succeeded, false)]
    public void Transitions(JobStatus from, JobStatus to, bool allowed) => Assert.Equal(allowed, JobRules.CanTransition(from, to));

    [Fact]
    public void LanesSeparateResourceClasses()
    {
        Assert.Equal(JobLane.Ocr, JobType.Extract.Lane());
        Assert.Equal(JobLane.Ai, JobType.Embed.Lane());
        Assert.Equal(JobLane.Io, JobType.Import.Lane());
    }

    [Fact]
    public void TimeLimitsGrowWithTheConfiguredRequestTimeouts()
    {
        var ai = TimeSpan.FromMinutes(5);
        var ocr = TimeSpan.FromMinutes(15);
        Assert.Equal(TimeSpan.FromMinutes(15), JobRules.Timeout(JobType.Classify, ai, ocr));
        Assert.Equal(TimeSpan.FromMinutes(20), JobRules.Timeout(JobType.Embed, ai, ocr));
        Assert.Equal(TimeSpan.FromMinutes(45), JobRules.Timeout(JobType.Extract, ai, ocr));

        var slow = TimeSpan.FromHours(1);
        Assert.Equal(TimeSpan.FromHours(3), JobRules.Timeout(JobType.Classify, slow, ocr));
        Assert.Equal(TimeSpan.FromHours(6), JobRules.Timeout(JobType.Classify, slow, ocr, classifyRequests: 6));
        Assert.Equal(TimeSpan.FromHours(2), JobRules.Timeout(JobType.Embed, slow, ocr));
        Assert.Equal(TimeSpan.FromMinutes(255), JobRules.Timeout(JobType.Extract, ai, TimeSpan.FromHours(4)));
        Assert.Equal(TimeSpan.FromMinutes(3), JobRules.Timeout(JobType.Thumbnail, slow, TimeSpan.FromHours(4)));
    }
}

public class MissingFilePolicyTests
{
    [Fact]
    public void SmallNumberOfMissingFilesIsMarked() => Assert.True(MissingFilePolicy.Decide(1000, 10, true).MarkMissing);

    [Fact]
    public void MassDisappearanceIsNotMarked()
    {
        var decision = MissingFilePolicy.Decide(1000, 400, true);
        Assert.False(decision.MarkMissing);
        Assert.NotNull(decision.Warning);
    }

    [Fact]
    public void IncompleteScanNeverMarks() => Assert.False(MissingFilePolicy.Decide(10, 1, false).MarkMissing);
}

public class CatalogTests
{
    [Fact]
    public void ContainsAllSpecifiedDocumentTypesAndReferenceCategories()
    {
        Assert.Equal(16, Catalog.DocumentTypes.Count);
        Assert.Equal(22, Catalog.Categories.Count);
        Assert.Equal(13, Catalog.TaxCategories.Count);
        Assert.Contains(Catalog.Categories, c => c.Key == Catalog.FallbackCategoryKey);
    }

    [Theory]
    [InlineData("Energie und Versorgung", "energie-und-versorgung")]
    [InlineData("Behörden", "behoerden")]
    [InlineData("  !!  ", "eintrag")]
    public void SlugifyCreatesStableKeys(string name, string expected) => Assert.Equal(expected, Catalog.Slugify(name));
}

public class TrustedNetworksTests
{
    [Fact]
    public void ParsesAddressesAndNetworksWithAnySeparator()
    {
        var parsed = TrustedNetworks.Parse(" 192.168.1.10, 10.0.0.0/8;fd00::/8\t172.20.5.4/12\n::ffff:192.168.1.10 ");

        Assert.Empty(parsed.Invalid);
        Assert.True(parsed.Configured);
        // Host-Bits werden entfernt, IPv4-mapped-Adressen als IPv4 behandelt, Doppelte zusammengefasst.
        Assert.Equal(["192.168.1.10/32", "10.0.0.0/8", "fd00::/8", "172.16.0.0/12"], parsed.Networks.Select(n => n.ToString()));
        Assert.Contains(parsed.Networks, n => n.Contains(System.Net.IPAddress.Parse("172.31.255.1")));
        Assert.DoesNotContain(parsed.Networks, n => n.Contains(System.Net.IPAddress.Parse("192.168.1.11")));
    }

    [Theory]
    [InlineData("10")]
    [InlineData("10.1")]
    [InlineData("300.1.1.1")]
    [InlineData("1.2.3.4/33")]
    [InlineData("1.2.3.4/-1")]
    [InlineData("1.2.3.4/")]
    [InlineData("::1/129")]
    [InlineData("proxy.local")]
    public void RejectsAmbiguousOrInvalidEntries(string entry) => Assert.False(TrustedNetworks.TryParseEntry(entry, out _));

    [Fact]
    public void InvalidEntriesAreReportedAndNeverFallBackToTheDefault()
    {
        var parsed = TrustedNetworks.Parse("proxy.local, 10");
        Assert.Equal(["proxy.local", "10"], parsed.Invalid);
        Assert.Empty(parsed.Networks);
        Assert.True(parsed.Configured);
        Assert.False(TrustedNetworks.Parse("  ").Configured);
    }

    [Fact]
    public void StarTrustsEveryAddress()
    {
        var parsed = TrustedNetworks.Parse("*");
        Assert.Contains(parsed.Networks, n => n.Contains(System.Net.IPAddress.Parse("203.0.113.7")));
        Assert.Contains(parsed.Networks, n => n.Contains(System.Net.IPAddress.Parse("2001:db8::1")));
    }

    [Fact]
    public void DefaultOutsideContainersIsLoopbackOnly()
    {
        Assert.Equal(["127.0.0.0/8", "::1/128"], TrustedNetworks.LocalNetworks(includeInterfaces: false).Select(n => n.ToString()));
        var withInterfaces = TrustedNetworks.LocalNetworks(includeInterfaces: true);
        Assert.Contains(withInterfaces, n => n.Contains(System.Net.IPAddress.Loopback));
        Assert.DoesNotContain(withInterfaces, n => n.BaseAddress.IsIPv6LinkLocal);
    }
}
