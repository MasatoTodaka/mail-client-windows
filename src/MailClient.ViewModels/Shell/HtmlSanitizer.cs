using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace MailClient.ViewModels.Shell;

// Minimal HTML-email sanitizer: strips script/event-handler execution vectors (WebView2 renders
// this in a real Chromium engine, so unsanitized mail HTML is a real XSS surface) and, unless
// explicitly allowed, blocks everything that would be loaded from elsewhere — the classic
// tracking-pixel vector, matching macOS Mail's default "block remote content" behavior. Going
// through the HTML finds out whether there is anything (to tell the user); what does the blocking
// is a content security policy, which covers every way there is to refer to something. Pictures that came with the message itself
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

        foreach (var name in (string[])["action", "formaction", "ping", "http-equiv"])
        {
            foreach (var node in doc.DocumentNode.Descendants().Where(n => n.Attributes[name] is not null).ToList())
                node.Attributes.Remove(name);
        }

        var blockedAny = doc.DocumentNode.Descendants().Any(RefersToRemoteContent);
        var images = doc.DocumentNode.SelectNodes("//img[@src]");
        if (images is not null)
        {
            foreach (var img in images)
            {
                var src = HtmlEntity.DeEntitize(img.GetAttributeValue("src", string.Empty)).Trim();
                if (!IsRemote(src))
                    continue;

                if (!allowRemoteImages)
                    img.SetAttributeValue("src", string.Empty);
            }
        }

        // After the remote check, which would otherwise take the mapped URLs for remote ones.
        MapContentIds(doc, mapContentId);

        return (WithPolicy(doc.DocumentNode.OuterHtml, allowRemoteImages), blockedAny);
    }

    private static string WithPolicy(string html, bool allowRemoteImages)
    {
        var remote = allowRemoteImages ? " http: https:" : string.Empty;
        var policy = "default-src 'none'; form-action 'none'; base-uri 'none'; "
            + $"img-src data: {ReadingPaneViewModel.InlineImageBaseUrl}{remote}; "
            + $"style-src 'unsafe-inline'{remote}; font-src data:{remote}; media-src data:{remote}";
        var meta = $"<meta http-equiv=\"Content-Security-Policy\" content=\"{policy}\">";

        // It only applies to what comes after it. Not before the doctype, though, which would
        // change how the page is laid out.
        var doctype = Doctype().Match(html);
        return html.Insert(doctype.Success ? doctype.Length : 0, meta);
    }

    [GeneratedRegex(@"^\s*(?:<!--(?:(?!-->).)*-->\s*)*<!doctype[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Doctype();

    private static bool RefersToRemoteContent(HtmlNode node)
    {
        // Not href: links only go anywhere when clicked.
        foreach (var name in (string[])["src", "background", "poster"])
        {
            if (IsRemote(HtmlEntity.DeEntitize(node.GetAttributeValue(name, string.Empty)).Trim()))
                return true;
        }
        if (node.Name is "image" or "use" or "feimage"
            && (IsRemote(node.GetAttributeValue("href", string.Empty)) || IsRemote(node.GetAttributeValue("xlink:href", string.Empty))))
            return true;
        return RemoteUrl().IsMatch(node.GetAttributeValue("srcset", string.Empty))
            || RemoteCss().IsMatch(HtmlEntity.DeEntitize(node.GetAttributeValue("style", string.Empty)))
            || (node.Name == "style" && RemoteCss().IsMatch(node.InnerHtml));
    }

    [GeneratedRegex(@"(?:^|[\s,])(?:https?:)?//", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteUrl();

    [GeneratedRegex(@"(?:url\(\s*['""]?|@import\s+['""])\s*(?:https?:)?//", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteCss();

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
        src.StartsWith("//", StringComparison.Ordinal) || Uri.TryCreate(src, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
