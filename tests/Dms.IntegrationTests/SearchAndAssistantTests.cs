using Dms.Core.Domain;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Search;
using Dms.IntegrationTests.Infrastructure;

namespace Dms.IntegrationTests;

/// <summary>Gemeinsamer, einmal vollständig verarbeiteter Dokumentbestand für Such- und Assistententests.</summary>
public sealed class SearchCorpus(PostgresFixture postgres) : IAsyncLifetime
{
    private TestHost? _host;

    public Guid Invoice { get; private set; }
    public Guid Insurance { get; private set; }
    public Guid Electricity { get; private set; }

    public TestHost Host
    {
        get
        {
            if (postgres.Unavailable is not null) Assert.Skip(postgres.Unavailable);
            return _host ?? throw new InvalidOperationException("Dokumentbestand wurde nicht aufgebaut.");
        }
    }

    public async ValueTask InitializeAsync()
    {
        if (postgres.Unavailable is not null) return;
        _host = await TestHost.StartAsync(postgres);
        Invoice = await _host.ImportAndProcessAsync("Rechnung Heizung.txt", SampleDocuments.Invoice);
        Insurance = await _host.ImportAndProcessAsync("Hausrat.txt", SampleDocuments.InsurancePolicy);
        Electricity = await _host.ImportAndProcessAsync("Strom.txt", SampleDocuments.ElectricityContract);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }
}

public sealed class SearchTests(SearchCorpus corpus) : IClassFixture<SearchCorpus>
{
    private Task<SearchResponse> SearchAsync(string query, SearchMode mode = SearchMode.Auto, Action<SearchRequest>? filters = null)
    {
        var request = new SearchRequest { Query = query, Mode = mode };
        filters?.Invoke(request);
        return corpus.Host.Get<SearchService>().SearchAsync(request, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task FullTextFindsWordsAndHighlightsThem()
    {
        var result = await SearchAsync("Gasheizung");

        var hit = Assert.Single(result.Hits);
        Assert.Equal(corpus.Invoice, hit.Id);
        Assert.Contains("Volltext", hit.MatchKinds);
        Assert.Contains(hit.Snippets, s => s.Html.Contains("<mark>", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("RE-2024-0815")]
    [InlineData("re 2024 0815")]
    [InlineData("DE89370400440532013000")]
    [InlineData("DE89 3704 0044 0532 0130 00")]
    [InlineData("238,00")]
    [InlineData("238,00 €")]
    public async Task IdentifiersAndAmountsAreFoundInAnyNotation(string query)
    {
        var result = await SearchAsync(query, SearchMode.Exact);

        var hit = Assert.Single(result.Hits);
        Assert.Equal(corpus.Invoice, hit.Id);
        Assert.Contains("Kennung", hit.MatchKinds);
    }

    [Fact]
    public async Task TyposAreToleratedAndCorrectionIsSuggested()
    {
        var result = await SearchAsync("Gasheitzung");

        var hit = Assert.Single(result.Hits, h => h.Id == corpus.Invoice);
        Assert.Contains("Ähnliche Schreibweise", hit.MatchKinds);
        Assert.Equal("gasheizung", result.DidYouMean, ignoreCase: true);
    }

    [Fact]
    public async Task SemanticSearchFindsDocumentsWithoutMatchingWords()
    {
        var result = await SearchAsync("Inspektion der Therme");

        Assert.True(result.SemanticUsed);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(corpus.Invoice, hit.Id);
        Assert.Equal(["Bedeutung"], hit.MatchKinds);

        var exact = await SearchAsync("Inspektion der Therme", SearchMode.Exact);
        Assert.Empty(exact.Hits);
        Assert.False(exact.SemanticUsed);
    }

    [Fact]
    public async Task FiltersAndQuerySyntaxNarrowTheResult()
    {
        var all = await SearchAsync("");
        Assert.Equal(3, all.Total);

        var invoices = await SearchAsync("", filters: r => r.Types.Add("handwerkerrechnung"));
        Assert.Equal(corpus.Invoice, Assert.Single(invoices.Hits).Id);

        var tax = await SearchAsync("", filters: r => { r.TaxRelevant = true; r.Year = 2024; });
        Assert.Equal(corpus.Invoice, Assert.Single(tax.Hits).Id);

        var review = await SearchAsync("", filters: r => r.Review = ReviewStatus.NeedsReview);
        Assert.Contains(review.Hits, h => h.Id == corpus.Insurance);
        Assert.DoesNotContain(review.Hits, h => h.Id == corpus.Invoice);

        var excluded = await SearchAsync("Musterstadt -Strom", SearchMode.Exact);
        Assert.Equal(corpus.Invoice, Assert.Single(excluded.Hits).Id);
    }

    /// <summary>Ein Ausschluss entfernt genau, was der Begriff selbst findet – nie Dokumente, die nur einzelne Teile enthalten.</summary>
    [Theory]
    [InlineData("Musterstadt -\"Stadtwerke Musterstadt\"", "invoice")]
    [InlineData("Musterstadt -„Musterstadt Rechnung“", "electricity")]
    [InlineData("Musterstadt -RE-2024-0815", "electricity")]
    [InlineData("Musterstadt -DE89370400440532013000", "electricity")]
    [InlineData("Musterstadt -\"DE89 3704 0044 0532 0130 00\"", "electricity")]
    [InlineData("Musterstadt -238,00", "electricity")]
    [InlineData("Musterstadt -05.03.2024", "electricity")]
    public async Task ExclusionsRemoveExactlyWhatTheTermFinds(string query, string remaining)
    {
        var result = await SearchAsync(query, SearchMode.Exact);

        Assert.Equal(remaining == "invoice" ? corpus.Invoice : corpus.Electricity, Assert.Single(result.Hits).Id);
    }
}

public sealed class AssistantTests(SearchCorpus corpus) : IClassFixture<SearchCorpus>
{
    private async Task<List<AssistantEvent>> AskAsync(string question)
    {
        var events = new List<AssistantEvent>();
        await foreach (var e in corpus.Host.Get<AssistantService>().AskAsync(new AssistantRequest(question), TestContext.Current.CancellationToken))
            events.Add(e);
        return events;
    }

    [Fact]
    public async Task AnswersAreGroundedInSourcesAndStreamed()
    {
        var events = await AskAsync("Wer hat die Gasheizung gewartet?");

        Assert.Equal("sources", events[0].Type);
        Assert.Equal(corpus.Invoice, events[0].Sources![0].DocumentId);
        Assert.Equal(1, events[0].Sources![0].Number);
        var answer = string.Concat(events.Where(e => e.Type == "delta").Select(e => e.Text));
        Assert.Equal("Die Wartung der Gasheizung kostete 238,00 € [1].", answer.Trim());
        Assert.Equal("done", events[^1].Type);
        Assert.Equal(StubOllama.TextModel, events[^1].Model);
        var prompt = corpus.Host.Ollama.Requests.Last(r => r.Path == "api/chat").Body;
        Assert.Contains("RE-2024-0815", prompt);
    }

    [Fact]
    public async Task SumQuestionsAreAnsweredFromTheDatabaseNotByTheModel()
    {
        var chatsBefore = corpus.Host.Ollama.Count("api/chat");

        var events = await AskAsync("Wie viel habe ich 2024 für Handwerker ausgegeben?");

        var analytics = Assert.Single(events, e => e.Type == "analytics").Analytics!;
        Assert.Equal(238.00m, analytics.Sums["EUR"]);
        Assert.Equal(corpus.Invoice, Assert.Single(analytics.Documents).DocumentId);
        Assert.Contains("238,00", string.Concat(events.Where(e => e.Type == "delta").Select(e => e.Text)));
        Assert.Equal("Datenbankauswertung", events[^1].Model);
        Assert.Equal(chatsBefore, corpus.Host.Ollama.Count("api/chat"));
    }

    [Fact]
    public async Task WithoutOllamaTheFoundPassagesAreStillShown()
    {
        corpus.Host.SetOllamaAvailable(false);
        try
        {
            var events = await AskAsync("Wer hat die Gasheizung gewartet?");

            Assert.Equal(["sources", "notice", "done"], events.Select(e => e.Type));
            Assert.Contains(events[0].Sources!, s => s.DocumentId == corpus.Invoice && s.Excerpt.Contains("Gasheizung"));
            Assert.Contains("Ollama ist nicht erreichbar", events[1].Text);
        }
        finally
        {
            corpus.Host.SetOllamaAvailable(true);
        }
    }
}
