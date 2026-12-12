namespace Dms.Core.Ai;

/// <summary>
/// Grobe, bewusst vorsichtige Schätzung der Token-Anzahl eines Prompts ohne Zugriff auf den Tokenizer des Modells.
/// Fließtext wird von Llama-/Qwen-Tokenizern mit etwa 3,5–4 Zeichen je Token zerlegt, Ziffernfolgen (Beträge, IBANs,
/// Buchungsnummern) aber nur mit 1–3 Zeichen je Token. Kontoauszüge und Tabellen brauchen deshalb fast doppelt so viele
/// Token wie ein Brief gleicher Länge – eine pauschale Division durch 3 unterschätzt sie, der Kontext läuft über und
/// das Modell verliert die Anweisungen.
/// </summary>
public static class TokenEstimator
{
    /// <summary>Schätzt die Token-Anzahl des Textes; eher zu hoch als zu niedrig.</summary>
    public static int Estimate(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return 0;
        double tokens = 0;
        foreach (var c in text)
        {
            if (char.IsLetter(c)) tokens += 0.40;
            else if (char.IsDigit(c)) tokens += 0.60;
            else if (char.IsWhiteSpace(c)) tokens += 0.05;
            else tokens += 0.50;
        }
        return (int)Math.Ceiling(tokens) + 1;
    }
}
