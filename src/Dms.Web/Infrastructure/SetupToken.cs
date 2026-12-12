using System.Security.Cryptography;
using System.Text;
using Dms.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Dms.Web.Infrastructure;

/// <summary>
/// Einrichtungscode für die Ersteinrichtung. Solange kein Benutzer existiert, kann nur der Besitzer des Rechners den
/// Administrator anlegen: Der Code steht in <c>&lt;Datenordner&gt;/setup-token</c>, im Log des Web-Containers und in der
/// Ausgabe von <c>install.sh</c> – nicht aber einem anderen Gerät im Heimnetz zur Verfügung, das die Seite zuerst aufruft.
/// </summary>
public sealed class SetupToken(IOptions<StorageOptions> storage, ILogger<SetupToken> logger)
{
    public const string FileName = "setup-token";

    // 32 eindeutige Zeichen (ohne 0/O, 1/I): 12 Zeichen = 60 Bit Zufall.
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const int Length = 12;

    private readonly Lock _lock = new();
    private string? _code;
    private bool _retired;

    public string FilePath => Path.Combine(storage.Value.DataRoot, FileName);

    /// <summary>Beim Start: Code bereitstellen und protokollieren bzw. nach abgeschlossener Einrichtung eine alte Datei entfernen.</summary>
    public async Task InitializeAsync(SetupState state, CancellationToken ct)
    {
        try
        {
            if (await state.IsCompletedAsync(ct))
            {
                Retire();
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Status der Ersteinrichtung nicht ermittelbar – der Einrichtungscode wird beim ersten Aufruf erzeugt.");
            return;
        }
        var code = Current();
        if (code is null) return;
        logger.LogWarning("Ersteinrichtung ausstehend. Einrichtungscode: {Code} – im Browser http://<Rechner>:<Port>/Setup?token={Code} öffnen.",
            code, code);
    }

    /// <summary>Der aktuelle Code im Format XXXX-XXXX-XXXX (aus der Datei, sonst neu erzeugt und gespeichert); nach der Einrichtung <c>null</c>.</summary>
    public string? Current()
    {
        lock (_lock)
        {
            return _retired ? null : _code ??= LoadOrCreate();
        }
    }

    /// <summary>Vergleicht in konstanter Zeit; Groß-/Kleinschreibung, Bindestriche und Leerzeichen spielen keine Rolle.</summary>
    public bool Validate(string? candidate)
    {
        var expected = Current();
        if (expected is null) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Normalize(candidate)), Encoding.ASCII.GetBytes(Normalize(expected)));
    }

    /// <summary>Nach der Einrichtung: Code ungültig machen und Datei löschen.</summary>
    public void Retire()
    {
        lock (_lock)
        {
            _retired = true;
            _code = null;
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Einrichtungscode-Datei {Path} konnte nicht gelöscht werden; sie ist nicht mehr gültig.", FilePath);
            }
        }
    }

    public static string Normalize(string? value) =>
        new((value ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private string LoadOrCreate()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var stored = Normalize(File.ReadAllText(FilePath));
                if (stored.Length == Length && stored.All(Alphabet.Contains)) return Format(stored);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Einrichtungscode-Datei {Path} nicht lesbar – es wird ein neuer Code erzeugt.", FilePath);
        }

        var code = Format(RandomNumberGenerator.GetString(Alphabet, Length));
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var writer = new StreamWriter(FilePath, Encoding.ASCII, options);
            writer.WriteLine(code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Einrichtungscode konnte nicht in {Path} gespeichert werden; er gilt bis zum nächsten Neustart.", FilePath);
        }
        return code;
    }

    private static string Format(string code) => $"{code[..4]}-{code[4..8]}-{code[8..]}";
}
