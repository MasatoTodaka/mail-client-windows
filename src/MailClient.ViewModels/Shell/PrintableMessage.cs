using System.Net;
using System.Text.RegularExpressions;
using MailClient.Core.Models;

namespace MailClient.ViewModels.Shell;

// A message as an HTML page for the printer: who, when and what above the body.
internal static partial class PrintableMessage
{
    // Attribute values may contain ">".
    [GeneratedRegex("""<body(?:[^>"']|"[^"]*"|'[^']*')*>""", RegexOptions.IgnoreCase)]
    private static partial Regex BodyTag();

    // body: sanitized, if it is HTML.
    public static string Build(MailMessage message, string body, bool isHtml, IEnumerable<string> attachments)
    {
        var from = message.FromDisplay == message.FromAddress || message.FromDisplay.Length == 0
            ? message.FromAddress : $"{message.FromDisplay} <{message.FromAddress}>";
        (string Name, string? Value)[] lines =
        [
            ("差出人", from),
            ("宛先", message.ToRecipients.Replace(";", "; ")),
            ("Cc", message.CcRecipients?.Replace(";", "; ")),
            ("日時", message.Date.ToLocalTime().ToString("yyyy/MM/dd HH:mm")),
            ("添付", string.Join("、", attachments)),
        ];
        var header = $"""
            <div style="all:initial;display:block;font:13px/1.6 'Yu Gothic UI','Meiryo',sans-serif;color:#000;border-bottom:1px solid #999;padding:0 0 10px;margin:0 0 16px">
            <div style="font-size:19px;font-weight:bold">{WebUtility.HtmlEncode(message.Subject)}</div>
            {string.Concat(lines.Where(l => !string.IsNullOrWhiteSpace(l.Value)).Select(l => $"<div>{l.Name}: {WebUtility.HtmlEncode(l.Value)}</div>"))}
            </div>
            """;

        if (!isHtml)
            return $"""
                <html><body style="color:#000;background:#fff">{header}
                <pre style="font:13px/1.6 'Yu Gothic UI','Meiryo',sans-serif;white-space:pre-wrap;overflow-wrap:anywhere;margin:0">{WebUtility.HtmlEncode(body)}</pre></body></html>
                """;

        var tag = BodyTag().Match(body);
        return tag.Success ? body.Insert(tag.Index + tag.Length, header) : header + body;
    }
}
