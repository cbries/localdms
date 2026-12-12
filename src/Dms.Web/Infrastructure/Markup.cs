using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.WebUtilities;

namespace Dms.Web.Infrastructure;

/// <summary>Kleine HTML-Bausteine, die auf vielen Seiten gebraucht werden (alle Werte werden kodiert).</summary>
public static class Markup
{
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Default;

    public static IHtmlContent Badge(BadgeInfo badge, string? title = null) => new HtmlString(
        $"<span class=\"badge {Encoder.Encode(badge.Css)}\"{(title is null ? "" : $" title=\"{Encoder.Encode(title)}\"")}><i class=\"fa-solid {Encoder.Encode(badge.Icon)}\"></i>{Encoder.Encode(badge.Label)}</span>");

    public static IHtmlContent Chip(string label, string? color, string? icon = null) => new HtmlString(
        $"<span class=\"badge\" style=\"background-color:{Ui.Color(color)}1f;color:{Ui.Color(color)}\">{(icon is null ? "" : $"<i class=\"fa-solid {Ui.Icon(icon)}\"></i>")}{Encoder.Encode(label)}</span>");

    /// <summary>Baut die aktuelle URL mit geänderten Query-Parametern (null entfernt den Parameter).</summary>
    public static string With(HttpRequest request, params (string Key, string? Value)[] changes)
    {
        var query = QueryHelpers.ParseQuery(request.QueryString.Value);
        var result = new List<KeyValuePair<string, string?>>();
        foreach (var (key, values) in query)
        {
            if (changes.Any(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase))) continue;
            result.AddRange(values.Select(v => new KeyValuePair<string, string?>(key, v)));
        }
        result.AddRange(changes.Where(c => !string.IsNullOrEmpty(c.Value)).Select(c => new KeyValuePair<string, string?>(c.Key, c.Value)));
        return QueryHelpers.AddQueryString(request.Path, result);
    }

    /// <summary>Schaltet einen Wert in einem mehrfach belegbaren Parameter um (Facetten).</summary>
    public static string Toggle(HttpRequest request, string key, string value)
    {
        var query = QueryHelpers.ParseQuery(request.QueryString.Value);
        var result = new List<KeyValuePair<string, string?>>();
        var found = false;
        foreach (var (k, values) in query)
        {
            if (string.Equals(k, "page", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var v in values)
            {
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase) && string.Equals(v, value, StringComparison.OrdinalIgnoreCase)) { found = true; continue; }
                result.Add(new(k, v));
            }
        }
        if (!found) result.Add(new(key, value));
        return QueryHelpers.AddQueryString(request.Path, result);
    }

    public static bool Has(HttpRequest request, string key, string value) =>
        request.Query[key].Any(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase));
}
