using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace MailClient.ViewModels.Shell;

// Looks for signs that a link in a message doesn't lead where the reader thinks it does.
public static partial class LinkInspector
{
    // What to warn about before opening the link; null = nothing suspicious.
    public static string? FindProblem(string? html, Uri link)
    {
        if (link.UserInfo.Length > 0)
            return $"アドレスの途中に「@」があり、実際の接続先は「{link.Host}」です。";
        if (link.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
            return $"接続先が名前ではなく番号（{link.Host}）で指定されています。";
        if (link.IdnHost.Contains("xn--", StringComparison.OrdinalIgnoreCase) && !Japanese().IsMatch(UnicodeHost(link)))
            return $"接続先「{UnicodeHost(link)}」には、よく似た別の文字が使われている可能性があります（正確な名前: {link.IdnHost}）。";

        return ClaimedHost(html, link) is { } claimed && !IsSameSite(claimed, link.IdnHost)
            ? $"メールには「{claimed}」と表示されていますが、実際の接続先は「{link.Host}」です。"
            : null;
    }

    private static string UnicodeHost(Uri link)
    {
        try
        {
            return new IdnMapping().GetUnicode(link.IdnHost);
        }
        catch (ArgumentException)
        {
            return link.IdnHost;
        }
    }

    // The site that the text of the link names, if it reads like an address.
    private static string? ClaimedHost(string? html, Uri link)
    {
        if (string.IsNullOrEmpty(html))
            return null;

        var document = new HtmlDocument();
        document.LoadHtml(html);
        foreach (var anchor in document.DocumentNode.Descendants("a"))
        {
            var href = WebUtility.HtmlDecode(anchor.GetAttributeValue("href", string.Empty)).Trim();
            if (!Uri.TryCreate(href, UriKind.Absolute, out var target) || target.AbsoluteUri != link.AbsoluteUri)
                continue;

            var shown = Address().Match(WebUtility.HtmlDecode(anchor.InnerText));
            if (shown.Success && !IsSameSite(shown.Groups["host"].Value, link.IdnHost))
                return shown.Groups["host"].Value.ToLowerInvariant();
        }
        return null;
    }

    private static bool IsSameSite(string a, string b) => Site(a).Equals(Site(b), StringComparison.OrdinalIgnoreCase);

    // example.com of mail.example.com, example.co.jp of www.example.co.jp.
    private static string Site(string host)
    {
        var labels = host.TrimEnd('.').Split('.');
        var count = labels.Length > 2 && labels[^1].Length == 2 && labels[^2].Length <= 3 ? 3 : 2;
        return string.Join('.', labels.TakeLast(count));
    }

    // Without "http" or "www", only what can hardly be anything else, such as a file name.
    [GeneratedRegex(@"(?:https?://(?<host>[a-z0-9-]+(?:\.[a-z0-9-]+)+)|(?<![a-z0-9@.-])(?<host>www(?:\.[a-z0-9-]+)+|(?:[a-z0-9-]+\.)+(?:com|net|org|jp|info|biz))(?![a-z0-9@-]))", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    [GeneratedRegex(@"[\u3040-\u30FF\u3400-\u9FFF]")]
    private static partial Regex Japanese();
}
