using System.Globalization;
using System.IO.Compression;
using System.Text;
using Dms.Core.Ai;
using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Export;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dms.Infrastructure.Tax;

/// <summary>Welche Belege eines Jahres berücksichtigt werden. Abgelehnte Zuordnungen sind nie enthalten.</summary>
public sealed record TaxFilter(int Year, bool IncludePotential = true, bool IncludeConfirmed = true, string? CategoryKey = null);

public sealed record TaxRow(
    int Number,
    Guid DocumentId,
    TaxRelevance Relevance,
    string? CategoryKey,
    string CategoryName,
    int? TaxYear,
    string Title,
    string? Correspondent,
    string? DocumentType,
    DateOnly? DocumentDate,
    DateOnly? InvoiceDate,
    DateOnly? ServiceDate,
    string? ServicePeriod,
    DateOnly? PaymentDate,
    decimal? InvoiceAmount,
    decimal? PaidAmount,
    decimal? LaborCosts,
    decimal? MaterialCosts,
    decimal? VatAmount,
    string Currency,
    string? Property,
    string? Person,
    string? Reason,
    string OriginalFileName,
    bool HasOriginal)
{
    public string RelevanceLabel => Relevance == TaxRelevance.Confirmed ? "Bestätigt" : "Potenziell";
}

public sealed record TaxCategorySummary(string? Key, string Name, int Count, int Confirmed, int Potential, decimal InvoiceTotal, decimal LaborTotal, decimal PaidTotal, int WithoutAmount);

public sealed record TaxOverview(
    int Year,
    IReadOnlyList<int> Years,
    IReadOnlyList<TaxCategorySummary> Categories,
    IReadOnlyList<TaxRow> Rows,
    int WithoutYear,
    string Disclaimer);

public sealed record TaxExportFile(string FileName, string ContentType, string Path);

/// <summary>
/// Jahresübersicht und Export potenziell steuerrelevanter Belege (CSV, XLSX, ZIP mit Originalen).
/// Die Werte stammen ausschließlich aus erkannten bzw. manuell gepflegten Feldern – fehlende Zahlungsdaten bleiben leer.
/// </summary>
public sealed class TaxExportService(IDbContextFactory<DmsDbContext> dbFactory, DocumentFiles files, FileStore store, TimeProvider time, ILogger<TaxExportService> logger)
{
    public const string Disclaimer =
        "Diese Übersicht ist eine Arbeitshilfe und keine Steuerberatung. Die Zuordnungen wurden automatisch vorgeschlagen (\"Potenziell\") " +
        "oder von Ihnen geprüft (\"Bestätigt\"). Rechnungsbetrag und gezahlter Betrag bzw. Rechnungs- und Zahlungsdatum sind getrennt ausgewiesen; " +
        "leere Felder wurden im Dokument nicht gefunden. Bitte prüfen Sie jeden Beleg vor der Verwendung in der Steuererklärung.";

    private static readonly string[] Headers =
    [
        "Beleg-Nr.", "Status", "Steuerjahr", "Steuerkategorie", "Titel", "Absender", "Dokumenttyp", "Dokumentdatum", "Rechnungsdatum",
        "Leistungsdatum", "Leistungszeitraum", "Zahlungsdatum", "Rechnungsbetrag", "Gezahlter Betrag", "Arbeitskosten", "Materialkosten",
        "Umsatzsteuer", "Währung", "Immobilie", "Person", "Begründung", "Originaldatei", "Dokument-ID",
    ];

    public async Task<IReadOnlyList<int>> GetYearsAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var years = await Relevant(db.Documents.AsNoTracking())
            .Select(d => d.TaxYear ?? (d.DocumentDate == null ? (int?)null : d.DocumentDate.Value.Year))
            .Where(y => y != null).Distinct().ToListAsync(ct);
        return years.Select(y => y!.Value).OrderDescending().ToList();
    }

    public async Task<TaxOverview> GetOverviewAsync(TaxFilter filter, CancellationToken ct)
    {
        var rows = await LoadRowsAsync(filter, checkFiles: false, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var withoutYear = await Relevant(db.Documents.AsNoTracking()).CountAsync(d => d.TaxYear == null && d.DocumentDate == null, ct);
        var categories = rows.GroupBy(r => r.CategoryKey).Select(g => new TaxCategorySummary(
                g.Key, g.First().CategoryName, g.Count(),
                g.Count(r => r.Relevance == TaxRelevance.Confirmed), g.Count(r => r.Relevance == TaxRelevance.Potential),
                g.Sum(r => r.InvoiceAmount ?? 0), g.Sum(r => r.LaborCosts ?? 0), g.Sum(r => r.PaidAmount ?? 0), g.Count(r => r.InvoiceAmount is null)))
            .OrderBy(c => c.Key is null).ThenBy(c => c.Name, StringComparer.CurrentCulture).ToList();
        return new TaxOverview(filter.Year, await GetYearsAsync(ct), categories, rows, withoutYear, Disclaimer);
    }

    public async Task<TaxExportFile> ExportCsvAsync(TaxFilter filter, CancellationToken ct)
    {
        var rows = await LoadRowsAsync(filter, checkFiles: false, ct);
        var path = store.NewTempFilePath(".csv");
        await File.WriteAllBytesAsync(path, CsvWriter.Write(Headers, rows.Select(ToValues)), ct);
        return new TaxExportFile($"Steuerbelege-{filter.Year}.csv", "text/csv; charset=utf-8", path);
    }

    public async Task<TaxExportFile> ExportXlsxAsync(TaxFilter filter, CancellationToken ct)
    {
        var overview = await GetOverviewAsync(filter, ct);
        var path = store.NewTempFilePath(".xlsx");
        await File.WriteAllBytesAsync(path, BuildWorkbook(overview), ct);
        return new TaxExportFile($"Steuerbelege-{filter.Year}.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", path);
    }

    /// <summary>ZIP mit Belegübersicht (CSV + XLSX), Hinweisdatei und den Originalen – nach Steuerkategorie in Ordnern.</summary>
    public async Task<TaxExportFile> ExportZipAsync(TaxFilter filter, CancellationToken ct)
    {
        var rows = await LoadRowsAsync(filter, checkFiles: true, ct);
        var overview = await GetOverviewAsync(filter, ct);
        overview = overview with { Rows = rows };
        var path = store.NewTempFilePath(".zip");
        var root = $"Steuerbelege-{filter.Year}";
        var missing = new List<TaxRow>();
        try
        {
            await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await using (var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8, ct))
            {
                await AddBytesAsync(zip, $"{root}/00_Belegübersicht.csv", CsvWriter.Write(Headers, rows.Select(ToValues)), ct);
                await AddBytesAsync(zip, $"{root}/00_Belegübersicht.xlsx", BuildWorkbook(overview), ct);

                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var document = await db.Documents.AsNoTracking().FirstAsync(d => d.Id == row.DocumentId, ct);
                    var source = await files.ResolveOriginalAsync(db, document, ct);
                    if (source is null)
                    {
                        missing.Add(row);
                        continue;
                    }
                    var entryName = UniqueName(usedNames, $"{root}/{SafeName(row.CategoryName, 60)}/{ZipFileName(row, document.Extension)}");
                    await AddFileAsync(zip, entryName, source, ct);
                }
                await AddBytesAsync(zip, $"{root}/LIESMICH.txt", Encoding.UTF8.GetBytes(BuildReadme(filter, rows, missing)), ct);
            }
            logger.LogInformation("Steuerexport {Year}: {Count} Belege, {Missing} Originale nicht verfügbar.", filter.Year, rows.Count, missing.Count);
            return new TaxExportFile($"{root}.zip", "application/zip", path);
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    internal async Task<List<TaxRow>> LoadRowsAsync(TaxFilter filter, bool checkFiles, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var start = new DateOnly(filter.Year, 1, 1);
        var end = new DateOnly(filter.Year, 12, 31);
        var query = Relevant(db.Documents.AsNoTracking())
            .Where(d => d.TaxYear == filter.Year || (d.TaxYear == null && d.DocumentDate >= start && d.DocumentDate <= end));
        if (!filter.IncludePotential) query = query.Where(d => d.TaxRelevance != TaxRelevance.Potential);
        if (!filter.IncludeConfirmed) query = query.Where(d => d.TaxRelevance != TaxRelevance.Confirmed);
        if (!string.IsNullOrWhiteSpace(filter.CategoryKey))
            query = filter.CategoryKey == "none" ? query.Where(d => d.TaxCategoryKey == null) : query.Where(d => d.TaxCategoryKey == filter.CategoryKey);

        var documents = await query
            .Select(d => new
            {
                d.Id, d.TaxRelevance, d.TaxCategoryKey, d.TaxYear, d.Title, d.DocumentDate, d.AmountGross, d.Currency, d.OriginalFileName,
                Correspondent = d.Correspondent == null ? null : d.Correspondent.Name,
                DocumentType = d.DocumentType == null ? null : d.DocumentType.Name,
                Fields = d.Fields.Select(f => new { f.Key, f.Value }).ToList(),
            })
            .ToListAsync(ct);

        var rows = documents
            .Select(d =>
            {
                var fields = d.Fields.GroupBy(f => f.Key).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
                var invoiceDate = Date(fields, FieldKeys.InvoiceDate);
                return new TaxRow(0, d.Id, d.TaxRelevance, d.TaxCategoryKey, Catalog.TaxCategoryName(d.TaxCategoryKey) ?? "Ohne Kategorie", d.TaxYear,
                    d.Title, d.Correspondent, d.DocumentType, d.DocumentDate, invoiceDate, Date(fields, FieldKeys.ServiceDate),
                    Text(fields, FieldKeys.ServicePeriod), Date(fields, FieldKeys.PaymentDate),
                    d.AmountGross ?? Amount(fields, FieldKeys.AmountGross), Amount(fields, FieldKeys.AmountPaid), Amount(fields, FieldKeys.LaborCosts),
                    Amount(fields, FieldKeys.MaterialCosts), Amount(fields, FieldKeys.AmountTax), d.Currency ?? Text(fields, FieldKeys.Currency) ?? "EUR",
                    Text(fields, FieldKeys.PropertyReference), Text(fields, FieldKeys.PersonReference), Text(fields, FieldKeys.TaxReason),
                    d.OriginalFileName, !checkFiles);
            })
            .OrderBy(r => r.CategoryKey is null).ThenBy(r => r.CategoryName, StringComparer.CurrentCulture)
            .ThenBy(r => r.InvoiceDate ?? r.DocumentDate ?? DateOnly.MaxValue).ThenBy(r => r.Title, StringComparer.CurrentCulture)
            .Select((r, i) => r with { Number = i + 1 })
            .ToList();
        return rows;
    }

    private static IQueryable<Document> Relevant(IQueryable<Document> documents) =>
        documents.Where(d => d.DeletedAt == null && (d.TaxRelevance == TaxRelevance.Potential || d.TaxRelevance == TaxRelevance.Confirmed));

    private static IReadOnlyList<object?> ToValues(TaxRow r) =>
    [
        r.Number, r.RelevanceLabel, r.TaxYear ?? r.DocumentDate?.Year, r.CategoryName, r.Title, r.Correspondent, r.DocumentType, r.DocumentDate,
        r.InvoiceDate, r.ServiceDate, r.ServicePeriod, r.PaymentDate, M(r.InvoiceAmount), M(r.PaidAmount), M(r.LaborCosts), M(r.MaterialCosts),
        M(r.VatAmount), r.Currency, r.Property, r.Person, r.Reason, r.OriginalFileName, r.DocumentId.ToString(),
    ];

    private static Money? M(decimal? value) => value is null ? null : new Money(value.Value);

    private byte[] BuildWorkbook(TaxOverview overview)
    {
        var summaryRows = overview.Categories.Select(c => (IReadOnlyList<object?>)
        [
            c.Name, c.Count, c.Confirmed, c.Potential, new Money(c.InvoiceTotal), new Money(c.LaborTotal), new Money(c.PaidTotal), c.WithoutAmount,
        ]).ToList();
        summaryRows.Add(
        [
            "Summe", overview.Categories.Sum(c => c.Count), overview.Categories.Sum(c => c.Confirmed), overview.Categories.Sum(c => c.Potential),
            new Money(overview.Categories.Sum(c => c.InvoiceTotal)), new Money(overview.Categories.Sum(c => c.LaborTotal)),
            new Money(overview.Categories.Sum(c => c.PaidTotal)), overview.Categories.Sum(c => c.WithoutAmount),
        ]);
        summaryRows.Add([]);
        summaryRows.Add(["Hinweis: " + Disclaimer]);
        summaryRows.Add([$"Erstellt am {time.GetLocalNow():dd.MM.yyyy HH:mm} · Beträge in der jeweiligen Belegwährung (meist EUR)."]);

        return XlsxWriter.Write(
        [
            new XlsxWriter.SheetData($"Übersicht {overview.Year}",
                ["Steuerkategorie", "Belege", "Bestätigt", "Potenziell", "Rechnungsbeträge", "Arbeitskosten", "Gezahlt (belegt)", "Ohne Betrag"],
                summaryRows, [34, 10, 11, 11, 18, 16, 18, 12]),
            new XlsxWriter.SheetData("Belege", Headers, overview.Rows.Select(ToValues).ToList(),
                [9, 11, 10, 28, 40, 28, 18, 13, 13, 13, 18, 13, 15, 15, 14, 14, 13, 8, 22, 18, 40, 34, 38]),
        ]);
    }

    private string BuildReadme(TaxFilter filter, IReadOnlyList<TaxRow> rows, IReadOnlyList<TaxRow> missing)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Steuerbelege {filter.Year} – Export vom {time.GetLocalNow():dd.MM.yyyy HH:mm}");
        text.AppendLine(new string('=', 60));
        text.AppendLine();
        text.AppendLine(Disclaimer);
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Enthaltene Belege: {rows.Count} (bestätigt: {rows.Count(r => r.Relevance == TaxRelevance.Confirmed)}, potenziell: {rows.Count(r => r.Relevance == TaxRelevance.Potential)})");
        text.AppendLine("Die Dateien liegen nach Steuerkategorie sortiert in Unterordnern; der Dateiname beginnt mit der Beleg-Nr. aus 00_Belegübersicht.");
        if (missing.Count > 0)
        {
            text.AppendLine();
            text.AppendLine(CultureInfo.InvariantCulture, $"Für {missing.Count} Belege war die Originaldatei nicht erreichbar (z. B. NAS offline oder Datei verschoben):");
            foreach (var row in missing) text.AppendLine(CultureInfo.InvariantCulture, $"  - Nr. {row.Number}: {row.Title} ({row.OriginalFileName})");
        }
        return text.ToString();
    }

    private static string ZipFileName(TaxRow row, string extension)
    {
        var date = (row.InvoiceDate ?? row.DocumentDate)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "ohne-Datum";
        var label = string.Join(" - ", new[] { row.Correspondent, row.Title }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
        var ext = string.IsNullOrWhiteSpace(extension) ? Path.GetExtension(row.OriginalFileName) : extension;
        if (!ext.StartsWith('.')) ext = "." + ext;
        return $"{row.Number:000}_{date}_{SafeName(label, 80)}{ext.ToLowerInvariant()}";
    }

    internal static string SafeName(string value, int maxLength)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['\\', '/', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var cleaned = new string(value.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().Trim('.');
        cleaned = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (cleaned.Length == 0) cleaned = "Dokument";
        return cleaned.Length > maxLength ? cleaned[..maxLength].TrimEnd() : cleaned;
    }

    private static string UniqueName(HashSet<string> used, string name)
    {
        if (used.Add(name)) return name;
        var ext = Path.GetExtension(name);
        var stem = name[..^ext.Length];
        for (var i = 2; ; i++)
            if (used.Add($"{stem} ({i}){ext}")) return $"{stem} ({i}){ext}";
    }

    private static async Task AddBytesAsync(ZipArchive zip, string name, byte[] content, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = await entry.OpenAsync(ct);
        await stream.WriteAsync(content, ct);
    }

    private static async Task AddFileAsync(ZipArchive zip, string name, string source, CancellationToken ct)
    {
        // PDFs/Bilder sind bereits komprimiert; „Fastest“ spart viel Zeit bei kaum größerer Datei.
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        entry.LastWriteTime = File.GetLastWriteTime(source);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
        await using var stream = await entry.OpenAsync(ct);
        await input.CopyToAsync(stream, ct);
    }

    private static string? Text(Dictionary<string, string?> fields, string key) =>
        fields.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static DateOnly? Date(Dictionary<string, string?> fields, string key) =>
        Text(fields, key) is { } value && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static decimal? Amount(Dictionary<string, string?> fields, string key) =>
        Text(fields, key) is { } value && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ? amount : null;

    private void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException ex) { logger.LogDebug(ex, "Temporäre Exportdatei {Path} konnte nicht gelöscht werden.", path); }
    }
}
