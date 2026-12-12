namespace Dms.Infrastructure.Extraction;

/// <summary>Teilt Fließtext ohne echte Seiten in Abschnitte, damit Indizierung, Trefferanzeige und Quellenangaben handhabbar bleiben.</summary>
public static class TextPaginator
{
    public const int DefaultSectionSize = 4000;

    public static List<string> Split(string text, int sectionSize = DefaultSectionSize)
    {
        var sections = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return sections;
        var position = 0;
        while (position < text.Length)
        {
            var remaining = text.Length - position;
            if (remaining <= sectionSize)
            {
                sections.Add(text[position..].Trim());
                break;
            }
            var window = text.AsSpan(position, sectionSize);
            var cut = window.LastIndexOf("\n\n");
            if (cut < sectionSize / 2) cut = window.LastIndexOf('\n');
            if (cut < sectionSize / 2) cut = window.LastIndexOf(' ');
            if (cut < sectionSize / 2) cut = sectionSize;
            sections.Add(text.Substring(position, cut).Trim());
            position += cut;
        }
        return sections.Where(s => s.Length > 0).ToList();
    }
}
