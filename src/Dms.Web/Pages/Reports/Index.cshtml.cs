using Dms.Core.Domain;
using Dms.Infrastructure.Audit;
using Dms.Infrastructure.Processing;
using Dms.Infrastructure.Tax;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Dms.Web.Pages.Reports;

public sealed class IndexModel(TaxExportService tax, DocumentCommands commands, AuditService audit, TimeProvider time) : PageModel
{
    public static readonly (string Key, string Label)[] StatusOptions =
    [
        ("all", "Potenziell und bestätigt"),
        ("confirmed", "Nur bestätigte"),
        ("potential", "Nur potenzielle (ungeprüft)"),
    ];

    public TaxOverview Overview { get; private set; } = null!;
    public int Year { get; private set; }
    public string Status { get; private set; } = "all";
    public string? Category { get; private set; }

    public int ConfirmedCount => Overview.Rows.Count(r => r.Relevance == TaxRelevance.Confirmed);
    public int PotentialCount => Overview.Rows.Count(r => r.Relevance == TaxRelevance.Potential);
    public decimal InvoiceTotal => Overview.Rows.Sum(r => r.InvoiceAmount ?? 0);
    public decimal LaborTotal => Overview.Rows.Sum(r => r.LaborCosts ?? 0);
    public decimal PaidTotal => Overview.Rows.Sum(r => r.PaidAmount ?? 0);
    public int WithoutAmount => Overview.Rows.Count(r => r.InvoiceAmount is null);
    public bool HasForeignCurrency => Overview.Rows.Any(r => !string.Equals(r.Currency, "EUR", StringComparison.OrdinalIgnoreCase));

    public string ExportQuery =>
        $"year={Year}&potential={(Status != "confirmed").ToString().ToLowerInvariant()}&confirmed={(Status != "potential").ToString().ToLowerInvariant()}" +
        (Category is null ? string.Empty : "&category=" + Uri.EscapeDataString(Category));

    public async Task OnGetAsync(int? year, string? status, string? category, CancellationToken ct)
    {
        Status = StatusOptions.Any(o => o.Key == status) ? status! : "all";
        Category = category is not null && Dms.Core.Domain.Catalog.TaxCategoryName(category) is not null ? category : null;
        var years = await tax.GetYearsAsync(ct);
        var previous = time.GetLocalNow().Year - 1;
        // Steuererklärungen betreffen fast immer das Vorjahr – daher ist es der Standard, sofern dafür Belege existieren.
        Year = year is >= 1900 and <= 2200 ? year.Value : years.Contains(previous) ? previous : years.Count > 0 ? years[0] : previous;
        Overview = await tax.GetOverviewAsync(new TaxFilter(Year, Status != "confirmed", Status != "potential", Category), ct);
    }

    public async Task<IActionResult> OnPostBulkAsync(Guid[] ids, string? op, string? setCategory, int year, string? status, string? category, CancellationToken ct)
    {
        if (!User.IsEditor()) return Forbid();
        var back = new { year, status, category };
        if (ids.Length == 0)
        {
            TempData["Error"] = "Bitte zuerst Belege auswählen.";
            return RedirectToPage(back);
        }
        var categoryKey = string.IsNullOrWhiteSpace(setCategory) ? null : setCategory;
        if (categoryKey is not null && Dms.Core.Domain.Catalog.TaxCategoryName(categoryKey) is null)
        {
            TempData["Error"] = "Unbekannte Steuerkategorie.";
            return RedirectToPage(back);
        }
        TaxRelevance? relevance = op switch
        {
            "confirm" => TaxRelevance.Confirmed,
            "reject" => TaxRelevance.Rejected,
            "reset" => TaxRelevance.Potential,
            _ => null,
        };
        var label = op switch
        {
            "confirm" => "bestätigt",
            "reject" => "als nicht steuerrelevant markiert",
            _ => "auf „potenziell“ zurückgesetzt",
        };
        if (relevance is null)
        {
            TempData["Error"] = "Unbekannte Aktion.";
            return RedirectToPage(back);
        }
        var count = await commands.SetTaxRelevanceAsync(ids, relevance.Value, relevance == TaxRelevance.Rejected ? null : categoryKey, null, User.GetUserId(), ct);
        await audit.RecordAsync(AuditActions.DocumentUpdated, "document", null, new { ids, tax = op, category = categoryKey, count }, ct: ct);
        TempData["Success"] = $"{count} Beleg(e) {label}.";
        return RedirectToPage(back);
    }
}
