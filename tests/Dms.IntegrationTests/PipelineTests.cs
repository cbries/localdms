using System.Text.Json.Nodes;
using Dms.Core.Domain;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Extraction;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Search;
using Dms.Infrastructure.Storage;
using Dms.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig.Writer;

namespace Dms.IntegrationTests;

/// <summary>Import → Text → Index → KI-Klassifizierung → Embeddings mit echter Datenbank und Ollama-Stub.</summary>
public sealed class PipelineTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReclassifyAllBatchesDocumentsExcludesTrashAndForcesPendingJobs()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var documents = Enumerable.Range(1, 503).Select(i => new Document
        {
            Sha256 = i.ToString("x64"),
            Title = $"Dokument {i}",
            Status = DocumentStatus.Completed,
            AiStatus = AiStatus.Completed,
            DeletedAt = i == 503 ? DateTimeOffset.UtcNow : null,
        }).ToList();
        await using (var db = await host.DbAsync())
        {
            db.Documents.AddRange(documents);
            await db.SaveChangesAsync(Ct);
        }
        await host.Get<JobQueue>().EnqueueAsync(new EnqueueRequest(JobType.Classify, documents[0].Id), Ct);
        Assert.Equal(502, await host.Get<DocumentCommands>().ReprocessAllAiAsync(Ct));

        await using var after = await host.DbAsync();
        var jobs = await after.Jobs.AsNoTracking().Where(j => j.Type == JobType.Classify && j.Status == JobStatus.Pending).ToListAsync(Ct);
        Assert.Equal(502, jobs.Count);
        Assert.All(jobs, j => Assert.True(JobPayload.Parse(j.Payload).Force));
        Assert.DoesNotContain(jobs, j => j.DocumentId == documents[^1].Id);
        Assert.Equal(502, await after.Documents.CountAsync(d => d.AiStatus == AiStatus.Pending, Ct));
    }

    [Fact]
    public async Task ReclassifyAllRepeatsRunningAnalysisAndPreservesManualTitle()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var id = await host.ImportAndProcessAsync("rechnung.txt", SampleDocuments.Invoice);
        var commands = host.Get<DocumentCommands>();
        var edit = await commands.EditAsync(id, new DocumentEdit(new() { ["title"] = "Mein Titel" }), null, Ct);
        Assert.True(edit.Success);
        Assert.Equal(1, await commands.ReprocessAsync([id], ReprocessScope.Classify, Ct));
        host.Ollama.OnChat = async _ =>
        {
            host.Ollama.OnChat = null;
            Assert.Equal(1, await commands.ReprocessAllAiAsync(Ct));
        };
        var before = host.Ollama.Count("api/chat");
        var executed = await host.DrainAsync();
        Assert.Equal(2, executed.Count(e => e == (JobType.Classify, JobOutcome.Succeeded)));
        Assert.Equal(before + 2, host.Ollama.Count("api/chat"));
        await using var db = await host.DbAsync();
        var document = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == id, Ct);
        Assert.Equal("Mein Titel", document.Title);
        Assert.Equal(AiStatus.Completed, document.AiStatus);
    }

    [Fact]
    public async Task ReclassifyAllSkipsDocumentsWithoutUsableContent()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var document = new Document { Sha256 = new string('d', 64), Title = "Leer", Status = DocumentStatus.Completed };
        await using (var db = await host.DbAsync())
        {
            db.Documents.Add(document);
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(1, await host.Get<DocumentCommands>().ReprocessAllAiAsync(Ct));
        Assert.Contains((JobType.Classify, JobOutcome.Succeeded), await host.DrainAsync());
        await using var after = await host.DbAsync();
        Assert.Equal(AiStatus.Skipped, (await after.Documents.SingleAsync(d => d.Id == document.Id, Ct)).AiStatus);
        Assert.Equal(0, host.Ollama.Count("api/chat"));
    }

    [Fact]
    public async Task UploadedInvoiceRunsThroughTheCompletePipeline()
    {
        await using var host = await TestHost.StartAsync(postgres);

        var upload = await host.UploadAsync("Rechnung Heizung.txt", SampleDocuments.Invoice);
        Assert.Equal(ImportOutcomeKind.Imported, upload.Kind);
        var executed = await host.DrainAsync();

        Assert.All(executed, e => Assert.Equal(JobOutcome.Succeeded, e.Outcome));
        Assert.Equal([JobType.Extract, JobType.Thumbnail, JobType.Classify, JobType.Embed], executed.Select(e => e.Type).Order());
        Assert.Equal(1, host.Ollama.Count("api/chat"));

        await using var db = await host.DbAsync();
        var document = await db.Documents.AsNoTracking()
            .Include(d => d.Correspondent).Include(d => d.DocumentType).Include(d => d.Category).Include(d => d.Fields).Include(d => d.Steps)
            .SingleAsync(d => d.Id == upload.DocumentId, Ct);
        Assert.Equal(DocumentStatus.Completed, document.Status);
        Assert.Equal((AiStatus.Completed, AiStatus.Completed), (document.AiStatus, document.EmbeddingStatus));
        Assert.Equal("Rechnung Heizungswartung Schmidt", document.Title);
        Assert.Equal("handwerkerrechnung", document.DocumentType?.Key);
        Assert.Equal("rechnungen", document.Category?.Key);
        Assert.Equal("Heizungsbau Schmidt GmbH", document.Correspondent?.Name);
        Assert.Equal(new DateOnly(2024, 3, 5), document.DocumentDate);
        Assert.Equal((238.00m, "EUR"), (document.AmountGross, document.Currency));
        Assert.Equal((TaxRelevance.Potential, "handwerkerleistungen", 2024), (document.TaxRelevance, document.TaxCategoryKey, document.TaxYear));
        Assert.Equal(ReviewStatus.New, document.ReviewStatus);

        var invoiceNumber = Assert.Single(document.Fields, f => f.Key == "invoice_number");
        Assert.Equal(("RE-2024-0815", EvidenceStatus.Verified, FieldOrigin.Ai), (invoiceNumber.Value, invoiceNumber.EvidenceStatus, invoiceNumber.Origin));
        Assert.Contains("RE-2024-0815", invoiceNumber.Evidence);
        Assert.Equal("DE89 3704 0044 0532 0130 00", Assert.Single(document.Fields, f => f.Key == "iban").Value);
        Assert.Equal("200.00", Assert.Single(document.Fields, f => f.Key == "labor_costs").Value);

        Assert.Equal(StepStatus.Skipped, Assert.Single(document.Steps, s => s.Step == PipelineStep.Thumbnail).Status);
        Assert.All(document.Steps.Where(s => s.Step is PipelineStep.Extract or PipelineStep.Index or PipelineStep.Classify or PipelineStep.Embed),
            s => Assert.Equal(StepStatus.Succeeded, s.Status));

        var analysis = Assert.Single(await db.AiAnalyses.Where(a => a.DocumentId == document.Id).ToListAsync(Ct));
        Assert.Equal(StubOllama.TextModel, analysis.Model);
        Assert.Contains(await db.Identifiers.Where(i => i.DocumentId == document.Id).ToListAsync(Ct),
            i => i.Kind == IdentifierKind.Iban && i.NormalizedValue == "DE89370400440532013000");
        Assert.True(await host.ScalarAsync<long>("SELECT count(*) FROM document_embeddings WHERE document_id = @id", ("id", document.Id)) > 0);
        Assert.True(File.Exists(host.Get<FileStore>().Resolve(document.StoragePath!)));
    }

    [Fact]
    public async Task LowConfidenceOcrPagesStayVisibleButAreExcludedFromSearchAndEmbeddings()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var id = await host.ImportAndProcessAsync("Archiv.txt", SampleDocuments.Invoice);

        await using (var db = await host.DbAsync())
        {
            var document = await db.Documents.SingleAsync(d => d.Id == id, Ct);
            await host.Get<DocumentIndexer>().IndexAsync(db, document,
            [
                new ExtractedPage(1, "traubenfeder einzigartiger Scantext", PageTextSource.Ocr, 49.9),
                new ExtractedPage(2, "sonnenfalke hochwertiger Scantext", PageTextSource.Ocr, 50),
                new ExtractedPage(3, "wasserfeder unbewerteter OCRtext", PageTextSource.Ocr),
            ], Ct);
            document.Format = FileFormat.Pdf;
            await db.SaveChangesAsync(Ct);
            Assert.Equal(1, await host.Get<DocumentCommands>().ReprocessAsync([id], ReprocessScope.OcrReview, Ct));
        }

        await using (var db = await host.DbAsync())
        {
            var pages = await db.Pages.AsNoTracking().Where(p => p.DocumentId == id).OrderBy(p => p.PageNumber).ToListAsync(Ct);
            Assert.Equal([false, true, true], pages.Select(p => p.IsIndexed));
            Assert.Contains("traubenfeder", pages[0].Text);
            var chunks = await db.Chunks.AsNoTracking().Where(c => c.DocumentId == id).Select(c => c.Text).ToListAsync(Ct);
            Assert.DoesNotContain(chunks, text => text.Contains("traubenfeder", StringComparison.Ordinal));
            Assert.Contains(chunks, text => text.Contains("sonnenfalke", StringComparison.Ordinal));
            Assert.Contains(chunks, text => text.Contains("wasserfeder", StringComparison.Ordinal));

            var job = await db.Jobs.AsNoTracking().Where(j => j.DocumentId == id && j.Type == JobType.Extract)
                .OrderByDescending(j => j.CreatedAt).FirstOrDefaultAsync(Ct);
            Assert.NotNull(job);
            var payload = JobPayload.Parse(job.Payload);
            Assert.Equal([1, 3], payload.Pages);
            Assert.Equal(true, payload.ForceTesseract);
        }

        var lowConfidenceSearch = await host.Get<SearchService>().SearchAsync(new SearchRequest { Query = "traubenfeder" }, Ct);
        Assert.DoesNotContain(lowConfidenceSearch.Hits, hit => hit.Id == id);
        var indexedSearch = await host.Get<SearchService>().SearchAsync(new SearchRequest { Query = "sonnenfalke" }, Ct);
        Assert.Contains(indexedSearch.Hits, hit => hit.Id == id);
    }

    [Fact]
    public async Task TargetedOcrReviewPreservesExistingPagesWhenOcrIsDisabled()
    {
        await using var host = await TestHost.StartAsync(postgres, s =>
        {
            s.Ocr.Enabled = false;
            s.Ai.Enabled = false;
        });
        var pdf = new PdfDocumentBuilder();
        pdf.AddPage(595, 842);
        pdf.AddPage(595, 842);
        var temp = Path.Combine(host.DataRoot, "temp", "ocr-review.pdf");
        await File.WriteAllBytesAsync(temp, pdf.Build(), Ct);
        var upload = await host.Get<DocumentImporter>().ImportUploadAsync(temp, "ocr-review.pdf", null, Ct);
        var id = upload.DocumentId!.Value;
        await host.DrainAsync();
        await using (var db = await host.DbAsync())
        {
            var document = await db.Documents.SingleAsync(d => d.Id == id, Ct);
            await host.Get<DocumentIndexer>().IndexAsync(db, document,
            [
                new ExtractedPage(1, "Vorhandener Text", PageTextSource.Ocr, 40),
                new ExtractedPage(2, "Unveränderte Seite", PageTextSource.Ocr, 90),
            ], Ct);
        }

        Assert.Equal(1, await host.Get<DocumentCommands>().ReprocessAsync([id], ReprocessScope.OcrReview, Ct));
        Assert.Contains((JobType.Extract, JobOutcome.Succeeded), await host.DrainAsync());

        await using var after = await host.DbAsync();
        var pages = await after.Pages.AsNoTracking().Where(p => p.DocumentId == id).OrderBy(p => p.PageNumber).ToListAsync(Ct);
        Assert.Equal(["Vorhandener Text", "Unveränderte Seite"], pages.Select(p => p.Text));
        Assert.Equal([40.0, 90.0], pages.Select(p => p.OcrConfidence));
        Assert.Equal([false, true], pages.Select(p => p.IsIndexed));
    }

    [Fact]
    public async Task SameContentIsRecognisedAsDuplicateEvenUnderAnotherName()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var first = await host.UploadAsync("vertrag.txt", SampleDocuments.ElectricityContract);
        var second = await host.UploadAsync("kopie-vom-vertrag.txt", SampleDocuments.ElectricityContract);

        Assert.Equal(ImportOutcomeKind.Imported, first.Kind);
        Assert.Equal(ImportOutcomeKind.Duplicate, second.Kind);
        Assert.Equal(first.DocumentId, second.DocumentId);
        await using var db = await host.DbAsync();
        Assert.Equal(1, await db.Documents.CountAsync(Ct));
        Assert.Empty(Directory.GetFiles(Path.Combine(host.DataRoot, "temp")));
    }

    [Fact]
    public async Task InventedValuesFromTheModelAreDiscardedAndFlaggedForReview()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var id = await host.ImportAndProcessAsync("Hausrat.txt", SampleDocuments.InsurancePolicy);

        await using var db = await host.DbAsync();
        var document = await db.Documents.AsNoTracking().Include(d => d.Fields).Include(d => d.DocumentType).SingleAsync(d => d.Id == id, Ct);
        Assert.Equal(AiStatus.Completed, document.AiStatus);
        Assert.Equal("versicherungspolice", document.DocumentType?.Key);
        Assert.Null(document.AmountGross);
        Assert.Equal(ReviewStatus.NeedsReview, document.ReviewStatus);
        Assert.DoesNotContain(document.Fields, f => f.Key is "invoice_number" or "amount_gross" or "payment_date" or "iban");
        Assert.DoesNotContain(document.Fields, f => f.Value is not null && (f.Value.Contains("XYZ-999") || f.Value.Contains("999.99")));

        var warnings = (await db.AiAnalyses.SingleAsync(a => a.DocumentId == id, Ct)).Warnings;
        Assert.Contains("XYZ-999", warnings);
        Assert.Contains("999,99", warnings);
        Assert.Contains("IBAN", warnings);
    }

    [Fact]
    public async Task LowConfidenceKeepsExistingValuesAndDoesNotApplyNewSuggestions()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var id = await host.ImportAndProcessAsync("Rechnung.txt", SampleDocuments.Invoice);
        host.Ollama.ClassificationResponse = new JsonObject
        {
            ["title"] = "Rechnung Gasheizung verändert",
            ["category"] = "versicherungen",
            ["correspondent"] = "Heizungsbau Schmidt GmbH",
            ["summary"] = "Rechnung zur Wartung der Gasheizung.",
            ["tags"] = new JsonArray("Wartung"),
            ["confidence"] = 0.1,
        };
        await host.Get<ClassificationService>().ClassifyAsync(id, true, null, Ct);

        await using var db = await host.DbAsync();
        var document = await db.Documents.AsNoTracking().Include(d => d.Category).Include(d => d.Tags).ThenInclude(t => t.Tag)
            .SingleAsync(d => d.Id == id, Ct);
        Assert.Equal("Rechnung Heizungswartung Schmidt", document.Title);
        Assert.Equal("rechnungen", document.Category?.Key);
        Assert.Contains(document.Tags, t => t.Tag!.Name == "Heizung");
        Assert.Equal(ReviewStatus.NeedsReview, document.ReviewStatus);
        var analysis = await db.AiAnalyses.Where(a => a.DocumentId == id).OrderByDescending(a => a.CreatedAt).FirstAsync(Ct);
        Assert.Contains("nicht übernommen", analysis.Warnings);
        Assert.Contains("Rechnung Gasheizung verändert", analysis.RawResponse);
    }

    [Theory]
    [InlineData(0.59, false)]
    [InlineData(0.60, true)]
    public async Task ConfidenceThresholdControlsWhetherSuggestionsAreApplied(double confidence, bool applied)
    {
        await using var host = await TestHost.StartAsync(postgres);
        var id = await host.ImportAndProcessAsync("Rechnung.txt", SampleDocuments.Invoice);
        host.Ollama.ClassificationResponse = new JsonObject
        {
            ["title"] = "Rechnung Gasheizung",
            ["confidence"] = confidence,
        };
        await host.Get<ClassificationService>().ClassifyAsync(id, true, null, Ct);

        await using var db = await host.DbAsync();
        var document = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == id, Ct);
        Assert.Equal(applied ? "Rechnung Gasheizung" : "Rechnung Heizungswartung Schmidt", document.Title);
    }

    [Fact]
    public async Task FolderPathIsNotSentToModelAndRejectedOldAiValuesAreCleared()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var id = await host.ImportAndProcessAsync("Rechnung.txt", SampleDocuments.Invoice);
        await using (var db = await host.DbAsync())
        {
            var location = await db.Locations.SingleAsync(l => l.DocumentId == id, Ct);
            location.RelativePath = "GeheimesOrdnermerkmal/Rechnung.txt";
            var document = await db.Documents.SingleAsync(d => d.Id == id, Ct);
            document.Recipient = "Manuell";
            document.LockedFields.Add("recipient");
            await db.SaveChangesAsync(Ct);
        }

        host.Ollama.ClassificationResponse = new JsonObject
        {
            ["title"] = "Bewerbung Professur",
            ["summary"] = "Bewerbung für eine Professur",
            ["correspondent"] = "Erfundener Absender",
            ["recipient"] = "Erfundener Empfänger",
            ["confidence"] = 0.95,
        };
        await host.Get<ClassificationService>().ClassifyAsync(id, true, null, Ct);

        var request = host.Ollama.Requests.Last(r => r.Path == "api/chat");
        Assert.DoesNotContain("GeheimesOrdnermerkmal", request.Body);
        Assert.DoesNotContain("Bisheriger Ordner:", request.Body);
        Assert.DoesNotContain("Dateiname:", request.Body);
        await using var after = await host.DbAsync();
        var result = await after.Documents.AsNoTracking().Include(d => d.Fields).SingleAsync(d => d.Id == id, Ct);
        Assert.Equal("Rechnung", result.Title);
        Assert.Null(result.Summary);
        Assert.Null(result.CorrespondentId);
        Assert.Equal("Manuell", result.Recipient);
        Assert.DoesNotContain(result.Fields, f => f.Key is "title" or "summary" or "correspondent");
        Assert.Equal(ReviewStatus.NeedsReview, result.ReviewStatus);
    }

    [Fact]
    public async Task ConfirmedFieldsAreNotOverwrittenEvenWithoutAnExplicitLock()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var id = await host.ImportAndProcessAsync("Rechnung.txt", SampleDocuments.Invoice);
        await using (var db = await host.DbAsync())
        {
            var title = await db.Fields.SingleAsync(f => f.DocumentId == id && f.Key == "title", Ct);
            title.IsConfirmed = true;
            await db.SaveChangesAsync(Ct);
        }

        host.Ollama.ClassificationResponse = new JsonObject
        {
            ["title"] = "Rechnung Gasheizung",
            ["confidence"] = 0.95,
        };
        await host.Get<ClassificationService>().ClassifyAsync(id, true, null, Ct);

        await using var after = await host.DbAsync();
        var document = await after.Documents.AsNoTracking().Include(d => d.Fields).SingleAsync(d => d.Id == id, Ct);
        Assert.Equal("Rechnung Heizungswartung Schmidt", document.Title);
        Assert.True(Assert.Single(document.Fields, f => f.Key == "title").IsConfirmed);
    }

    [Fact]
    public async Task DocumentsStaySearchableWithoutOllamaAndAiStepsCatchUpLater()
    {
        await using var host = await TestHost.StartAsync(postgres);
        host.SetOllamaAvailable(false);

        var upload = await host.UploadAsync("Rechnung.txt", SampleDocuments.Invoice);
        var executed = await host.DrainAsync();
        Assert.Contains((JobType.Extract, JobOutcome.Succeeded), executed);
        Assert.Contains((JobType.Classify, JobOutcome.Deferred), executed);
        Assert.Contains((JobType.Embed, JobOutcome.Deferred), executed);

        await using (var db = await host.DbAsync())
        {
            var document = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == upload.DocumentId, Ct);
            Assert.Equal((DocumentStatus.Searchable, AiStatus.Pending, AiStatus.Pending), (document.Status, document.AiStatus, document.EmbeddingStatus));
            Assert.All(await db.Jobs.Where(j => j.Type == JobType.Classify || j.Type == JobType.Embed).ToListAsync(Ct),
                j => Assert.Equal((JobStatus.Pending, 0), (j.Status, j.Attempts)));
        }
        var search = await host.Get<SearchService>().SearchAsync(new SearchRequest { Query = "Gasheizung" }, Ct);
        Assert.Equal(upload.DocumentId, Assert.Single(search.Hits).Id);
        Assert.False(search.SemanticUsed);

        host.SetOllamaAvailable(true);
        Assert.Equal(2, await host.MakeDelayedJobsDueAsync());
        executed = await host.DrainAsync();
        Assert.Equal([(JobType.Classify, JobOutcome.Succeeded), (JobType.Embed, JobOutcome.Succeeded)], executed.Order());

        await using var after = await host.DbAsync();
        var completed = await after.Documents.AsNoTracking().SingleAsync(d => d.Id == upload.DocumentId, Ct);
        Assert.Equal((DocumentStatus.Completed, AiStatus.Completed, AiStatus.Completed), (completed.Status, completed.AiStatus, completed.EmbeddingStatus));
    }

    [Fact]
    public async Task AModelThatAnswersTooSlowlyUsesUpAttemptsInsteadOfBlockingTheQueueForever()
    {
        await using var host = await TestHost.StartAsync(postgres, s => s.Ollama.RequestTimeoutSeconds = 10);
        host.Ollama.ChatDelay = TimeSpan.FromMinutes(5);

        var upload = await host.UploadAsync("Rechnung.txt", SampleDocuments.Invoice);
        var executed = await host.DrainAsync();
        Assert.Contains((JobType.Classify, JobOutcome.Retrying), executed);
        Assert.Contains((JobType.Embed, JobOutcome.Succeeded), executed);

        await using var db = await host.DbAsync();
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.DocumentId == upload.DocumentId && j.Type == JobType.Classify, Ct);
        Assert.Equal((JobStatus.Pending, 1), (job.Status, job.Attempts));
        Assert.Contains("nicht innerhalb von 10 Sekunden", job.LastError);
        Assert.True(await host.Get<OllamaClient>().IsAvailableAsync(Ct));
        var document = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == upload.DocumentId, Ct);
        Assert.Equal(DocumentStatus.Searchable, document.Status);
    }

    [Fact]
    public async Task ParallelChangesToTheDocumentDuringTheModelCallDoNotDiscardTheAiResult()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var upload = await host.UploadAsync("Rechnung.txt", SampleDocuments.Invoice);
        // Wie im Betrieb: Embedding-Abgleich oder Benutzer ändern das Dokument, während das Sprachmodell noch rechnet.
        host.Ollama.OnChat = _ => host.ExecuteAsync("UPDATE documents SET updated_at = now() WHERE id = @id", ("id", upload.DocumentId!.Value));

        var executed = await host.DrainAsync();

        Assert.Equal(JobOutcome.Succeeded, Assert.Single(executed, e => e.Type == JobType.Classify).Outcome);
        Assert.Equal(1, host.Ollama.Count("api/chat"));
        await using var db = await host.DbAsync();
        Assert.Equal(1, await db.AiAnalyses.CountAsync(a => a.DocumentId == upload.DocumentId, Ct));
        var document = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == upload.DocumentId, Ct);
        Assert.Equal((AiStatus.Completed, 238.00m, DocumentStatus.Completed), (document.AiStatus, document.AmountGross, document.Status));
    }

    [Fact]
    public async Task EmbeddingsOfPreviousModelsAreRemovedOnlyOnRequestAndTheActiveModelStays()
    {
        await using var host = await TestHost.StartAsync(postgres);
        await host.ImportAndProcessAsync("Rechnung Heizung.txt", SampleDocuments.Invoice);
        var embeddings = host.Get<EmbeddingService>();
        var active = await host.ScalarAsync<int>("SELECT id FROM embedding_models WHERE is_active");
        var activeCount = await host.ScalarAsync<long>("SELECT count(*) FROM document_embeddings WHERE model_id = @m", ("m", active));
        Assert.True(activeCount > 0);
        Assert.Empty(await embeddings.ListInactiveModelsAsync(Ct));

        // Früheres Modell nach einem Modellwechsel: eigene Embeddings samt eigenem HNSW-Index.
        var old = await host.ScalarAsync<int>("INSERT INTO embedding_models (name, dimensions, is_active, created_at) VALUES ('altes-modell', @d, false, now()) RETURNING id",
            ("d", StubOllama.Dimensions));
        await host.ExecuteAsync($"CREATE INDEX ix_document_embeddings_hnsw_m{old} ON document_embeddings USING hnsw ((embedding::vector({StubOllama.Dimensions})) vector_cosine_ops) WHERE model_id = {old}");
        await host.ExecuteAsync("INSERT INTO document_embeddings (chunk_id, document_id, model_id, embedding, created_at) SELECT chunk_id, document_id, @old, embedding, now() FROM document_embeddings WHERE model_id = @m",
            ("old", old), ("m", active));

        Assert.Equal([("altes-modell", activeCount)], await embeddings.ListInactiveModelsAsync(Ct));
        Assert.Equal([("altes-modell", activeCount)], await embeddings.PurgeInactiveModelsAsync(Ct));

        Assert.Equal(0, await host.ScalarAsync<long>("SELECT count(*) FROM document_embeddings WHERE model_id = @old", ("old", old)));
        Assert.Equal(0, await host.ScalarAsync<long>("SELECT count(*) FROM pg_indexes WHERE indexname = @i", ("i", $"ix_document_embeddings_hnsw_m{old}")));
        Assert.Equal(activeCount, await host.ScalarAsync<long>("SELECT count(*) FROM document_embeddings WHERE model_id = @m", ("m", active)));
        Assert.Equal(1, await host.ScalarAsync<long>("SELECT count(*) FROM pg_indexes WHERE indexname = @i", ("i", $"ix_document_embeddings_hnsw_m{active}")));
        Assert.Empty(await embeddings.PurgeInactiveModelsAsync(Ct));

        var search = await host.Get<SearchService>().SearchAsync(new SearchRequest { Query = "Inspektion der Therme" }, Ct);
        Assert.True(search.SemanticUsed);
        Assert.NotEmpty(search.Hits);
    }

    [Fact]
    public async Task AnEmbeddingModelReplacedUnderTheSameNameIsReRegisteredAndTheArchiveReEmbedded()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var id = await host.ImportAndProcessAsync("Rechnung Heizung.txt", SampleDocuments.Invoice);
        var old = await host.ScalarAsync<int>("SELECT id FROM embedding_models WHERE is_active");

        // Gleicher Modellname, aber andere Vektorlänge (z. B. nach „ollama pull“ einer geänderten Version).
        host.Ollama.EmbeddingLength = 32;
        var search = await host.Get<SearchService>().SearchAsync(new SearchRequest { Query = "Wartung der Gasheizung" }, Ct);
        Assert.False(search.SemanticUsed);
        Assert.Equal(id, Assert.Single(search.Hits).Id);

        await Assert.ThrowsAsync<DeferJobException>(() => host.Get<EmbeddingService>().EmbedDocumentAsync(id, true, null, Ct));
        Assert.Equal(0, await host.ScalarAsync<long>("SELECT count(*) FROM embedding_models WHERE id = @old", ("old", old)));
        Assert.Equal(0, await host.ScalarAsync<long>("SELECT count(*) FROM pg_indexes WHERE indexname = @i", ("i", $"ix_document_embeddings_hnsw_m{old}")));

        Assert.Equal(1, await host.Get<EmbeddingService>().SynchronizeAsync(Ct));
        await host.MakeDelayedJobsDueAsync();
        Assert.Contains((JobType.Embed, JobOutcome.Succeeded), await host.DrainAsync());
        Assert.Equal(32, await host.ScalarAsync<int>("SELECT dimensions FROM embedding_models WHERE is_active"));
        search = await host.Get<SearchService>().SearchAsync(new SearchRequest { Query = "Inspektion der Therme" }, Ct);
        Assert.True(search.SemanticUsed);
        Assert.Equal(id, Assert.Single(search.Hits).Id);
    }

    [Fact]
    public async Task AnUnreachableSourceGoesOfflineWithoutMarkingItsFilesMissing()
    {
        await using var host = await TestHost.StartAsync(postgres);
        var root = Path.Combine(host.Get<FileStore>().Options.Sources, "nas");
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "stromvertrag.txt");
        await File.WriteAllTextAsync(file, SampleDocuments.ElectricityContract, Ct);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1)); // fertig geschrieben, sonst wird der Import verschoben
        var created = await host.Get<SourceManager>().CreateAsync(
            new SourceInput("NAS", SourceKind.Reference, root, true, true, false, 60, false, InboxAfterImport.Keep, null, null), Ct);
        Assert.True(created.Success, created.Error);
        var sourceId = created.Id!.Value;
        await host.DrainAsync();

        // NAS nicht eingehängt bzw. Ordner umbenannt – weder der Dateiwächter (Teil-Scan) noch der Voll-Scan markiert etwas als fehlend.
        Directory.Move(root, root + "-umbenannt");
        var scanner = host.Get<SourceScanner>();
        var partial = await scanner.ScanAsync(sourceId, false, ["stromvertrag.txt"], (_, _) => Task.CompletedTask, Ct);
        var full = await scanner.ScanAsync(sourceId, true, null, (_, _) => Task.CompletedTask, Ct);

        Assert.Equal("offline", partial.Warning);
        Assert.Equal("offline", full.Warning);
        await using (var db = await host.DbAsync())
        {
            Assert.Equal(SourceStatus.Offline, (await db.Sources.SingleAsync(s => s.Id == sourceId, Ct)).Status);
            Assert.Equal(LocationStatus.Present, (await db.Locations.SingleAsync(l => l.SourceId == sourceId, Ct)).Status);
            Assert.Equal(1, await db.Documents.CountAsync(d => d.DeletedAt == null, Ct));
        }

        Directory.Move(root + "-umbenannt", root);
        var back = await scanner.ScanAsync(sourceId, true, null, (_, _) => Task.CompletedTask, Ct);

        Assert.True(back.Completed);
        Assert.Equal(0, back.New);
        await using (var db = await host.DbAsync())
            Assert.Equal(SourceStatus.Online, (await db.Sources.SingleAsync(s => s.Id == sourceId, Ct)).Status);
    }
}
