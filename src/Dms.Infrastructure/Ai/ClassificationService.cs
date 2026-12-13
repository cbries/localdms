using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dms.Core.Ai;
using Dms.Core.Domain;
using Dms.Core.Text;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Ocr;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Ai;

/// <summary>
/// KI-Klassifizierung und Feldextraktion: Prompt mit gekapseltem Dokumenttext (optional Seitenbilder), strukturierte
/// JSON-Ausgabe, deterministische Validierung gegen den Text, Korrekturregeln und Übernahme ohne manuelle Angaben zu
/// überschreiben. Jede Analyse wird mit Modell und Prompt-Version protokolliert.
/// </summary>
public sealed class ClassificationService(
    IDbContextFactory<DmsDbContext> dbFactory,
    OllamaClient ollama,
    ModelResolver resolver,
    SettingsService settingsService,
    DocumentFiles files,
    FileStore store,
    ThumbnailService renderer,
    DocumentIndexer indexer,
    Notifier notifier,
    TimeProvider time,
    ILogger<ClassificationService> logger)
{
    public const int ImageEdgePixels = 1280;
    /// <summary>Obergrenze für die Antwortlänge; typische Antworten liegen bei 400–600 Token. Verhindert endloses Generieren nach Kontextüberlauf.</summary>
    public const int MaxOutputTokens = 1536;
    private const int MaxAttempts = 3;
    private const int MaxSaveAttempts = 3;
    private static readonly JsonSerializerOptions ResultJson = new() { PropertyNameCaseInsensitive = true };
    private static readonly string[] NumberProperties = ["amount_gross", "amount_net", "amount_tax", "amount_paid", "labor_costs", "material_costs"];

    public async Task ClassifyAsync(Guid documentId, bool force, Func<string, int?, Task>? report, CancellationToken ct)
    {
        var settings = await settingsService.GetAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var document = await db.Documents.Include(d => d.Tags).FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (document is null || document.DeletedAt is not null) return;

        if (!settings.Ai.Enabled)
        {
            await FinishWithoutAiAsync(db, document, AiStatus.Disabled, StepStatus.Skipped, "KI-Funktionen sind deaktiviert.", ct);
            return;
        }
        if (!force && document.AiStatus == AiStatus.Completed && await StepTracker.IsCurrentAsync(db, documentId, PipelineStep.Classify, ct)) return;
        if (!await ollama.IsAvailableAsync(ct)) throw new DeferJobException(TimeSpan.FromMinutes(2), "Ollama ist nicht erreichbar – die KI-Analyse wird später nachgeholt.");

        var models = await resolver.ResolveAsync(ct);
        if (models.Classification is null)
        {
            await FinishWithoutAiAsync(db, document, AiStatus.Unavailable, StepStatus.Skipped, models.Problem ?? "Kein Sprachmodell verfügbar.", ct);
            return;
        }

        var pages = await db.Pages.AsNoTracking().Where(p => p.DocumentId == documentId).OrderBy(p => p.PageNumber).ToListAsync(ct);
        if (settings.Ai.VisionTranscription && models.Vision is not null && pages.Any(p => p.Quality <= TextQuality.Poor))
        {
            if (report is not null) await report("Schwach erkannte Seiten werden per Bildmodell gelesen …", 10);
            if (await TranscribePoorPagesAsync(db, document, pages, models.Vision, settings, ct) > 0)
                pages = await db.Pages.AsNoTracking().Where(p => p.DocumentId == documentId).OrderBy(p => p.PageNumber).ToListAsync(ct);
        }

        var modelDetails = models.Details(models.Classification);
        var textChars = pages.Sum(p => p.CharCount);
        var imagePages = settings.Ai.UseImagesForPoorText && modelDetails?.SupportsVision == true ? SelectImagePages(pages, document, settings.Ai.MaxVisionPages) : [];
        if (textChars < 20 && imagePages.Count == 0)
        {
            await FinishWithoutAiAsync(db, document, AiStatus.Skipped, StepStatus.Skipped, "Kein auswertbarer Text vorhanden.", ct);
            return;
        }

        var step = await StepTracker.StartAsync(db, documentId, PipelineStep.Classify, ct);
        var watch = Stopwatch.StartNew();
        try
        {
            if (report is not null) await report($"KI-Analyse mit {models.Classification} …", 30);
            var analysis = await RunModelAsync(db, document, pages, imagePages, models.Classification, models, settings, ct);
            if (models.Extraction is not null && !ModelRecommender.SameModel(models.Extraction, models.Classification))
            {
                if (report is not null) await report($"Feldextraktion mit {models.Extraction} …", 60);
                var extractionImages = models.Details(models.Extraction)?.SupportsVision == true ? imagePages : [];
                var extraction = await RunModelAsync(db, document, pages, extractionImages, models.Extraction, models, settings, ct);
                MergeExtractedFacts(analysis.Result, extraction.Result);
                analysis = analysis with
                {
                    Model = $"{analysis.Model} + {extraction.Model}",
                    Notes = [.. analysis.Notes, .. extraction.Notes, $"Datums-, Betrags- und Nummernfelder mit {extraction.Model} extrahiert."],
                };
            }
            // Die Modellantwort kann Minuten dauern. Währenddessen dürfen Nutzer, Vorschaubild- oder Embedding-Jobs das
            // Dokument ändern (Concurrency-Token xmin). Deshalb wird das Ergebnis immer auf den frisch geladenen Stand
            // angewendet und bei einem Konflikt erneut angewendet – ohne das Modell noch einmal zu befragen.
            ValidatedClassification validated;
            var stepId = step.Id;
            for (var attempt = 1; ; attempt++)
            {
                db.ChangeTracker.Clear();
                step = await db.Steps.FirstAsync(s => s.Id == stepId, ct);
                var current = await db.Documents.Include(d => d.Tags).FirstOrDefaultAsync(d => d.Id == documentId, ct);
                if (current is null || current.DeletedAt is not null)
                {
                    await ResetStepAsync(db, step, StepStatus.Skipped, "Dokument wurde während der KI-Analyse gelöscht.");
                    return;
                }
                document = current;
                var context = await BuildValidationContextAsync(db, pages, settings, ct);
                validated = ClassificationValidator.Validate(analysis.Result, context);

                if (validated.Confidence >= settings.Ai.ReviewThreshold)
                {
                    var ruleKeys = await ApplyCorrectionRuleAsync(db, validated, ct);
                    await ApplyAsync(db, document, validated, ruleKeys, ct);
                }
                else
                {
                    validated.Warnings.Add("KI-Sicherheit unter der Übernahmeschwelle: Neue Vorschläge wurden nicht übernommen. Bisherige Angaben bleiben unverändert und sollten geprüft werden.");
                    if (document.ReviewStatus != ReviewStatus.Reviewed) document.ReviewStatus = ReviewStatus.NeedsReview;
                }

                db.AiAnalyses.Add(new AiAnalysis
                {
                    DocumentId = document.Id,
                    Model = analysis.Model,
                    PromptVersion = PromptLibrary.Classification.Version,
                    RawResponse = analysis.Raw,
                    ValidatedResult = JsonSerializer.Serialize(validated, JsonSerializerOptions.Web),
                    Warnings = JsonSerializer.Serialize(validated.Warnings.Concat(analysis.Notes).ToList(), JsonSerializerOptions.Web),
                    Confidence = validated.Confidence,
                    InputChars = analysis.InputChars,
                    UsedImages = analysis.ImageCount > 0,
                    DurationMs = (int)watch.ElapsedMilliseconds,
                    CreatedAt = time.GetUtcNow(),
                });
                document.AiStatus = AiStatus.Completed;
                document.UpdatedAt = time.GetUtcNow();
                StepTracker.Finish(step, StepStatus.Succeeded, analysis.Model, PromptLibrary.Classification.Version,
                    validated.Warnings.Count > 0 ? string.Join(" ", validated.Warnings.Take(3)) : null,
                    new { confidence = validated.Confidence, images = analysis.ImageCount, inputChars = analysis.InputChars, contextWindow = analysis.ContextWindow, attempts = analysis.Attempts });
                DocumentLifecycle.MarkCompletedIfDone(document);
                try
                {
                    await db.SaveChangesAsync(ct);
                    break;
                }
                catch (DbUpdateConcurrencyException) when (attempt < MaxSaveAttempts)
                {
                    logger.LogInformation("Dokument {DocumentId} wurde während der KI-Analyse geändert – Ergebnis wird auf den aktuellen Stand angewendet.", documentId);
                }
            }
            await indexer.RefreshSearchVectorAsync(document.Id, ct);
            await notifier.DocumentChangedAsync(document.Id, "classified", (int)document.Status, ct);
            logger.LogInformation("Dokument {DocumentId} klassifiziert: {Type}/{Category} (Sicherheit {Confidence:P0}, {Model}).",
                document.Id, validated.DocumentTypeKey, validated.CategoryKey, validated.Confidence, analysis.Model);
        }
        catch (OllamaUnavailableException ex)
        {
            await ResetStepAsync(db, step, StepStatus.Pending, ex.Message);
            throw new DeferJobException(TimeSpan.FromMinutes(2), ex.Message);
        }
        catch (OllamaModelMissingException ex)
        {
            resolver.Invalidate();
            ollama.InvalidateCaches();
            db.ChangeTracker.Clear();
            await ResetStepAsync(db, step, StepStatus.Skipped, ex.Message);
            await using var fresh = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            var doc = await fresh.Documents.FirstAsync(d => d.Id == documentId, CancellationToken.None);
            await FinishWithoutAiAsync(fresh, doc, AiStatus.Unavailable, StepStatus.Skipped, ex.Message, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DeferJobException)
        {
            await ResetStepAsync(db, step, StepStatus.Failed, ex.Message);
            throw;
        }
    }

    /// <summary>Wird nach endgültigem Fehlschlag aufgerufen: KI-Status auf Fehler, Dokument bleibt durchsuchbar.</summary>
    public async Task MarkFailedAsync(Guid documentId, string error, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var document = await db.Documents.FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (document is null) return;
        document.AiStatus = AiStatus.Failed;
        document.UpdatedAt = time.GetUtcNow();
        await StepTracker.RecordAsync(db, documentId, PipelineStep.Classify, StepStatus.Failed, null, PromptLibrary.Classification.Version, error, 0, ct);
        DocumentLifecycle.MarkCompletedIfDone(document);
        await db.SaveChangesAsync(ct);
        await notifier.DocumentChangedAsync(documentId, "ai-failed", (int)document.Status, ct);
    }

    private sealed record ModelAnalysis(ClassificationResult Result, string Raw, string Model, int InputChars, int ImageCount, int ContextWindow, int Attempts, List<string> Notes);

    /// <summary>Übernimmt Fakten (Daten, Beträge, Nummern) aus dem Ergebnis des separaten Extraktionsmodells.</summary>
    internal static void MergeExtractedFacts(ClassificationResult target, ClassificationResult facts)
    {
        target.DocumentDate = facts.DocumentDate ?? target.DocumentDate;
        target.InvoiceDate = facts.InvoiceDate ?? target.InvoiceDate;
        target.ServiceDate = facts.ServiceDate ?? target.ServiceDate;
        target.ServicePeriod = facts.ServicePeriod ?? target.ServicePeriod;
        target.DueDate = facts.DueDate ?? target.DueDate;
        target.PaymentDate = facts.PaymentDate ?? target.PaymentDate;
        target.ContractEnd = facts.ContractEnd ?? target.ContractEnd;
        target.InvoiceNumber = facts.InvoiceNumber ?? target.InvoiceNumber;
        target.ContractNumber = facts.ContractNumber ?? target.ContractNumber;
        target.CustomerNumber = facts.CustomerNumber ?? target.CustomerNumber;
        target.AmountGross = facts.AmountGross ?? target.AmountGross;
        target.AmountNet = facts.AmountNet ?? target.AmountNet;
        target.AmountTax = facts.AmountTax ?? target.AmountTax;
        target.AmountPaid = facts.AmountPaid ?? target.AmountPaid;
        target.LaborCosts = facts.LaborCosts ?? target.LaborCosts;
        target.MaterialCosts = facts.MaterialCosts ?? target.MaterialCosts;
        target.Currency = facts.Currency ?? target.Currency;
        target.Iban = facts.Iban ?? target.Iban;
        target.Recipient ??= facts.Recipient;
        target.Correspondent ??= facts.Correspondent;
    }

    private async Task<ModelAnalysis> RunModelAsync(DmsDbContext db, Document document, IReadOnlyList<DocumentPage> pages, IReadOnlyList<int> imagePages,
        string model, ResolvedModels models, DmsSettings settings, CancellationToken ct)
    {
        var catalogs = await LoadCatalogsAsync(db, ct);
        var schema = ClassificationSchema.Build(catalogs.Types.Select(t => t.Key).ToList(), catalogs.Categories.Select(c => c.Key).ToList(),
            Catalog.TaxCategories.Select(t => t.Key).ToList());
        var system = PromptLibrary.Classification.Render(new Dictionary<string, string>
        {
            ["document_types"] = string.Join(", ", catalogs.Types.Select(t => $"{t.Key} ({t.Name})")),
            ["categories"] = string.Join(", ", catalogs.Categories.Select(c => $"{c.Key} ({c.Name})")),
            ["tax_categories"] = string.Join(", ", Catalog.TaxCategories.Select(t => $"{t.Key} ({t.Name})")) + $", {ClassificationSchema.NoTaxCategory}",
            ["today"] = DateOnly.FromDateTime(time.GetLocalNow().DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        });

        var images = await RenderImagesAsync(db, document, imagePages, ct);
        var maxChars = Math.Max(2000, settings.Ai.MaxInputChars);
        var notes = new List<string>();
        var details = models.Details(model);
        var maxContext = Math.Max(settings.Ollama.ContextWindow, settings.Ollama.MaxContextWindow);
        if (details?.ContextLength is > 0) maxContext = Math.Min(maxContext, details.ContextLength.Value);

        string? retryHint = null;
        int contextWindow = 0;
        var schemaJson = schema.ToJsonString();
        var fixedTokens = TokenEstimator.Estimate(system) + TokenEstimator.Estimate(schemaJson) + images.Count * 1100 + MaxOutputTokens + 256;
        // Zeichenbudget, das selbst im größten erlaubten Kontextfenster sicher Platz lässt (Fließtext ≈ 2,5 Zeichen je Token
        // in der vorsichtigen Schätzung); Kontoauszüge mit vielen Ziffern brauchen deutlich mehr Token je Zeichen.
        var inputBudgetChars = Math.Max(2000, (int)((maxContext - fixedTokens) * 2.5));
        if (inputBudgetChars < maxChars)
        {
            maxChars = inputBudgetChars;
            notes.Add($"Eingabetext auf {maxChars:N0} Zeichen begrenzt, damit er in das Kontextfenster von {maxContext} Token passt.");
        }
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var (documentText, truncated) = BuildDocumentText(pages, maxChars);
            if (truncated && attempt == 1) notes.Add($"Dokumenttext für die Analyse auf {maxChars:N0} Zeichen gekürzt.");
            var user = new StringBuilder()
                .AppendLine($"Seitenanzahl: {Math.Max(document.PageCount, pages.Count)}");
            if (images.Count > 0)
                user.AppendLine($"Beigefügt sind Bilder der Seiten {string.Join(", ", imagePages.Take(images.Count))}, weil der erkannte Text unvollständig sein kann.");
            user.AppendLine().Append(PromptSafety.EncloseDocument(documentText.Length > 0 ? documentText : "[Kein Text erkannt – siehe Seitenbilder]"));
            if (retryHint is not null) user.AppendLine().AppendLine().Append(retryHint);

            var estimatedTokens = TokenEstimator.Estimate(system) + TokenEstimator.Estimate(user.ToString()) + TokenEstimator.Estimate(schemaJson)
                                  + images.Count * 1100 + MaxOutputTokens;
            contextWindow = Math.Max(contextWindow, Math.Clamp(RoundUp(estimatedTokens, 2048), settings.Ollama.ContextWindow, Math.Max(settings.Ollama.ContextWindow, maxContext)));

            var result = await ollama.ChatAsync(new ChatRequest(model,
            [
                new ChatMessage("system", system),
                new ChatMessage("user", user.ToString(), images.Count > 0 ? images : null),
            ])
            {
                Format = schema,
                ContextWindow = contextWindow,
                Temperature = 0,
                MaxTokens = MaxOutputTokens,
            }, ct);

            // Füllt Prompt plus Antwort das Fenster, hat Ollama den Kontext „verschoben“ und dabei die Anweisungen verworfen –
            // die Antwort ist dann wertlos, auch wenn sie syntaktisch vollständig aussieht.
            var promptTokens = result.PromptTokens ?? estimatedTokens;
            var contextShifted = promptTokens >= contextWindow - 32 || promptTokens + (result.EvalTokens ?? 0) >= contextWindow - 16;
            if (contextShifted || result.Truncated)
            {
                if (contextShifted && contextWindow < maxContext)
                {
                    contextWindow = Math.Min(maxContext, Math.Max(contextWindow * 2, RoundUp(promptTokens + MaxOutputTokens + 512, 2048)));
                    notes.Add($"Kontextfenster auf {contextWindow} Token vergrößert.");
                }
                else if (contextShifted || attempt > 1)
                {
                    maxChars = Math.Max(2000, Math.Min(maxChars, pages.Sum(p => p.CharCount)) / 2);
                    notes.Add(contextShifted
                        ? $"Kontextfenster überlaufen – Eingabetext auf {maxChars:N0} Zeichen reduziert."
                        : $"Antwort abgeschnitten – Eingabetext auf {maxChars:N0} Zeichen reduziert.");
                }
                else
                {
                    notes.Add("Antwort abgeschnitten – erneuter Versuch mit Bitte um eine kompakte Antwort.");
                }
                retryHint = "Die vorige Antwort war unvollständig. Antworte erneut mit einem vollständigen, kompakten JSON-Objekt gemäß Schema; fasse dich bei summary und notes kurz.";
                logger.LogWarning("KI-Antwort für {DocumentId} unvollständig (Versuch {Attempt}, Prompt {PromptTokens} Token, Antwort {EvalTokens} Token, Kontext {Context}).",
                    document.Id, attempt, result.PromptTokens, result.EvalTokens, contextWindow);
                continue;
            }

            var parsed = TryParse(result.Content);
            if (parsed is null)
            {
                retryHint = "Die vorige Antwort war kein gültiges JSON. Antworte ausschließlich mit einem vollständigen JSON-Objekt gemäß Schema.";
                logger.LogWarning("Ungültige KI-Antwort für {DocumentId} (Versuch {Attempt}).", document.Id, attempt);
                continue;
            }
            return new ModelAnalysis(parsed, TextNormalizer.Truncate(result.Content, 20000), model, Math.Min(maxChars, pages.Sum(p => p.CharCount)), images.Count, contextWindow, attempt, notes);
        }
        throw new InvalidOperationException($"Das Modell {model} lieferte nach {MaxAttempts} Versuchen kein gültiges Ergebnis.");
    }

    /// <summary>Wandelt die Modellantwort robust in ein Ergebnis um (Codeblöcke, Zahlen als Text, Tags als Text).</summary>
    internal static ClassificationResult? TryParse(string content)
    {
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        JsonObject? node;
        try
        {
            node = JsonNode.Parse(content[start..(end + 1)]) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
        if (node is null) return null;
        foreach (var key in NumberProperties)
        {
            if (node[key] is JsonValue value && value.TryGetValue<string>(out var text))
                node[key] = AmountParser.TryParse(text, out var amount) ? JsonValue.Create(amount) : null;
        }
        if (node["tax_year"] is JsonValue year && year.TryGetValue<string>(out var yearText))
            node["tax_year"] = int.TryParse(yearText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? JsonValue.Create(y) : null;
        if (node["confidence"] is JsonValue conf && conf.TryGetValue<string>(out var confText))
            node["confidence"] = double.TryParse(confText.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? JsonValue.Create(c) : null;
        if (node["tax_relevant"] is JsonValue tax && tax.TryGetValue<string>(out var taxText))
            node["tax_relevant"] = JsonValue.Create(taxText.Trim().ToLowerInvariant() is "true" or "ja" or "yes");
        foreach (var key in new[] { "tags", "uncertain_fields" })
        {
            if (node[key] is JsonValue list && list.TryGetValue<string>(out var listText))
            {
                var array = new JsonArray();
                foreach (var item in listText.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) array.Add(item);
                node[key] = array;
            }
        }
        try
        {
            return node.Deserialize<ClassificationResult>(ResultJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Seitentext mit Seitenmarkern; bei Überlänge Anfang (75 %) und Ende (25 %) – Summen stehen oft auf der letzten Seite.</summary>
    internal static (string Text, bool Truncated) BuildDocumentText(IReadOnlyList<DocumentPage> pages, int maxChars)
    {
        var parts = pages.Where(p => !string.IsNullOrWhiteSpace(p.Text)).Select(p => (p.PageNumber, Text: $"--- Seite {p.PageNumber} ---\n{p.Text.Trim()}\n")).ToList();
        var total = parts.Sum(p => p.Text.Length);
        if (total <= maxChars) return (string.Concat(parts.Select(p => p.Text)), false);

        var headBudget = (int)(maxChars * 0.75);
        var tailBudget = maxChars - headBudget;
        var head = new StringBuilder();
        var headIndex = 0;
        for (; headIndex < parts.Count && head.Length < headBudget; headIndex++)
        {
            var remaining = headBudget - head.Length;
            head.Append(parts[headIndex].Text.Length <= remaining ? parts[headIndex].Text : parts[headIndex].Text[..remaining] + " […]\n");
        }
        var tail = new List<string>();
        var tailLength = 0;
        for (var i = parts.Count - 1; i >= headIndex && tailLength < tailBudget; i--)
        {
            var text = parts[i].Text;
            var remaining = tailBudget - tailLength;
            if (text.Length > remaining) text = $"--- Seite {parts[i].PageNumber} (Ende) ---\n[…] " + text[^Math.Max(0, remaining - 40)..];
            tail.Insert(0, text);
            tailLength += text.Length;
        }
        var skipped = parts.Count - headIndex - tail.Count;
        var marker = skipped > 0 ? $"\n[… {skipped} Seite(n) ausgelassen …]\n\n" : "\n";
        return (head + marker + string.Concat(tail), true);
    }

    private static List<int> SelectImagePages(IReadOnlyList<DocumentPage> pages, Document document, int maxPages)
    {
        maxPages = Math.Clamp(maxPages, 0, SettingLimits.MaxVisionPagesMax);
        if (maxPages == 0) return [];
        if (pages.Count == 0 || pages.All(p => p.CharCount == 0))
            return Enumerable.Range(1, Math.Min(maxPages, Math.Max(1, document.PageCount))).ToList();
        return pages.Where(p => p.Quality <= TextQuality.Poor).Select(p => p.PageNumber).Order().Take(maxPages).ToList();
    }

    private async Task<List<string>> RenderImagesAsync(DmsDbContext db, Document document, IReadOnlyList<int> pageNumbers, CancellationToken ct)
    {
        var images = new List<string>();
        if (pageNumbers.Count == 0) return images;
        if (document.Format == FileFormat.Image && document.MimeType is "image/jpeg" or "image/png" && document.SizeBytes < 8 * 1024 * 1024)
        {
            var original = await files.ResolveOriginalAsync(db, document, ct);
            if (original is not null)
            {
                images.Add(Convert.ToBase64String(await File.ReadAllBytesAsync(original, ct)));
                return images;
            }
        }
        var pdf = await files.ResolveViewPdfAsync(db, document, ct);
        if (pdf is null) return images;
        var workDir = store.CreateTempDirectory("vision");
        try
        {
            foreach (var page in pageNumbers)
            {
                var png = await renderer.RenderPageAsync(pdf, page, ImageEdgePixels, Path.Combine(workDir, $"p{page}"), ct);
                if (png is not null) images.Add(Convert.ToBase64String(await File.ReadAllBytesAsync(png, ct)));
            }
        }
        finally
        {
            store.TryDeleteDirectory(workDir);
        }
        return images;
    }

    /// <summary>Liest schwach erkannte Seiten mit dem Bildmodell und übernimmt den Text, wenn er besser ist als die OCR.</summary>
    private async Task<int> TranscribePoorPagesAsync(DmsDbContext db, Document document, IReadOnlyList<DocumentPage> pages, string visionModel, DmsSettings settings, CancellationToken ct)
    {
        var targets = pages.Where(p => p.Quality <= TextQuality.Poor).Select(p => p.PageNumber).Take(Math.Clamp(settings.Ai.MaxVisionPages, SettingLimits.MaxVisionPagesMin, SettingLimits.MaxVisionPagesMax)).ToList();
        if (targets.Count == 0) return 0;
        var improved = 0;
        foreach (var pageNumber in targets)
        {
            var images = await RenderImagesAsync(db, document, [pageNumber], ct);
            if (images.Count == 0) continue;
            var request = new ChatRequest(visionModel, [new ChatMessage("user", PromptLibrary.VisionTranscription.Text, images)]) { Temperature = 0 };
            var result = await ollama.ChatAsync(request, ct);
            var text = TextNormalizer.CleanExtractedText(result.Content);
            var page = await db.Pages.FirstAsync(p => p.DocumentId == document.Id && p.PageNumber == pageNumber, ct);
            var before = TextQualityAnalyzer.Analyze(page.Text);
            var after = TextQualityAnalyzer.Analyze(text);
            if (after.Quality <= before.Quality && after.Words <= before.Words) continue;
            page.Text = text;
            page.Source = PageTextSource.Vision;
            page.Quality = after.Quality;
            page.CharCount = text.Length;
            page.WordCount = after.Words;
            improved++;
        }
        if (improved > 0)
        {
            await db.SaveChangesAsync(ct);
            await indexer.RechunkAsync(db, document.Id, ct);
            await StepTracker.RecordAsync(db, document.Id, PipelineStep.Ocr, StepStatus.Succeeded, visionModel, PromptLibrary.VisionTranscription.Version,
                $"{improved} Seite(n) per Bildmodell transkribiert.", 0, ct);
            // Über das verfolgte Dokument statt per SQL: ein Roh-UPDATE würde dessen Concurrency-Token veralten lassen.
            if (document.EmbeddingStatus == AiStatus.Completed) document.EmbeddingStatus = AiStatus.Pending;
            await db.SaveChangesAsync(ct);
        }
        return improved;
    }

    private sealed record Catalogs(List<DocumentType> Types, List<Category> Categories);

    private static async Task<Catalogs> LoadCatalogsAsync(DmsDbContext db, CancellationToken ct) => new(
        await db.DocumentTypes.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.SortOrder).ThenBy(t => t.Name).ToListAsync(ct),
        await db.Categories.AsNoTracking().Where(c => c.IsActive).OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToListAsync(ct));

    private async Task<ValidationContext> BuildValidationContextAsync(DmsDbContext db, IReadOnlyList<DocumentPage> pages, DmsSettings settings, CancellationToken ct)
    {
        var catalogs = await LoadCatalogsAsync(db, ct);
        return new ValidationContext(
            pages.Select(p => new PageText(p.PageNumber, p.Text)).ToList(),
            catalogs.Types.Select(t => new CatalogEntry(t.Key, t.Name, t.Icon, t.Color, t.Description)).ToList(),
            catalogs.Categories.Select(c => new CatalogEntry(c.Key, c.Name, c.Icon, c.Color, c.Description)).ToList(),
            Catalog.TaxCategories,
            DateOnly.FromDateTime(time.GetLocalNow().DateTime),
            settings.Ai.ReviewThreshold);
    }

    /// <summary>Gelernte Regeln (Absender [+ Typ] → Kategorie/Typ/Tags/Steuerkategorie) haben Vorrang vor dem Modell.</summary>
    private static async Task<HashSet<string>> ApplyCorrectionRuleAsync(DmsDbContext db, ValidatedClassification validated, CancellationToken ct)
    {
        var keys = new HashSet<string>();
        if (string.IsNullOrWhiteSpace(validated.Correspondent)) return keys;
        var nameKey = TextNormalizer.NameKey(validated.Correspondent);
        var rules = await db.CorrectionRules.Where(r => r.IsActive && r.CorrespondentKey == nameKey).ToListAsync(ct);
        var best = CorrectionRuleMatcher.FindBest(
            rules.Select(r => new CorrectionRuleData(r.Id, r.CorrespondentKey, r.DocumentTypeKey, r.SetCategoryKey, r.SetDocumentTypeKey, r.AddTags, r.SetTaxCategoryKey, r.CreatedAt)),
            validated.Correspondent, validated.DocumentTypeKey);
        if (best is null) return keys;
        var rule = rules.First(r => r.Id == best.Id);
        if (rule.SetDocumentTypeKey is not null) { validated.DocumentTypeKey = rule.SetDocumentTypeKey; keys.Add(FieldKeys.DocumentType); }
        if (rule.SetCategoryKey is not null) { validated.CategoryKey = rule.SetCategoryKey; keys.Add(FieldKeys.Category); }
        if (rule.SetTaxCategoryKey is not null)
        {
            validated.TaxRelevant = true;
            validated.TaxCategoryKey = rule.SetTaxCategoryKey;
            keys.Add(FieldKeys.TaxCategory);
        }
        foreach (var tag in rule.AddTags.Where(t => !validated.Tags.Any(x => TextNormalizer.NameKey(x) == TextNormalizer.NameKey(t))))
        {
            validated.Tags.Add(tag);
            keys.Add(FieldKeys.Tags);
        }
        ReplaceField(validated, FieldKeys.DocumentType, validated.DocumentTypeKey);
        ReplaceField(validated, FieldKeys.Category, validated.CategoryKey);
        if (validated.Tags.Count > 0) ReplaceField(validated, FieldKeys.Tags, string.Join(", ", validated.Tags));
        if (validated.TaxCategoryKey is not null) ReplaceField(validated, FieldKeys.TaxCategory, validated.TaxCategoryKey);
        validated.Warnings.Add($"Korrekturregel für \"{rule.CorrespondentName}\" angewendet.");
        rule.TimesApplied++;
        return keys;
    }

    private static void ReplaceField(ValidatedClassification validated, string key, string value)
    {
        var index = validated.Fields.FindIndex(f => f.Key == key);
        var field = new ValidatedField(key, value, EvidenceStatus.Verified, null, null, "Aus Korrekturregel");
        if (index >= 0) validated.Fields[index] = validated.Fields[index] with { Value = value };
        else validated.Fields.Add(field);
    }

    /// <summary>Überträgt das validierte Ergebnis auf das Dokument. Gesperrte (manuell bearbeitete) Felder bleiben unverändert.</summary>
    private async Task ApplyAsync(DmsDbContext db, Document document, ValidatedClassification validated, HashSet<string> ruleKeys, CancellationToken ct)
    {
        var locked = new HashSet<string>(document.LockedFields, StringComparer.OrdinalIgnoreCase);
        var existing = await db.Fields.Where(f => f.DocumentId == document.Id).ToDictionaryAsync(f => f.Key, ct);
        bool Free(string key) => !locked.Contains(key)
            && (!existing.TryGetValue(key, out var field) || field.Origin != FieldOrigin.User && !field.IsConfirmed);
        bool ReplaceableRejected(string key) => Free(key) && validated.RejectedKeys.Contains(key)
            && existing.TryGetValue(key, out var field) && field.Origin is FieldOrigin.Ai or FieldOrigin.Rule && !field.IsConfirmed;

        if (ReplaceableRejected(FieldKeys.Title)) document.Title = DocumentLifecycle.TitleFromFileName(document.OriginalFileName);
        if (ReplaceableRejected(FieldKeys.Summary)) document.Summary = null;
        if (ReplaceableRejected(FieldKeys.Correspondent)) document.CorrespondentId = null;
        if (ReplaceableRejected(FieldKeys.Recipient)) document.Recipient = null;

        if (Free(FieldKeys.Title) && !string.IsNullOrWhiteSpace(validated.Title)) document.Title = TextNormalizer.Truncate(validated.Title, 300);
        if (Free(FieldKeys.DocumentType))
            document.DocumentTypeId = (await db.DocumentTypes.FirstOrDefaultAsync(t => t.Key == validated.DocumentTypeKey, ct))?.Id ?? document.DocumentTypeId;
        if (Free(FieldKeys.Category))
            document.CategoryId = (await db.Categories.FirstOrDefaultAsync(c => c.Key == validated.CategoryKey, ct))?.Id ?? document.CategoryId;
        if (Free(FieldKeys.Correspondent) && validated.Correspondent is not null)
            document.CorrespondentId = (await CatalogStore.GetOrCreateCorrespondentAsync(db, validated.Correspondent, ct))?.Id ?? document.CorrespondentId;
        if (Free(FieldKeys.Recipient) && validated.Recipient is not null) document.Recipient = TextNormalizer.Truncate(validated.Recipient, 300);
        if (Free(FieldKeys.Summary) && validated.Summary is not null) document.Summary = validated.Summary;
        if (Free(FieldKeys.DocumentDate) && validated.DocumentDate is not null) document.DocumentDate = validated.DocumentDate;
        if (Free(FieldKeys.AmountGross) && validated.AmountGross is not null)
        {
            document.AmountGross = validated.AmountGross;
            document.Currency = validated.Currency ?? document.Currency ?? "EUR";
        }
        if (Free(FieldKeys.TaxRelevant) && document.TaxRelevance is not (TaxRelevance.Confirmed or TaxRelevance.Rejected))
        {
            document.TaxRelevance = validated.TaxRelevant ? TaxRelevance.Potential : TaxRelevance.None;
            document.TaxCategoryKey = validated.TaxRelevant ? validated.TaxCategoryKey : null;
            document.TaxYear = validated.TaxRelevant ? validated.TaxYear ?? validated.DocumentDate?.Year : null;
        }

        if (Free(FieldKeys.Tags))
        {
            var wanted = new List<Tag>();
            foreach (var name in validated.Tags)
                if (await CatalogStore.GetOrCreateTagAsync(db, name, ct) is { } tag && wanted.All(t => t.Id != tag.Id)) wanted.Add(tag);
            foreach (var stale in document.Tags.Where(t => t.Origin is FieldOrigin.Ai or FieldOrigin.Rule && wanted.All(w => w.Id != t.TagId)).ToList())
                document.Tags.Remove(stale);
            foreach (var tag in wanted.Where(w => document.Tags.All(t => t.TagId != w.Id)))
                document.Tags.Add(new DocumentTag { DocumentId = document.Id, TagId = tag.Id, Origin = ruleKeys.Contains(FieldKeys.Tags) ? FieldOrigin.Rule : FieldOrigin.Ai });
        }

        var now = time.GetUtcNow();
        foreach (var field in validated.Fields)
        {
            if (existing.TryGetValue(field.Key, out var current) && (current.Origin == FieldOrigin.User || current.IsConfirmed)) continue;
            if (locked.Contains(field.Key) && current is not null) continue;
            if (current is null)
            {
                current = new DocumentField { DocumentId = document.Id, Key = field.Key };
                db.Fields.Add(current);
                existing[field.Key] = current;
            }
            current.Value = TextNormalizer.Truncate(field.Value, 2000);
            current.Origin = ruleKeys.Contains(field.Key) ? FieldOrigin.Rule : FieldOrigin.Ai;
            current.EvidenceStatus = field.Status;
            current.PageNumber = field.Page;
            current.Evidence = field.Evidence is null ? null : TextNormalizer.Truncate(field.Evidence, 500);
            current.Note = field.Note;
            current.UpdatedAt = now;
            current.UpdatedByUserId = null;
        }
        var produced = validated.Fields.Select(f => f.Key).ToHashSet();
        foreach (var stale in existing.Values.Where(f => f.Origin is FieldOrigin.Ai or FieldOrigin.Rule && !f.IsConfirmed && !produced.Contains(f.Key)))
            db.Fields.Remove(stale);

        if (validated.CategorySuggestion is not null)
            MergeMetadata(document, "categorySuggestion", validated.CategorySuggestion);
        if (document.ReviewStatus != ReviewStatus.Reviewed)
            document.ReviewStatus = validated.NeedsReview ? ReviewStatus.NeedsReview : ReviewStatus.New;
    }

    private static void MergeMetadata(Document document, string key, string value)
    {
        JsonObject node;
        try { node = JsonNode.Parse(document.Metadata) as JsonObject ?? []; }
        catch (JsonException) { node = []; }
        node[key] = value;
        document.Metadata = node.ToJsonString();
    }

    private async Task FinishWithoutAiAsync(DmsDbContext db, Document document, AiStatus status, StepStatus stepStatus, string message, CancellationToken ct)
    {
        document.AiStatus = status;
        document.UpdatedAt = time.GetUtcNow();
        await StepTracker.RecordAsync(db, document.Id, PipelineStep.Classify, stepStatus, null, null, message, 0, ct);
        DocumentLifecycle.MarkCompletedIfDone(document);
        await db.SaveChangesAsync(ct);
        await notifier.DocumentChangedAsync(document.Id, "ai-skipped", (int)document.Status, ct);
    }

    private static async Task ResetStepAsync(DmsDbContext db, DocumentStep step, StepStatus status, string message)
    {
        try
        {
            StepTracker.Finish(step, status, message: message);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // Der Schrittstatus ist nur informativ; der Job-Status ist maßgeblich.
        }
    }

    private static int RoundUp(int value, int multiple) => (value + multiple - 1) / multiple * multiple;
}

public sealed class ClassifyHandler(ClassificationService service) : IJobHandler
{
    public JobType Type => JobType.Classify;

    public Task HandleAsync(JobExecutionContext context, CancellationToken ct) =>
        service.ClassifyAsync(context.DocumentId, context.Force, (message, percent) => context.ReportAsync(message, percent, ct), ct);

    public Task OnFailedAsync(JobExecutionContext context, string error, CancellationToken ct) =>
        context.Job.DocumentId is { } id ? service.MarkFailedAsync(id, error, ct) : Task.CompletedTask;
}
