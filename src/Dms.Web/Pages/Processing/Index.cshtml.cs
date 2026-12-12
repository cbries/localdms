using System.Text.Json;
using Dms.Infrastructure.Data;
using Dms.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Dms.Web.Pages.Processing;

public sealed class IndexModel(MonitorService monitor, IDbContextFactory<DmsDbContext> dbFactory) : PageModel
{
    public string InitialStatusJson { get; private set; } = "{}";
    public Guid? DocumentId { get; private set; }
    public string? DocumentTitle { get; private set; }
    public long? JobId { get; private set; }

    public async Task OnGetAsync(Guid? documentId, long? jobId, CancellationToken ct)
    {
        var status = await monitor.GetStatusAsync(ct);
        // Wird als JSON-Datenblock eingebettet; der Standard-Encoder maskiert <, > und &, daher kein Script-Ausbruch möglich.
        InitialStatusJson = JsonSerializer.Serialize(status, LiveEventHub.JsonOptions);
        JobId = jobId;
        if (documentId is { } id)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            DocumentTitle = await db.Documents.AsNoTracking().Where(d => d.Id == id).Select(d => d.Title).FirstOrDefaultAsync(ct);
            if (DocumentTitle is not null) DocumentId = id;
        }
    }
}
