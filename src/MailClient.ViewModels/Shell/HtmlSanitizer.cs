using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace MailClient.ViewModels.Shell;

// Minimal HTML-email sanitizer: strips script/event-handler execution vectors (WebView2 renders
// this in a real Chromium engine, so unsanitized mail HTML is a real XSS surface) and, unless
// explicitly allowed, blocks remote <img> loads — the classic tracking-pixel vector, matching
// macOS Mail's default "block remote content" behavior. Pictures that came with the message itself
// (cid: references) aren't remote; mapContentId turns each one into a URL the WebView can load.
internal static partial class HtmlSanitizer
{
    private static readonly string[] DangerousTags = ["script", "iframe", "object", "embed", "link", "meta", "base"];

    public static (string Html, bool BlockedRemoteImages) Sanitize(
        string rawHtml, bool allowRemoteImages, Func<string, string> mapContentId)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(rawHtml);

        foreach (var tag in DangerousTags)
        {
            var nodes = doc.DocumentNode.SelectNodes($"//{tag}");
            if (nodes is null)
                continue;
            foreach (var node in nodes)
                node.Remove();
        }

        foreach (var node in doc.DocumentNode.DescendantsAndSelf().ToList())
        {
            if (node.Attributes is null)
                continue;

            foreach (var attr in node.Attributes.Where(a => a.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase)).ToList())
                node.Attributes.Remove(attr);

            var href = node.Attributes["href"];
            if (href is not null && href.Value.TrimStart().StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                href.Remove();
        }

        var blockedAny = false;
        var images = doc.DocumentNode.SelectNodes("//img[@src]");
        if (images is not null)
        {
            foreach (var img in images)
            {
                var src = img.GetAttributeValue("src", string.Empty);
                if (!IsRemote(src))
                    continue;

                blockedAny = true;
                if (!allowRemoteImages)
                    img.SetAttributeValue("src", string.Empty);
            }
        }

        // After the remote check, which would otherwise take the mapped URLs for remote ones.
        MapContentIds(doc, mapContentId);

        return (doc.DocumentNode.OuterHtml, blockedAny);
    }

    private static void MapContentIds(HtmlDocument doc, Func<string, string> mapContentId)
    {
        string MapCss(string css) => CssContentIdUrl().Replace(css, m => $"url({Map(m.Groups[1].Value)})");
        string Map(string reference) => mapContentId(Uri.UnescapeDataString(HtmlEntity.DeEntitize(reference).Trim()));

        foreach (var node in doc.DocumentNode.Descendants().ToList())
        {
            foreach (var name in (string[])["src", "background"])
            {
                var value = node.GetAttributeValue(name, string.Empty).Trim();
                if (value.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
                    node.SetAttributeValue(name, Map(value[4..]));
            }

            var style = node.GetAttributeValue("style", string.Empty);
            if (CssContentIdUrl().IsMatch(style))
                node.SetAttributeValue("style", MapCss(style));

            if (node.Name == "style" && CssContentIdUrl().IsMatch(node.InnerHtml))
                node.InnerHtml = MapCss(node.InnerHtml);
        }
    }

    // url(cid:x), with optional quotes, which inside a style attribute may be written as entities.
    [GeneratedRegex(@"url\(\s*(?:['""]|&quot;|&#39;)?\s*cid:(.+?)\s*(?:['""]|&quot;|&#39;)?\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssContentIdUrl();

    private static bool IsRemote(string src) =>
        Uri.TryCreate(src, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
