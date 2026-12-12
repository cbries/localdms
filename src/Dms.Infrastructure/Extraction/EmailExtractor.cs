using System.Text;
using Dms.Core.Domain;
using Dms.Core.Text;
using MimeKit;

namespace Dms.Infrastructure.Extraction;

/// <summary>Extrahiert Kopfzeilen, Nachrichtentext und Anhangsnamen aus EML (MimeKit) und MSG (MsgReader).</summary>
public sealed class EmailExtractor : IDocumentExtractor
{
    public bool CanHandle(FileFormat format) => format is FileFormat.Eml or FileFormat.Msg;

    public async Task<ExtractionResult> ExtractAsync(string path, FileFormat format, CancellationToken ct)
    {
        try
        {
            return format == FileFormat.Eml ? await ExtractEmlAsync(path, ct) : ExtractMsg(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not FileNotFoundException and not DirectoryNotFoundException and not UnauthorizedAccessException)
        {
            throw new DocumentProcessingException($"Die E-Mail-Datei ist beschädigt oder ungültig: {ex.Message}", DocumentProcessingException.Corrupt, ex);
        }
    }

    private static async Task<ExtractionResult> ExtractEmlAsync(string path, CancellationToken ct)
    {
        var message = await MimeMessage.LoadAsync(path, ct);
        var result = new ExtractionResult { Engine = "MimeKit", EngineVersion = typeof(MimeMessage).Assembly.GetName().Version?.ToString(3) };
        var attachments = message.Attachments.Select(a => a is MimePart part ? part.FileName : a.ContentType.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n)).Cast<string>().ToList();
        var body = message.TextBody;
        if (string.IsNullOrWhiteSpace(body)) body = HtmlText.ToText(message.HtmlBody);
        Fill(result, message.Subject, message.From.ToString(), message.To.ToString(), message.Cc.ToString(),
            message.Date == DateTimeOffset.MinValue ? null : message.Date, body, attachments);
        return result;
    }

    private static ExtractionResult ExtractMsg(string path)
    {
        using var message = new MsgReader.Outlook.Storage.Message(path);
        var result = new ExtractionResult { Engine = "MsgReader", EngineVersion = typeof(MsgReader.Outlook.Storage).Assembly.GetName().Version?.ToString(3) };
        var from = message.Sender is { } sender ? $"{sender.DisplayName} <{sender.Email}>".Trim() : null;
        var to = string.Join(", ", message.Recipients.Where(r => r.Type == MsgReader.Outlook.RecipientType.To).Select(r => $"{r.DisplayName} <{r.Email}>"));
        var cc = string.Join(", ", message.Recipients.Where(r => r.Type == MsgReader.Outlook.RecipientType.Cc).Select(r => $"{r.DisplayName} <{r.Email}>"));
        var body = message.BodyText;
        if (string.IsNullOrWhiteSpace(body)) body = HtmlText.ToText(message.BodyHtml);
        var attachments = message.Attachments.OfType<MsgReader.Outlook.Storage.Attachment>().Select(a => a.FileName)
            .Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        Fill(result, message.Subject, from, to, cc, message.SentOn, body, attachments);
        return result;
    }

    private static void Fill(ExtractionResult result, string? subject, string? from, string? to, string? cc, DateTimeOffset? date, string? body, List<string> attachments)
    {
        var header = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(subject)) header.Append("Betreff: ").AppendLine(subject.Trim());
        if (!string.IsNullOrWhiteSpace(from)) header.Append("Von: ").AppendLine(from.Trim());
        if (!string.IsNullOrWhiteSpace(to)) header.Append("An: ").AppendLine(to.Trim());
        if (!string.IsNullOrWhiteSpace(cc)) header.Append("Cc: ").AppendLine(cc.Trim());
        if (date is { } d) header.Append("Datum: ").AppendLine(d.ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.GetCultureInfo("de-DE")));
        if (attachments.Count > 0) header.Append("Anhänge: ").AppendLine(string.Join(", ", attachments));

        var text = TextNormalizer.CleanExtractedText(header + "\n" + (body ?? string.Empty));
        var sections = TextPaginator.Split(text);
        for (var i = 0; i < sections.Count; i++) result.Pages.Add(new ExtractedPage(i + 1, sections[i], PageTextSource.Email));
        result.HasRealPages = false;
        result.Title = string.IsNullOrWhiteSpace(subject) ? null : subject.Trim();
        result.CreatedAt = date?.ToUniversalTime();
        result.Metadata["email_subject"] = subject;
        result.Metadata["email_from"] = from;
        result.Metadata["email_to"] = to;
        if (!string.IsNullOrWhiteSpace(cc)) result.Metadata["email_cc"] = cc;
        if (date is not null) result.Metadata["email_date"] = date.Value.ToUniversalTime().ToString("O");
        if (attachments.Count > 0) result.Metadata["email_attachments"] = attachments;
    }
}
