using System.Globalization;
using System.Text;

namespace Dms.Infrastructure.Export;

/// <summary>CSV im deutschen Excel-Format: Semikolon, UTF-8 mit BOM, Dezimalkomma, Datumsformat TT.MM.JJJJ, Schutz vor Formel-Injection.</summary>
public static class CsvWriter
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public static byte[] Write(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<object?>> rows)
    {
        var builder = new StringBuilder();
        AppendLine(builder, headers.Cast<object?>().ToList());
        foreach (var row in rows) AppendLine(builder, row);
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(builder.ToString());
        var result = new byte[preamble.Length + body.Length];
        preamble.CopyTo(result, 0);
        body.CopyTo(result, preamble.Length);
        return result;
    }

    private static void AppendLine(StringBuilder builder, IReadOnlyList<object?> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0) builder.Append(';');
            builder.Append(Escape(Format(values[i])));
        }
        builder.Append("\r\n");
    }

    internal static string Format(object? value) => value switch
    {
        null => string.Empty,
        Money m => m.Value.ToString("#,##0.00", German),
        decimal d => d.ToString("0.00", German),
        double d => d.ToString(German),
        DateOnly date => date.ToString("dd.MM.yyyy", German),
        DateTimeOffset dto => dto.LocalDateTime.ToString("dd.MM.yyyy HH:mm", German),
        IFormattable f => f.ToString(null, German),
        _ => value.ToString() ?? string.Empty,
    };

    internal static string Escape(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' && !decimal.TryParse(value, NumberStyles.Number, German, out _))
            value = "'" + value;
        return value.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }
}
