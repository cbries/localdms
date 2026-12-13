using System.Globalization;
using System.Text.RegularExpressions;
using Dms.Core.Ai;
using Dms.Core.Domain;
using Dms.Core.Text;
using Dms.Infrastructure.Ai;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Events;
using Dms.Infrastructure.Jobs;
using Dms.Infrastructure.Settings;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Processing;

public enum ReprocessScope { Full, Ocr, OcrReview, Classify, Embed, Thumbnail }

/// <summary>Manuelle Änderung von Metadaten. Schlüssel sind <see cref="FieldKeys"/>; ein leerer Wert entfernt das Feld.</summary>
public sealed record DocumentEdit(Dictionary<string, string?> Values, bool RememberRule = false);

public sealed record EditResult(bool Success, string? Error = null, IReadOnlyList<string>? Changed = null, bool RuleCreated = false)
{
    public static EditResult Fail(string error) => new(false, error);
}

/// <summary>
/// Benutzeraktionen auf Dokumenten: Neuverarbeitung, Metadatenpflege (mit Sperre gegen KI-Überschreibung und optionaler Lernregel),
/// Prüfstatus, Steuerentscheidungen und Papierkorb. Wird von Web und Worker gemeinsam genutzt.
/// </summary>
public sealed partial class DocumentCommands(
    IDbContextFactory<DmsDbContext> dbFactory,
    JobQueue queue,
    SettingsService settingsService,
    OllamaClient ollama,
    ModelResolver resolver,
    DocumentIndexer indexer,
    FileStore store,
    Notifier notifier,
    TimeProvider time,
    ILogger<DocumentCommands> logger)
{
    public const string NotesKey = "notes";

    public static bool IsEditable(string key) => key == NotesKey || FieldKeys.Labels.ContainsKey(key);

    public Task<int> ReprocessAsync(IReadOnlyCollection<Guid> ids, ReprocessScope scope, CancellationToken ct) =>
        ReprocessAsync(ids, scope, JobPriority.Manual, repeatAfterRunning: false, ct);

    private async Task<int> ReprocessAsync(IReadOnlyCollection<Guid> ids, ReprocessScope scope, int priority, bool repeatAfterRunning, CancellationToken ct)
    {
        if (ids.Count == 0) return 0;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var documents = await db.Documents.Where(d => ids.Contains(d.Id) && d.DeletedAt == null).ToListAsync(ct);
        var requests = new List<EnqueueRequest>();
        foreach (var document in documents)
        {
            switch (scope)
            {
                case ReprocessScope.Full:
                    requests.Add(new EnqueueRequest(JobType.Extract, document.Id, Priority: JobPriority.Manual, Payload: new JobPayload { Force = true }));
                    break;
                case ReprocessScope.Ocr:
                    requests.Add(new EnqueueRequest(JobType.Extract, document.Id, Priority: JobPriority.Manual, Payload: new JobPayload { Force = true, Reason = "ocr" }));
                    break;
                case ReprocessScope.OcrReview:
                {
                    if (document.Format is not (FileFormat.Pdf or FileFormat.Image)) break;
                    var pages = await db.Pages.AsNoTracking()
                        .Where(p => p.DocumentId == document.Id && p.Source == PageTextSource.Ocr
                                    && (p.OcrConfidence == null || p.OcrConfidence < OcrQualityRules.LowConfidenceThreshold))
                        .OrderBy(p => p.PageNumber).Select(p => p.PageNumber).ToListAsync(ct);
                    if (pages.Count > 0)
                    {
                        requests.Add(new EnqueueRequest(JobType.Extract, document.Id, Priority: JobPriority.Manual,
                            Payload: new JobPayload { Force = true, Reason = "ocr-review", Pages = pages, ForceTesseract = true }));
                    }
                    break;
                }
                case ReprocessScope.Classify:
                    document.AiStatus = AiStatus.Pending;
                    if (document.Status == DocumentStatus.Completed) document.Status = DocumentStatus.Searchable;
                    requests.Add(new EnqueueRequest(JobType.Classify, document.Id, Priority: priority,
                        Payload: new JobPayload { Force = true }, RepeatAfterRunning: repeatAfterRunning));
                    break;
                case ReprocessScope.Embed:
                    document.EmbeddingStatus = AiStatus.Pending;
                    if (document.Status == DocumentStatus.Completed) document.Status = DocumentStatus.Searchable;
                    requests.Add(new EnqueueRequest(JobType.Embed, document.Id, Priority: JobPriority.Manual, Payload: new JobPayload { Force = true }));
                    break;
                case ReprocessScope.Thumbnail:
                    requests.Add(new EnqueueRequest(JobType.Thumbnail, document.Id, Priority: JobPriority.Manual, Payload: new JobPayload { Force = true }));
                    break;
            }
        }
        await db.SaveChangesAsync(ct);
        if (requests.Count == 0) return 0;
        var queuedIds = requests.Select(r => r.DocumentId).ToHashSet();
        await queue.EnqueueManyAsync(requests, ct);
        foreach (var document in documents.Where(d => queuedIds.Contains(d.Id)))
            await notifier.DocumentChangedAsync(document.Id, "queued", (int)document.Status, ct);
        return requests.Count;
    }

    /// <summary>Plant für alle Dokumente außerhalb des Papierkorbs eine erneute KI-Analyse ein.</summary>
    public async Task<int> ReprocessAllAiAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = db.Documents.AsNoTracking().Where(d => d.DeletedAt == null).OrderBy(d => d.Id)
            .Select(d => d.Id).AsAsyncEnumerable();
        var batch = new List<Guid>(500);
        var count = 0;
        await foreach (var id in ids.WithCancellation(ct))
        {
            batch.Add(id);
            if (batch.Count < 500) continue;
            count += await ReprocessAsync(batch, ReprocessScope.Classify, JobPriority.Background, repeatAfterRunning: true, ct);
            batch.Clear();
        }
        count += await ReprocessAsync(batch, ReprocessScope.Classify, JobPriority.Background, repeatAfterRunning: true, ct);
        return count;
    }

    /// <summary>
    /// Holt KI-Analysen nach, die mangels Modell, bei abgeschalteter KI oder nach einem Absturz nicht stattgefunden haben.
    /// Läuft periodisch im Worker; begrenzt auf 2000 Dokumente pro Durchlauf.
    /// </summary>
    public async Task<int> RequeueAiBacklogAsync(CancellationToken ct)
    {
        var settings = await settingsService.GetAsync(ct);
        if (!settings.Ai.Enabled || !settings.Ai.AutoClassify) return 0;
        if (!await ollama.IsAvailableAsync(ct)) return 0;
        var models = await resolver.ResolveAsync(ct);
        if (models.Classification is null) return 0;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await db.Database.SqlQuery<Guid>($"""
            SELECT d.id AS "Value" FROM documents d
            WHERE d.deleted_at IS NULL AND d.status IN ({(int)DocumentStatus.Searchable}, {(int)DocumentStatus.Completed})
              AND (d.ai_status IN ({(int)AiStatus.Disabled}, {(int)AiStatus.Unavailable})
                   OR (d.ai_status = {(int)AiStatus.Pending} AND d.updated_at < now() - interval '10 minutes'))
              AND NOT EXISTS (SELECT 1 FROM processing_jobs j WHERE j.document_id = d.id AND j.type = {(int)JobType.Classify} AND j.status IN (0, 1))
              AND EXISTS (SELECT 1 FROM document_pages p WHERE p.document_id = d.id AND p.char_count > 0)
            ORDER BY d.imported_at DESC
            LIMIT 2000
            """).ToListAsync(ct);
        if (ids.Count == 0) return 0;
        await db.Documents.Where(d => ids.Contains(d.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.AiStatus, AiStatus.Pending)
                .SetProperty(d => d.Status, d => d.Status == DocumentStatus.Completed ? DocumentStatus.Searchable : d.Status), ct);
        var count = await queue.EnqueueManyAsync(ids.Select(id => new EnqueueRequest(JobType.Classify, id, Priority: JobPriority.Background)).ToList(), ct);
        logger.LogInformation("{Count} Dokument(e) für die nachträgliche KI-Analyse mit {Model} eingereiht.", count, models.Classification);
        return count;
    }

    /// <summary>Ergebnis der Textqualitätsprüfung: wie viele Dokumente geprüft und wie viele zur erneuten Texterkennung eingereiht wurden.</summary>
    public sealed record TextQualityReview(int Checked, int Requeued)
    {
        public static readonly TextQualityReview Empty = new(0, 0);
    }

    /// <summary>
    /// Prüft gespeicherte Textebenen mit der aktuellen <see cref="TextQualityAnalyzer"/>-Logik nach. Betroffen sind Dokumente, deren
    /// Extraktionsschritt älter als die letzte Änderung der Textqualitätsprüfung ist. Seiten, die inzwischen als unbrauchbar gelten
    /// (z. B. Zeichensalat defekter Schriftkodierungen), lösen eine erzwungene Neuverarbeitung mit OCR aus; alle anderen
    /// Dokumente werden auf die aktuelle Version gestempelt, damit sie nicht erneut geprüft werden. Läuft automatisch im Worker
    /// und auf Wunsch über die Systemeinstellungen; begrenzt auf <paramref name="limit"/> Dokumente pro Durchlauf.
    /// </summary>
    public async Task<TextQualityReview> ReviewTextQualityAsync(CancellationToken ct, int limit = 500)
    {
        const int textQualityReviewVersion = 2;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var candidates = await db.Steps.AsNoTracking()
            .Where(s => s.Step == PipelineStep.Extract && s.Status == StepStatus.Succeeded && s.PipelineVersion < textQualityReviewVersion
                        && s.Document!.DeletedAt == null)
            .OrderBy(s => s.DocumentId)
            .Select(s => s.DocumentId)
            .Take(limit)
            .ToListAsync(ct);
        if (candidates.Count == 0) return TextQualityReview.Empty;

        var garbled = new List<Guid>();
        foreach (var documentId in candidates)
        {
            var pages = await db.Pages.AsNoTracking()
                .Where(p => p.DocumentId == documentId && p.Source == PageTextSource.Embedded && p.Quality >= TextQuality.Fair && p.CharCount > 0)
                .Select(p => new { p.Id, p.Text })
                .ToListAsync(ct);
            foreach (var page in pages)
            {
                if (TextQualityAnalyzer.Analyze(page.Text).Quality > TextQuality.Poor) continue;
                garbled.Add(documentId);
                break;
            }
        }

        var now = time.GetUtcNow();
        await db.Steps.Where(s => s.Step == PipelineStep.Extract && candidates.Contains(s.DocumentId))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.PipelineVersion, PipelineVersions.Extract), ct);
        var requeued = 0;
        if (garbled.Count > 0)
        {
            await db.Pages.Where(p => garbled.Contains(p.DocumentId) && p.Source == PageTextSource.Embedded && p.Quality >= TextQuality.Fair)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Quality, TextQuality.Poor), ct);
            requeued = await queue.EnqueueManyAsync(garbled.Select(id =>
                new EnqueueRequest(JobType.Extract, id, Priority: JobPriority.Background, Payload: new JobPayload { Force = true, Reason = "text-quality" })).ToList(), ct);
            foreach (var doc in await db.Documents.AsNoTracking().Where(d => garbled.Contains(d.Id)).Select(d => new { d.Id, d.Status }).ToListAsync(ct))
                await notifier.DocumentChangedAsync(doc.Id, "queued", (int)doc.Status, ct);
            logger.LogInformation("Textqualität geprüft ({Checked} Dokumente, {Elapsed:N0} ms): {Count} Dokument(e) mit unbrauchbarer Textebene zur Texterkennung eingereiht.",
                candidates.Count, (time.GetUtcNow() - now).TotalMilliseconds, requeued);
        }
        return new TextQualityReview(candidates.Count, requeued);
    }

    public async Task<EditResult> EditAsync(Guid documentId, DocumentEdit edit, Guid? userId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var document = await db.Documents.Include(d => d.Tags).Include(d => d.Correspondent)
            .FirstOrDefaultAsync(d => d.Id == documentId && d.DeletedAt == null, ct);
        if (document is null) return EditResult.Fail("Dokument nicht gefunden.");

        var now = time.GetUtcNow();
        var fields = await db.Fields.Where(f => f.DocumentId == documentId).ToDictionaryAsync(f => f.Key, ct);
        var locked = new HashSet<string>(document.LockedFields, StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();
        string? previousCategory = null, previousType = null;

        foreach (var (rawKey, rawValue) in edit.Values)
        {
            var key = rawKey.Trim().ToLowerInvariant();
            if (!IsEditable(key)) return EditResult.Fail($"Unbekanntes Feld: {rawKey}");
            var value = string.IsNullOrWhiteSpace(rawValue) ? null : rawValue.Trim();

            if (key == NotesKey)
            {
                document.Notes = value is null ? null : TextNormalizer.Truncate(value, 10000);
                changed.Add(key);
                continue;
            }

            var normalized = value;
            switch (key)
            {
                case FieldKeys.Title:
                    if (value is null) return EditResult.Fail("Der Titel darf nicht leer sein.");
                    document.Title = TextNormalizer.Truncate(value, 300);
                    normalized = document.Title;
                    break;
                case FieldKeys.DocumentType:
                {
                    previousType = await db.DocumentTypes.Where(t => t.Id == document.DocumentTypeId).Select(t => t.Key).FirstOrDefaultAsync(ct);
                    var type = value is null ? null : await db.DocumentTypes.FirstOrDefaultAsync(t => t.Key == value, ct);
                    if (value is not null && type is null) return EditResult.Fail($"Unbekannter Dokumenttyp: {value}");
                    document.DocumentTypeId = type?.Id;
                    break;
                }
                case FieldKeys.Category:
                {
                    previousCategory = await db.Categories.Where(c => c.Id == document.CategoryId).Select(c => c.Key).FirstOrDefaultAsync(ct);
                    var category = value is null ? null : await db.Categories.FirstOrDefaultAsync(c => c.Key == value, ct);
                    if (value is not null && category is null) return EditResult.Fail($"Unbekannte Kategorie: {value}");
                    document.CategoryId = category?.Id;
                    break;
                }
                case FieldKeys.Correspondent:
                {
                    var correspondent = await CatalogStore.GetOrCreateCorrespondentAsync(db, value, ct);
                    document.CorrespondentId = correspondent?.Id;
                    document.Correspondent = correspondent;
                    normalized = correspondent?.Name;
                    break;
                }
                case FieldKeys.Recipient:
                    document.Recipient = value is null ? null : TextNormalizer.Truncate(value, 300);
                    break;
                case FieldKeys.Summary:
                    document.Summary = value is null ? null : TextNormalizer.Truncate(value, 4000);
                    break;
                case FieldKeys.DocumentDate:
                    if (!TryParseDate(value, out var date)) return EditResult.Fail("Ungültiges Datum (erwartet TT.MM.JJJJ oder JJJJ-MM-TT).");
                    document.DocumentDate = date;
                    normalized = date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    break;
                case FieldKeys.AmountGross:
                    if (!TryParseAmount(value, out var amount)) return EditResult.Fail("Ungültiger Betrag.");
                    document.AmountGross = amount;
                    document.Currency ??= amount is null ? null : "EUR";
                    normalized = amount?.ToString("0.00", CultureInfo.InvariantCulture);
                    break;
                case FieldKeys.Currency:
                    document.Currency = value is null ? null : TextNormalizer.Truncate(value.ToUpperInvariant(), 3, string.Empty);
                    normalized = document.Currency;
                    break;
                case FieldKeys.Tags:
                {
                    var names = (value ?? string.Empty).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList();
                    var wanted = new List<Tag>();
                    foreach (var name in names)
                        if (await CatalogStore.GetOrCreateTagAsync(db, name, ct) is { } tag && wanted.All(t => t.Id != tag.Id)) wanted.Add(tag);
                    foreach (var stale in document.Tags.Where(t => wanted.All(w => w.Id != t.TagId)).ToList()) document.Tags.Remove(stale);
                    foreach (var tag in wanted.Where(w => document.Tags.All(t => t.TagId != w.Id)))
                        document.Tags.Add(new DocumentTag { DocumentId = document.Id, TagId = tag.Id, Origin = FieldOrigin.User });
                    foreach (var tag in document.Tags) tag.Origin = FieldOrigin.User;
                    normalized = wanted.Count == 0 ? null : string.Join(", ", wanted.Select(t => t.Name));
                    break;
                }
                case FieldKeys.TaxRelevant:
                {
                    if (!TryParseRelevance(value, out var relevance)) return EditResult.Fail("Ungültige Steuerrelevanz.");
                    document.TaxRelevance = relevance;
                    if (relevance == TaxRelevance.None) document.TaxCategoryKey = null;
                    if (relevance is TaxRelevance.Potential or TaxRelevance.Confirmed) document.TaxYear ??= document.DocumentDate?.Year;
                    normalized = relevance is TaxRelevance.Potential or TaxRelevance.Confirmed ? "true" : "false";
                    break;
                }
                case FieldKeys.TaxCategory:
                    if (value is not null && Catalog.TaxCategoryName(value) is null) return EditResult.Fail($"Unbekannte Steuerkategorie: {value}");
                    document.TaxCategoryKey = value;
                    if (value is not null && document.TaxRelevance is TaxRelevance.None) document.TaxRelevance = TaxRelevance.Confirmed;
                    break;
                case FieldKeys.TaxYear:
                    if (value is null) document.TaxYear = null;
                    else if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) && year is >= 1900 and <= 2200) document.TaxYear = year;
                    else return EditResult.Fail("Ungültiges Steuerjahr.");
                    break;
                default:
                    if (FieldKeys.DateFields.Contains(key))
                    {
                        if (!TryParseDate(value, out var extraDate)) return EditResult.Fail($"Ungültiges Datum für {FieldKeys.Label(key)}.");
                        normalized = extraDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    }
                    else if (FieldKeys.AmountFields.Contains(key))
                    {
                        if (!TryParseAmount(value, out var extraAmount)) return EditResult.Fail($"Ungültiger Betrag für {FieldKeys.Label(key)}.");
                        normalized = extraAmount?.ToString("0.00", CultureInfo.InvariantCulture);
                    }
                    else if (normalized is not null) normalized = TextNormalizer.Truncate(normalized, 2000);
                    break;
            }

            locked.Add(key);
            changed.Add(key);
            fields.TryGetValue(key, out var field);
            if (normalized is null)
            {
                if (field is not null) db.Fields.Remove(field);
                fields.Remove(key);
                continue;
            }
            if (field is null)
            {
                field = new DocumentField { DocumentId = document.Id, Key = key };
                db.Fields.Add(field);
                fields[key] = field;
            }
            field.Value = normalized;
            field.Origin = FieldOrigin.User;
            field.EvidenceStatus = EvidenceStatus.Verified;
            field.IsConfirmed = true;
            field.Note = null;
            field.UpdatedAt = now;
            field.UpdatedByUserId = userId;
        }

        document.LockedFields = locked.Order(StringComparer.Ordinal).ToList();
        document.UpdatedAt = now;

        var ruleCreated = false;
        if (edit.RememberRule && document.Correspondent is { } sender && (changed.Contains(FieldKeys.Category) || changed.Contains(FieldKeys.DocumentType)))
        {
            ruleCreated = await RememberRuleAsync(db, document, sender, userId, ct);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return EditResult.Fail("Das Dokument wurde zwischenzeitlich geändert. Bitte die Seite neu laden.");
        }
        await indexer.RefreshSearchVectorAsync(document.Id, ct);
        await notifier.DocumentChangedAsync(document.Id, "edited", (int)document.Status, ct);
        logger.LogInformation("Dokument {DocumentId} manuell bearbeitet: {Fields} (vorher Typ {OldType}, Kategorie {OldCategory}).",
            document.Id, string.Join(", ", changed), previousType, previousCategory);
        return new EditResult(true, null, changed, ruleCreated);
    }

    private async Task<bool> RememberRuleAsync(DmsDbContext db, Document document, Correspondent sender, Guid? userId, CancellationToken ct)
    {
        var typeKey = await db.DocumentTypes.Where(t => t.Id == document.DocumentTypeId).Select(t => t.Key).FirstOrDefaultAsync(ct);
        var categoryKey = await db.Categories.Where(c => c.Id == document.CategoryId).Select(c => c.Key).FirstOrDefaultAsync(ct);
        var key = sender.NameKey.Length > 0 ? sender.NameKey : TextNormalizer.NameKey(sender.Name);
        var rule = await db.CorrectionRules.FirstOrDefaultAsync(r => r.CorrespondentKey == key && r.DocumentTypeKey == null, ct);
        if (rule is null)
        {
            rule = new CorrectionRule { CorrespondentKey = key, CorrespondentName = sender.Name, CreatedAt = time.GetUtcNow(), CreatedByUserId = userId };
            db.CorrectionRules.Add(rule);
        }
        rule.SetCategoryKey = categoryKey;
        rule.SetDocumentTypeKey = typeKey;
        rule.IsActive = true;
        return true;
    }

    /// <summary>Prüfung abschließen: KI-Vorschläge gelten als bestätigt und werden bei späteren Analysen nicht überschrieben.</summary>
    public async Task<int> MarkReviewedAsync(IReadOnlyCollection<Guid> ids, bool reviewed, Guid? userId, CancellationToken ct)
    {
        if (ids.Count == 0) return 0;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow();
        var count = await db.Documents.Where(d => ids.Contains(d.Id) && d.DeletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ReviewStatus, reviewed ? ReviewStatus.Reviewed : ReviewStatus.NeedsReview)
                .SetProperty(d => d.UpdatedAt, now), ct);
        if (reviewed)
        {
            await db.Fields.Where(f => ids.Contains(f.DocumentId) && !f.IsConfirmed && f.EvidenceStatus != EvidenceStatus.Rejected)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.IsConfirmed, true).SetProperty(f => f.UpdatedAt, now)
                    .SetProperty(f => f.UpdatedByUserId, userId), ct);
        }
        foreach (var id in ids) await notifier.DocumentChangedAsync(id, "reviewed", null, ct);
        return count;
    }

    /// <summary>Steuerliche Zuordnung bestätigen, ablehnen oder zurücksetzen (Sammelaktion der Steuerübersicht).</summary>
    public async Task<int> SetTaxRelevanceAsync(IReadOnlyCollection<Guid> ids, TaxRelevance relevance, string? categoryKey, int? year, Guid? userId, CancellationToken ct)
    {
        if (ids.Count == 0) return 0;
        if (categoryKey is not null && Catalog.TaxCategoryName(categoryKey) is null) throw new ArgumentException("Unbekannte Steuerkategorie.", nameof(categoryKey));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var documents = await db.Documents.Where(d => ids.Contains(d.Id) && d.DeletedAt == null).ToListAsync(ct);
        var now = time.GetUtcNow();
        foreach (var document in documents)
        {
            document.TaxRelevance = relevance;
            if (categoryKey is not null) document.TaxCategoryKey = categoryKey;
            if (year is not null) document.TaxYear = year;
            if (relevance == TaxRelevance.None) document.TaxCategoryKey = null;
            if (relevance is TaxRelevance.Confirmed or TaxRelevance.Potential) document.TaxYear ??= document.DocumentDate?.Year;
            document.LockedFields = document.LockedFields.Union([FieldKeys.TaxRelevant, FieldKeys.TaxCategory, FieldKeys.TaxYear]).Distinct().ToList();
            document.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        foreach (var document in documents) await notifier.DocumentChangedAsync(document.Id, "tax", (int)document.Status, ct);
        logger.LogInformation("Steuerliche Zuordnung von {Count} Dokument(en) auf {Relevance} gesetzt.", documents.Count, relevance);
        return documents.Count;
    }

    /// <summary>Sammelaktion „Tag hinzufügen“. Manuell vergebene Tags (Herkunft Benutzer) bleiben bei späteren KI-Analysen erhalten.</summary>
    public async Task<(int Count, string? TagName)> AddTagAsync(IReadOnlyCollection<Guid> ids, string tagName, CancellationToken ct)
    {
        if (ids.Count == 0) return (0, null);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tag = await CatalogStore.GetOrCreateTagAsync(db, tagName, ct);
        if (tag is null) return (0, null);
        await db.SaveChangesAsync(ct);
        var valid = await db.Documents.Where(d => ids.Contains(d.Id) && d.DeletedAt == null).Select(d => d.Id).ToListAsync(ct);
        var existing = await db.DocumentTags.Where(t => t.TagId == tag.Id && valid.Contains(t.DocumentId)).Select(t => t.DocumentId).ToListAsync(ct);
        var added = valid.Except(existing).ToList();
        if (added.Count == 0) return (0, tag.Name);
        foreach (var id in added) db.DocumentTags.Add(new DocumentTag { DocumentId = id, TagId = tag.Id, Origin = FieldOrigin.User });
        await db.SaveChangesAsync(ct);
        await SyncTagFieldsAsync(db, added, ct);
        var now = time.GetUtcNow();
        await db.Documents.Where(d => added.Contains(d.Id)).ExecuteUpdateAsync(s => s.SetProperty(d => d.UpdatedAt, now), ct);
        await indexer.RefreshSearchVectorsAsync(added, ct);
        foreach (var id in added) await notifier.DocumentChangedAsync(id, "edited", null, ct);
        logger.LogInformation("Tag {Tag} zu {Count} Dokument(en) hinzugefügt.", tag.Name, added.Count);
        return (added.Count, tag.Name);
    }

    /// <summary>Hält das Metadatenfeld „tags“ mit den tatsächlichen Tag-Zuordnungen synchron (nach Sammelaktionen, Umbenennen, Zusammenführen).</summary>
    public static async Task SyncTagFieldsAsync(DmsDbContext db, IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
    {
        foreach (var batch in documentIds.Chunk(500))
        {
            var names = await db.DocumentTags.Where(x => batch.Contains(x.DocumentId))
                .Select(x => new { x.DocumentId, x.Tag!.Name }).ToListAsync(ct);
            var fields = await db.Fields.Where(f => batch.Contains(f.DocumentId) && f.Key == FieldKeys.Tags).ToListAsync(ct);
            foreach (var field in fields)
            {
                var value = string.Join(", ", names.Where(n => n.DocumentId == field.DocumentId).Select(n => n.Name).Order(StringComparer.CurrentCultureIgnoreCase));
                if (value.Length == 0) db.Fields.Remove(field);
                else field.Value = value;
            }
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task<int> MoveToTrashAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return 0;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow();
        var count = await db.Documents.Where(d => ids.Contains(d.Id) && d.DeletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeletedAt, now).SetProperty(d => d.UpdatedAt, now), ct);
        await CancelJobsAsync(db, ids, ct);
        foreach (var id in ids) await notifier.DocumentChangedAsync(id, "deleted", null, ct);
        return count;
    }

    public async Task<int> RestoreAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return 0;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var count = await db.Documents.Where(d => ids.Contains(d.Id) && d.DeletedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeletedAt, (DateTimeOffset?)null).SetProperty(d => d.UpdatedAt, time.GetUtcNow()), ct);
        foreach (var id in ids) await notifier.DocumentChangedAsync(id, "restored", null, ct);
        return count;
    }

    /// <summary>
    /// Endgültiges Löschen aus dem Papierkorb: Datenbankeinträge, abgeleitete Dateien und die verwaltete Kopie.
    /// Dateien in Referenzquellen werden niemals gelöscht – liegen sie dort noch, werden sie beim nächsten Scan erneut importiert.
    /// </summary>
    public async Task<int> PurgeAsync(IReadOnlyCollection<Guid>? ids, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.Documents.Where(d => d.DeletedAt != null);
        if (ids is not null) query = query.Where(d => ids.Contains(d.Id));
        var documents = await query.Select(d => new { d.Id, d.StoragePath }).ToListAsync(ct);
        foreach (var batch in documents.Chunk(500))
        {
            var batchIds = batch.Select(d => d.Id).ToList();
            await CancelJobsAsync(db, batchIds, ct);
            await db.Jobs.Where(j => j.DocumentId != null && batchIds.Contains(j.DocumentId.Value) && j.Status != JobStatus.Running).ExecuteDeleteAsync(ct);
            await db.Documents.Where(d => batchIds.Contains(d.Id)).ExecuteDeleteAsync(ct);
            foreach (var document in batch)
            {
                store.DeleteDerived(document.Id);
                if (document.StoragePath is not null && document.StoragePath.StartsWith(FileStore.OriginalsArea + "/", StringComparison.Ordinal))
                    store.TryDelete(document.StoragePath);
            }
        }
        if (documents.Count > 0) logger.LogInformation("{Count} Dokument(e) endgültig gelöscht.", documents.Count);
        return documents.Count;
    }

    private static async Task CancelJobsAsync(DmsDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await db.Jobs.Where(j => j.DocumentId != null && ids.Contains(j.DocumentId.Value) && j.Status == JobStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Cancelled).SetProperty(j => j.FinishedAt, DateTimeOffset.UtcNow)
                .SetProperty(j => j.LastError, "Dokument gelöscht"), ct);
        await db.Jobs.Where(j => j.DocumentId != null && ids.Contains(j.DocumentId.Value) && j.Status == JobStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.CancelRequested, true), ct);
    }

    internal static bool TryParseDate(string? value, out DateOnly? date)
    {
        date = null;
        if (value is null) return true;
        string[] formats = ["yyyy-MM-dd", "dd.MM.yyyy", "d.M.yyyy", "dd.MM.yy", "d.M.yy"];
        if (DateOnly.TryParseExact(value, formats, CultureInfo.GetCultureInfo("de-DE"), DateTimeStyles.None, out var parsed) && parsed.Year is >= 1900 and <= 2200)
        {
            date = parsed;
            return true;
        }
        return false;
    }

    internal static bool TryParseAmount(string? value, out decimal? amount)
    {
        amount = null;
        if (value is null) return true;
        var cleaned = value.Replace("€", string.Empty).Replace("EUR", string.Empty, StringComparison.OrdinalIgnoreCase).Replace(" ", string.Empty).Trim();
        // Deutsches Format (1.234,56) bevorzugen; reine Punkt-Dezimalzahlen (1234.56) ebenfalls akzeptieren.
        // „1.234“ bzw. „12.345.678“ (Dreiergruppen ohne Komma) sind in der deutschen Oberfläche Tausendertrennungen.
        var german = CultureInfo.GetCultureInfo("de-DE");
        if ((cleaned.Contains(',') || GermanThousands().IsMatch(cleaned)) && decimal.TryParse(cleaned, NumberStyles.Number, german, out var de)) amount = de;
        else if (decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var inv)) amount = inv;
        else return false;
        amount = Math.Round(amount.Value, 2);
        return Math.Abs(amount.Value) < 1_000_000_000m;
    }

    internal static bool TryParseRelevance(string? value, out TaxRelevance relevance)
    {
        relevance = TaxRelevance.None;
        if (value is null) return true;
        switch (value.Trim().ToLowerInvariant())
        {
            case "none" or "nein" or "keine" or "0" or "false": relevance = TaxRelevance.None; return true;
            case "potential" or "potenziell" or "1": relevance = TaxRelevance.Potential; return true;
            case "confirmed" or "bestätigt" or "ja" or "2" or "true": relevance = TaxRelevance.Confirmed; return true;
            case "rejected" or "abgelehnt" or "3": relevance = TaxRelevance.Rejected; return true;
            default: return false;
        }
    }

    [GeneratedRegex(@"^-?\d{1,3}(\.\d{3})+$")]
    private static partial Regex GermanThousands();
}
