using System.Text;
using System.Text.RegularExpressions;
using Dms.Core.Ai;
using Dms.Core.Domain;
using Dms.Core.Text;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Processing;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages.Catalog;

/// <summary>Pflege von Dokumenttypen, Kategorien, Tags, Absendern und Korrekturregeln (Rolle Administrator oder Benutzer).</summary>
public sealed partial class IndexModel(IDbContextFactory<DmsDbContext> dbFactory, DocumentIndexer indexer, AuditService audit, ILogger<IndexModel> logger) : PageModel
{
    public sealed record ItemRow(Guid Id, string Key, string Name, string Icon, string Color, string? Description, bool IsActive, int SortOrder, int Documents, int Rules);
    public sealed record TagRow(Guid Id, string Name, string Color, int Documents);
    public sealed record CorrespondentRow(Guid Id, string Name, string? Notes, int Documents, DateTimeOffset CreatedAt);
    public sealed record RuleRow(Guid Id, string Correspondent, string? WhenType, string? SetType, string? SetCategory, IReadOnlyList<string> AddTags, string? SetTax, bool IsActive, int TimesApplied, DateTimeOffset CreatedAt);
    public sealed record Option(string Key, string Name);

    public static readonly IReadOnlyList<(string Key, string Label, string Icon)> Tabs =
    [
        ("types", "Dokumenttypen", "fa-file-lines"),
        ("categories", "Kategorien", "fa-folder-tree"),
        ("tags", "Tags", "fa-tags"),
        ("correspondents", "Absender", "fa-building"),
        ("rules", "Regeln", "fa-wand-magic-sparkles"),
    ];

    /// <summary>Auswahl gängiger Font-Awesome-Symbole (frei eingebbar, aber validiert).</summary>
    public static readonly string[] IconSuggestions =
    [
        "fa-file-lines", "fa-file-invoice", "fa-file-invoice-dollar", "fa-receipt", "fa-file-contract", "fa-envelope", "fa-envelope-open-text",
        "fa-building-columns", "fa-landmark", "fa-shield-halved", "fa-house", "fa-car", "fa-stethoscope", "fa-briefcase", "fa-graduation-cap",
        "fa-bolt", "fa-wifi", "fa-phone", "fa-cart-shopping", "fa-plane", "fa-hand-holding-heart", "fa-scale-balanced", "fa-id-card",
        "fa-certificate", "fa-wrench", "fa-screwdriver-wrench", "fa-piggy-bank", "fa-chart-line", "fa-user", "fa-children", "fa-paw",
        "fa-folder", "fa-folder-open", "fa-box-archive", "fa-book", "fa-image", "fa-star", "fa-tag",
    ];

    public string Tab { get; private set; } = "types";
    public string? Filter { get; private set; }
    public IReadOnlyList<ItemRow> Items { get; private set; } = [];
    public IReadOnlyList<TagRow> TagRows { get; private set; } = [];
    public IReadOnlyList<CorrespondentRow> Correspondents { get; private set; } = [];
    public IReadOnlyList<RuleRow> Rules { get; private set; } = [];
    public IReadOnlyList<Option> TypeOptions { get; private set; } = [];
    public IReadOnlyList<Option> CategoryOptions { get; private set; } = [];
    public int TotalCount { get; private set; }
    public const int ListLimit = 300;

    public async Task OnGetAsync(string? tab, string? q, CancellationToken ct)
    {
        Tab = Tabs.Any(t => t.Key == tab) ? tab! : "types";
        Filter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        TypeOptions = await db.DocumentTypes.AsNoTracking().OrderBy(t => t.SortOrder).ThenBy(t => t.Name).Select(t => new Option(t.Key, t.Name)).ToListAsync(ct);
        CategoryOptions = await db.Categories.AsNoTracking().OrderBy(c => c.SortOrder).ThenBy(c => c.Name).Select(c => new Option(c.Key, c.Name)).ToListAsync(ct);

        switch (Tab)
        {
            case "types":
                Items = await db.DocumentTypes.AsNoTracking().OrderBy(t => t.SortOrder).ThenBy(t => t.Name)
                    .Select(t => new ItemRow(t.Id, t.Key, t.Name, t.Icon, t.Color, t.Description, t.IsActive, t.SortOrder,
                        db.Documents.Count(d => d.DocumentTypeId == t.Id && d.DeletedAt == null),
                        db.CorrectionRules.Count(r => r.SetDocumentTypeKey == t.Key || r.DocumentTypeKey == t.Key)))
                    .ToListAsync(ct);
                break;
            case "categories":
                Items = await db.Categories.AsNoTracking().OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
                    .Select(c => new ItemRow(c.Id, c.Key, c.Name, c.Icon, c.Color, c.Description, c.IsActive, c.SortOrder,
                        db.Documents.Count(d => d.CategoryId == c.Id && d.DeletedAt == null),
                        db.CorrectionRules.Count(r => r.SetCategoryKey == c.Key)))
                    .ToListAsync(ct);
                break;
            case "tags":
            {
                var tags = db.Tags.AsNoTracking();
                if (Filter is not null) tags = tags.Where(t => EF.Functions.ILike(t.Name, "%" + EscapeLike(Filter) + "%"));
                TotalCount = await tags.CountAsync(ct);
                // Erst anonym projizieren und sortieren – Eigenschaften eines per Konstruktor erzeugten Records kann EF nicht übersetzen.
                TagRows = await tags.Select(t => new { t.Id, t.Name, t.Color, Documents = db.DocumentTags.Count(x => x.TagId == t.Id && x.Document!.DeletedAt == null) })
                    .OrderByDescending(t => t.Documents).ThenBy(t => t.Name).Take(ListLimit)
                    .Select(t => new TagRow(t.Id, t.Name, t.Color, t.Documents))
                    .ToListAsync(ct);
                break;
            }
            case "correspondents":
            {
                var senders = db.Correspondents.AsNoTracking();
                if (Filter is not null) senders = senders.Where(c => EF.Functions.ILike(c.Name, "%" + EscapeLike(Filter) + "%"));
                TotalCount = await senders.CountAsync(ct);
                Correspondents = await senders.Select(c => new { c.Id, c.Name, c.Notes, Documents = db.Documents.Count(d => d.CorrespondentId == c.Id && d.DeletedAt == null), c.CreatedAt })
                    .OrderByDescending(c => c.Documents).ThenBy(c => c.Name).Take(ListLimit)
                    .Select(c => new CorrespondentRow(c.Id, c.Name, c.Notes, c.Documents, c.CreatedAt))
                    .ToListAsync(ct);
                break;
            }
            case "rules":
                Rules = (await db.CorrectionRules.AsNoTracking().OrderBy(r => r.CorrespondentName).ThenBy(r => r.DocumentTypeKey).ToListAsync(ct))
                    .Select(r => new RuleRow(r.Id, r.CorrespondentName, r.DocumentTypeKey, r.SetDocumentTypeKey, r.SetCategoryKey, r.AddTags, r.SetTaxCategoryKey, r.IsActive, r.TimesApplied, r.CreatedAt))
                    .ToList();
                break;
        }
    }

    public string TypeName(string? key) => key is null ? "–" : TypeOptions.FirstOrDefault(t => t.Key == key)?.Name ?? key;
    public string CategoryName(string? key) => key is null ? "–" : CategoryOptions.FirstOrDefault(c => c.Key == key)?.Name ?? key;

    // ---------- Dokumenttypen und Kategorien ----------

    public async Task<IActionResult> OnPostSaveItemAsync(string kind, Guid? id, string? name, string? key, string? icon, string? color, string? description,
        int sortOrder, bool isActive, CancellationToken ct)
    {
        var tab = kind == "categories" ? "categories" : "types";
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) return Fail(tab, "Bitte einen Namen mit höchstens 100 Zeichen angeben.");
        icon = string.IsNullOrWhiteSpace(icon) ? (tab == "types" ? "fa-file-lines" : "fa-folder") : icon.Trim();
        if (!IconPattern().IsMatch(icon)) return Fail(tab, "Ungültiges Symbol. Erlaubt sind Font-Awesome-Namen wie „fa-file-invoice“.");
        color = string.IsNullOrWhiteSpace(color) ? "#64748b" : color.Trim();
        if (!ColorPattern().IsMatch(color)) return Fail(tab, "Ungültige Farbe (erwartet #rrggbb).");
        description = string.IsNullOrWhiteSpace(description) ? null : TextNormalizer.Truncate(description.Trim(), 500);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        ICatalogItem? item;
        if (id is { } existingId)
        {
            item = tab == "types" ? await db.DocumentTypes.FirstOrDefaultAsync(t => t.Id == existingId, ct) : await db.Categories.FirstOrDefaultAsync(c => c.Id == existingId, ct);
            if (item is null) return Fail(tab, "Eintrag nicht gefunden.");
        }
        else
        {
            var wanted = string.IsNullOrWhiteSpace(key) ? Slug(name) : key.Trim().ToLowerInvariant();
            if (!KeyPattern().IsMatch(wanted)) return Fail(tab, "Ungültiger Schlüssel. Erlaubt: Kleinbuchstaben, Ziffern und Unterstrich, beginnend mit einem Buchstaben.");
            var existing = tab == "types" ? await db.DocumentTypes.Select(t => t.Key).ToListAsync(ct) : await db.Categories.Select(c => c.Key).ToListAsync(ct);
            if (!string.IsNullOrWhiteSpace(key) && existing.Contains(wanted)) return Fail(tab, $"Der Schlüssel „{wanted}“ ist bereits vergeben.");
            var unique = wanted;
            for (var i = 2; existing.Contains(unique); i++) unique = $"{wanted}_{i}";
            if (tab == "types")
            {
                var type = new DocumentType { Key = unique };
                db.DocumentTypes.Add(type);
                item = type;
            }
            else
            {
                var category = new Category { Key = unique };
                db.Categories.Add(category);
                item = category;
            }
        }

        var renamed = id is not null && item.Name != name;
        item.Name = name;
        item.Icon = icon;
        item.Color = color.ToLowerInvariant();
        item.Description = description;
        item.SortOrder = Math.Clamp(sortOrder, -1000, 100000);
        item.IsActive = isActive;
        await db.SaveChangesAsync(ct);

        if (renamed) await RefreshDocumentsAsync(db, tab == "types" ? d => d.DocumentTypeId == item.Id : d => d.CategoryId == item.Id, ct);
        await audit.RecordAsync(AuditActions.CatalogChanged, tab == "types" ? "document_type" : "category", item.Key,
            new { action = id is null ? "created" : "updated", item.Name, item.IsActive }, ct: ct);
        return Done(tab, id is null ? $"„{name}“ wurde angelegt. Die KI berücksichtigt den Eintrag ab der nächsten Analyse." : $"„{name}“ wurde gespeichert.");
    }

    public async Task<IActionResult> OnPostDeleteItemAsync(string kind, Guid id, CancellationToken ct)
    {
        var tab = kind == "categories" ? "categories" : "types";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (tab == "types")
        {
            var type = await db.DocumentTypes.FirstOrDefaultAsync(t => t.Id == id, ct);
            if (type is null) return Fail(tab, "Eintrag nicht gefunden.");
            if (await db.Documents.AnyAsync(d => d.DocumentTypeId == id, ct) || await db.CorrectionRules.AnyAsync(r => r.SetDocumentTypeKey == type.Key || r.DocumentTypeKey == type.Key, ct))
                return Fail(tab, $"„{type.Name}“ wird noch von Dokumenten oder Regeln verwendet. Deaktivieren Sie den Eintrag stattdessen.");
            db.DocumentTypes.Remove(type);
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(AuditActions.CatalogChanged, "document_type", type.Key, new { action = "deleted", type.Name }, ct: ct);
            return Done(tab, $"„{type.Name}“ wurde gelöscht.");
        }
        var category = await db.Categories.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null) return Fail(tab, "Eintrag nicht gefunden.");
        if (await db.Documents.AnyAsync(d => d.CategoryId == id, ct) || await db.CorrectionRules.AnyAsync(r => r.SetCategoryKey == category.Key, ct))
            return Fail(tab, $"„{category.Name}“ wird noch von Dokumenten oder Regeln verwendet. Deaktivieren Sie den Eintrag stattdessen.");
        db.Categories.Remove(category);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditActions.CatalogChanged, "category", category.Key, new { action = "deleted", category.Name }, ct: ct);
        return Done(tab, $"„{category.Name}“ wurde gelöscht.");
    }

    // ---------- Tags ----------

    public async Task<IActionResult> OnPostSaveTagAsync(Guid id, string? name, string? color, CancellationToken ct)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 60) return Fail("tags", "Bitte einen Tag-Namen mit höchstens 60 Zeichen angeben.");
        color = string.IsNullOrWhiteSpace(color) ? "#64748b" : color.Trim();
        if (!ColorPattern().IsMatch(color)) return Fail("tags", "Ungültige Farbe (erwartet #rrggbb).");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tag = await db.Tags.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tag is null) return Fail("tags", "Tag nicht gefunden.");
        var nameKey = TextNormalizer.NameKey(name);
        if (nameKey.Length == 0) return Fail("tags", "Der Tag-Name muss Buchstaben oder Ziffern enthalten.");
        var target = await db.Tags.FirstOrDefaultAsync(t => t.NameKey == nameKey && t.Id != id, ct);
        var affected = await db.DocumentTags.Where(x => x.TagId == id).Select(x => x.DocumentId).ToListAsync(ct);

        if (target is not null)
        {
            // Zusammenführen: Zuordnungen auf den vorhandenen Tag übertragen.
            var already = await db.DocumentTags.Where(x => x.TagId == target.Id && affected.Contains(x.DocumentId)).Select(x => x.DocumentId).ToListAsync(ct);
            foreach (var documentId in affected.Except(already))
                db.DocumentTags.Add(new DocumentTag { DocumentId = documentId, TagId = target.Id, Origin = FieldOrigin.User });
            await db.DocumentTags.Where(x => x.TagId == id).ExecuteDeleteAsync(ct);
            db.Tags.Remove(tag);
            await db.SaveChangesAsync(ct);
            await DocumentCommands.SyncTagFieldsAsync(db, affected, ct);
            await indexer.RefreshSearchVectorsAsync(affected, ct);
            await audit.RecordAsync(AuditActions.CatalogChanged, "tag", target.Id.ToString(), new { action = "merged", from = tag.Name, into = target.Name, documents = affected.Count }, ct: ct);
            return Done("tags", $"„{tag.Name}“ wurde mit „{target.Name}“ zusammengeführt ({affected.Count} Dokumente).");
        }

        var renamed = tag.Name != name;
        tag.Name = name;
        tag.NameKey = nameKey;
        tag.Color = color.ToLowerInvariant();
        await db.SaveChangesAsync(ct);
        if (renamed)
        {
            await DocumentCommands.SyncTagFieldsAsync(db, affected, ct);
            await indexer.RefreshSearchVectorsAsync(affected, ct);
        }
        await audit.RecordAsync(AuditActions.CatalogChanged, "tag", tag.Id.ToString(), new { action = "updated", tag.Name, tag.Color }, ct: ct);
        return Done("tags", $"Tag „{name}“ wurde gespeichert.");
    }

    public async Task<IActionResult> OnPostDeleteTagAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tag = await db.Tags.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tag is null) return Fail("tags", "Tag nicht gefunden.");
        var affected = await db.DocumentTags.Where(x => x.TagId == id).Select(x => x.DocumentId).ToListAsync(ct);
        await db.DocumentTags.Where(x => x.TagId == id).ExecuteDeleteAsync(ct);
        db.Tags.Remove(tag);
        await db.SaveChangesAsync(ct);
        await DocumentCommands.SyncTagFieldsAsync(db, affected, ct);
        await indexer.RefreshSearchVectorsAsync(affected, ct);
        await audit.RecordAsync(AuditActions.CatalogChanged, "tag", id.ToString(), new { action = "deleted", tag.Name, documents = affected.Count }, ct: ct);
        return Done("tags", $"Tag „{tag.Name}“ wurde gelöscht und bei {affected.Count} Dokumenten entfernt.");
    }

    // ---------- Absender ----------

    public async Task<IActionResult> OnPostSaveCorrespondentAsync(Guid id, string? name, string? notes, CancellationToken ct)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 200) return Fail("correspondents", "Bitte einen Namen mit höchstens 200 Zeichen angeben.");
        notes = string.IsNullOrWhiteSpace(notes) ? null : TextNormalizer.Truncate(notes.Trim(), 2000);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sender = await db.Correspondents.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (sender is null) return Fail("correspondents", "Absender nicht gefunden.");
        var nameKey = TextNormalizer.NameKey(name);
        if (nameKey.Length == 0) return Fail("correspondents", "Der Name muss Buchstaben oder Ziffern enthalten.");
        var oldKey = sender.NameKey;
        var oldName = sender.Name;
        var affected = await db.Documents.Where(d => d.CorrespondentId == id).Select(d => d.Id).ToListAsync(ct);
        var target = await db.Correspondents.FirstOrDefaultAsync(c => c.NameKey == nameKey && c.Id != id, ct);

        if (target is not null)
        {
            await db.Documents.Where(d => d.CorrespondentId == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.CorrespondentId, target.Id), ct);
            if (notes is not null && target.Notes is null) target.Notes = notes;
            db.Correspondents.Remove(sender);
            await db.SaveChangesAsync(ct);
            await UpdateSenderReferencesAsync(db, affected, oldKey, target.NameKey, target.Name, ct);
            await audit.RecordAsync(AuditActions.CatalogChanged, "correspondent", target.Id.ToString(), new { action = "merged", from = oldName, into = target.Name, documents = affected.Count }, ct: ct);
            return Done("correspondents", $"„{oldName}“ wurde mit „{target.Name}“ zusammengeführt ({affected.Count} Dokumente).");
        }

        sender.Name = name;
        sender.NameKey = nameKey;
        sender.Notes = notes;
        await db.SaveChangesAsync(ct);
        if (oldName != name) await UpdateSenderReferencesAsync(db, affected, oldKey, nameKey, name, ct);
        await audit.RecordAsync(AuditActions.CatalogChanged, "correspondent", id.ToString(), new { action = "updated", from = oldName, sender.Name }, ct: ct);
        return Done("correspondents", $"Absender „{name}“ wurde gespeichert.");
    }

    public async Task<IActionResult> OnPostDeleteCorrespondentAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sender = await db.Correspondents.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (sender is null) return Fail("correspondents", "Absender nicht gefunden.");
        var affected = await db.Documents.Where(d => d.CorrespondentId == id).Select(d => d.Id).ToListAsync(ct);
        await db.Documents.Where(d => d.CorrespondentId == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.CorrespondentId, (Guid?)null), ct);
        await db.Fields.Where(f => affected.Contains(f.DocumentId) && f.Key == FieldKeys.Correspondent).ExecuteDeleteAsync(ct);
        db.Correspondents.Remove(sender);
        await db.SaveChangesAsync(ct);
        await indexer.RefreshSearchVectorsAsync(affected, ct);
        await audit.RecordAsync(AuditActions.CatalogChanged, "correspondent", id.ToString(), new { action = "deleted", sender.Name, documents = affected.Count }, ct: ct);
        return Done("correspondents", $"Absender „{sender.Name}“ wurde gelöscht und bei {affected.Count} Dokumenten entfernt.");
    }

    private async Task UpdateSenderReferencesAsync(DmsDbContext db, IReadOnlyCollection<Guid> documentIds, string oldKey, string newKey, string newName, CancellationToken ct)
    {
        await db.Fields.Where(f => documentIds.Contains(f.DocumentId) && f.Key == FieldKeys.Correspondent)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.Value, newName), ct);
        if (oldKey != newKey)
        {
            await db.CorrectionRules.Where(r => r.CorrespondentKey == oldKey)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.CorrespondentKey, newKey).SetProperty(r => r.CorrespondentName, newName), ct);
        }
        await indexer.RefreshSearchVectorsAsync(documentIds, ct);
    }

    // ---------- Regeln ----------

    public async Task<IActionResult> OnPostSaveRuleAsync(Guid? id, string? correspondent, string? whenType, string? setType, string? setCategory,
        string? addTags, string? setTax, bool isActive, CancellationToken ct)
    {
        correspondent = correspondent?.Trim();
        if (string.IsNullOrEmpty(correspondent)) return Fail("rules", "Bitte einen Absender angeben.");
        var key = TextNormalizer.NameKey(correspondent);
        if (key.Length == 0) return Fail("rules", "Der Absender muss Buchstaben oder Ziffern enthalten.");
        whenType = Empty(whenType); setType = Empty(setType); setCategory = Empty(setCategory); setTax = Empty(setTax);
        var tags = (addTags ?? string.Empty).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length <= 60).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
        if (setType is null && setCategory is null && setTax is null && tags.Count == 0)
            return Fail("rules", "Eine Regel braucht mindestens eine Aktion (Typ, Kategorie, Steuerkategorie oder Tags).");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var typeKey in new[] { whenType, setType }.OfType<string>())
            if (!await db.DocumentTypes.AnyAsync(t => t.Key == typeKey, ct)) return Fail("rules", $"Unbekannter Dokumenttyp: {typeKey}");
        if (setCategory is not null && !await db.Categories.AnyAsync(c => c.Key == setCategory, ct)) return Fail("rules", $"Unbekannte Kategorie: {setCategory}");
        if (setTax is not null && Dms.Core.Domain.Catalog.TaxCategoryName(setTax) is null) return Fail("rules", $"Unbekannte Steuerkategorie: {setTax}");

        CorrectionRule? rule;
        if (id is { } ruleId)
        {
            rule = await db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == ruleId, ct);
            if (rule is null) return Fail("rules", "Regel nicht gefunden.");
        }
        else
        {
            rule = new CorrectionRule { CreatedAt = DateTimeOffset.UtcNow, CreatedByUserId = User.GetUserId() };
            db.CorrectionRules.Add(rule);
        }
        if (await db.CorrectionRules.AnyAsync(r => r.Id != rule.Id && r.CorrespondentKey == key && r.DocumentTypeKey == whenType, ct))
            return Fail("rules", "Für diesen Absender (und diese Bedingung) existiert bereits eine Regel. Bitte diese bearbeiten.");

        rule.CorrespondentKey = key;
        rule.CorrespondentName = TextNormalizer.Truncate(correspondent, 200);
        rule.DocumentTypeKey = whenType;
        rule.SetDocumentTypeKey = setType;
        rule.SetCategoryKey = setCategory;
        rule.SetTaxCategoryKey = setTax;
        rule.AddTags = tags;
        rule.IsActive = isActive;
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditActions.RuleChanged, "rule", rule.Id.ToString(), new { action = id is null ? "created" : "updated", rule.CorrespondentName, rule.IsActive }, ct: ct);
        return Done("rules", $"Regel für „{rule.CorrespondentName}“ wurde gespeichert. Sie gilt für künftige KI-Analysen.");
    }

    public async Task<IActionResult> OnPostToggleRuleAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rule = await db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null) return Fail("rules", "Regel nicht gefunden.");
        rule.IsActive = !rule.IsActive;
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditActions.RuleChanged, "rule", id.ToString(), new { action = rule.IsActive ? "activated" : "deactivated", rule.CorrespondentName }, ct: ct);
        return Done("rules", rule.IsActive ? "Regel aktiviert." : "Regel deaktiviert.");
    }

    public async Task<IActionResult> OnPostDeleteRuleAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rule = await db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null) return Fail("rules", "Regel nicht gefunden.");
        db.CorrectionRules.Remove(rule);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(AuditActions.RuleChanged, "rule", id.ToString(), new { action = "deleted", rule.CorrespondentName }, ct: ct);
        return Done("rules", "Regel gelöscht.");
    }

    // ---------- Hilfsfunktionen ----------

    private async Task RefreshDocumentsAsync(DmsDbContext db, System.Linq.Expressions.Expression<Func<Document, bool>> predicate, CancellationToken ct)
    {
        var ids = await db.Documents.Where(predicate).Select(d => d.Id).ToListAsync(ct);
        var count = await indexer.RefreshSearchVectorsAsync(ids, ct);
        logger.LogInformation("Suchindex für {Count} Dokumente nach Katalogänderung aktualisiert.", count);
    }

    private RedirectToPageResult Done(string tab, string message)
    {
        TempData["Success"] = message;
        return RedirectToPage(new { tab });
    }

    private RedirectToPageResult Fail(string tab, string message)
    {
        TempData["Error"] = message;
        return RedirectToPage(new { tab });
    }

    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    internal static string Slug(string name)
    {
        var folded = TextNormalizer.FoldGerman(name.ToLowerInvariant());
        var sb = new StringBuilder();
        foreach (var c in folded)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
        }
        var slug = sb.ToString().Trim('_');
        if (slug.Length == 0 || !char.IsAsciiLetter(slug[0])) slug = "eintrag_" + slug;
        return slug.Length > 50 ? slug[..50].TrimEnd('_') : slug;
    }

    [GeneratedRegex("^fa-[a-z0-9-]{1,40}$")]
    private static partial Regex IconPattern();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColorPattern();

    [GeneratedRegex("^[a-z][a-z0-9_]{1,49}$")]
    private static partial Regex KeyPattern();
}
