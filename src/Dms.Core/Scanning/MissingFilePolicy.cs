namespace Dms.Core.Scanning;

public sealed record MissingDecision(bool MarkMissing, string? Warning);

/// <summary>
/// Schutz vor Fehlinterpretationen: Wenn bei einem Scan plötzlich sehr viele bekannte Dateien fehlen
/// (z. B. weil ein Netzlaufwerk nur teilweise eingehängt ist), werden sie nicht als fehlend markiert.
/// </summary>
public static class MissingFilePolicy
{
    public static MissingDecision Decide(int knownFiles, int missingFiles, bool scanCompleted, int absoluteThreshold = 50, double relativeThreshold = 0.3)
    {
        if (missingFiles <= 0) return new(false, null);
        if (!scanCompleted)
            return new(false, "Der Scan wurde nicht vollständig abgeschlossen; fehlende Dateien wurden nicht markiert.");
        var limit = Math.Max(absoluteThreshold, (int)Math.Ceiling(knownFiles * relativeThreshold));
        if (missingFiles > limit)
            return new(false, $"{missingFiles} von {knownFiles} bekannten Dateien wurden nicht gefunden. Aus Sicherheitsgründen wurden sie nicht als fehlend markiert – bitte prüfen, ob die Quelle vollständig verfügbar ist.");
        return new(true, null);
    }
}
