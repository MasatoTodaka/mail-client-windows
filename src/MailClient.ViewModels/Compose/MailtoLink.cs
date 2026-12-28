namespace MailClient.ViewModels.Compose;

// mailto:a@x?subject=...&body=...
public sealed record MailtoLink(string To, string Cc, string Subject, string Body)
{
    public static MailtoLink? Parse(string link)
    {
        if (!link.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            return null;

        var parts = link["mailto:".Length..].Split('#')[0].Split('?', 2);
        List<string> to = [Decode(parts[0])], cc = [];
        string subject = string.Empty, body = string.Empty;
        foreach (var field in parts.Length < 2 ? [] : parts[1].Split('&'))
        {
            var pair = field.Split('=', 2);
            var value = pair.Length < 2 ? string.Empty : Decode(pair[1]);
            // Nothing else is taken over: a link must not attach files, or add a hidden recipient.
            switch (pair[0].ToLowerInvariant())
            {
                case "to": to.Add(value); break;
                case "cc": cc.Add(value); break;
                case "subject": subject = value.ReplaceLineEndings(" "); break;
                case "body": body = value.ReplaceLineEndings("\n"); break;
            }
        }
        return new MailtoLink(Join(to), Join(cc), subject, body);

        static string Join(List<string> addresses) => string.Join("; ", addresses.Where(a => a.Length > 0));
        static string Decode(string text) => Uri.UnescapeDataString(text); // "+" stands for itself here
    }
}
