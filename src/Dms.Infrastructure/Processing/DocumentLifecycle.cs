using Dms.Core.Domain;
using Dms.Infrastructure.Data;
using Dms.Infrastructure.Settings;

namespace Dms.Infrastructure.Processing;

/// <summary>Zentrale Regeln für den Gesamtstatus eines Dokuments.</summary>
public static class DocumentLifecycle
{
    /// <summary>Ausgangszustand der KI-Schritte nach dem Import bzw. vor einer Neuverarbeitung.</summary>
    public static void InitializeAiStatus(Document document, DmsSettings settings)
    {
        document.AiStatus = !settings.Ai.Enabled ? AiStatus.Disabled : settings.Ai.AutoClassify ? AiStatus.Pending : AiStatus.Skipped;
        document.EmbeddingStatus = !settings.Ai.Enabled || !settings.Search.SemanticEnabled ? AiStatus.Disabled
            : settings.Ai.AutoEmbed ? AiStatus.Pending : AiStatus.Skipped;
    }

    /// <summary>Ein durchsuchbares Dokument gilt als abgeschlossen, sobald keine KI-Schritte mehr ausstehen.</summary>
    public static bool MarkCompletedIfDone(Document document)
    {
        if (document.Status != DocumentStatus.Searchable) return false;
        if (document.AiStatus == AiStatus.Pending || document.EmbeddingStatus == AiStatus.Pending) return false;
        document.Status = DocumentStatus.Completed;
        document.ProcessedAt = DateTimeOffset.UtcNow;
        return true;
    }

    /// <summary>Titel aus dem Dateinamen: Endung entfernen, Trenner in Leerzeichen umwandeln.</summary>
    public static string TitleFromFileName(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var cleaned = string.Join(' ', name.Replace('_', ' ').Replace('+', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (cleaned.Length == 0) cleaned = fileName;
        return cleaned.Length > 300 ? cleaned[..300] : cleaned;
    }
}
