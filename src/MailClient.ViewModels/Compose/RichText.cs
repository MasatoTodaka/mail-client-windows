using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using MimeKit;
using MimeKit.Utils;

namespace MailClient.ViewModels.Compose;

// The HTML of a message written with formatting. While it is being written, pictures are part of it
// as data: URLs; in what is sent they are parts of their own, which is what mail apps can show.
public static partial class RichText
{
    private const string SignatureClass = "signature";
    private const int MaxQuoteLevel = 10;

    // Where nothing inside them is text to keep.
    private static readonly HashSet<string> Dropped =
        ["script", "style", "head", "title", "meta", "link", "base", "template", "noscript", "iframe", "object", "embed", "svg", "math", "select", "textarea", "button"];

    // Whatever else gets pasted in only leaves its content behind.
    private static readonly HashSet<string> Allowed =
    [
        "b", "strong", "i", "em", "u", "s", "strike", "del", "sub", "sup", "small", "code", "font", "span", "a", "br", "hr", "img",
        "p", "div", "pre", "blockquote", "ul", "ol", "li", "h1", "h2", "h3", "h4", "h5", "h6",
        "table", "caption", "thead", "tbody", "tfoot", "tr", "td", "th",
    ];

    private static readonly HashSet<string> AllowedAttributes =
        ["alt", "title", "bgcolor", "width", "height", "color", "face", "size", "align", "valign", "colspan", "rowspan", "border", "cellpadding", "cellspacing", "start"];

    // The signature is marked, if the text ends in it, so that it can be replaced later.
    public static string FromText(string text, string signature)
    {
        text = text.ReplaceLineEndings("\n");
        signature = signature.Trim('\n');
        var hasSignature = signature.Length > 0 && text.EndsWith("\n" + signature, StringComparison.Ordinal);
        var html = new StringBuilder();
        AppendLines(html, (hasSignature ? text[..^(signature.Length + 1)] : text).Split('\n'), 0);
        if (hasSignature)
            html.Append(SignatureHtml(signature));
        return html.ToString();
    }

    private static string SignatureHtml(string signature)
    {
        var html = new StringBuilder($"<div class=\"{SignatureClass}\">");
        AppendLines(html, signature.Split('\n'), MaxQuoteLevel);
        return html.Append("</div>").ToString();
    }

    private static void AppendLines(StringBuilder html, IReadOnlyList<string> lines, int quoteLevel)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (quoteLevel < MaxQuoteLevel && lines[i].StartsWith('>'))
            {
                var quoted = lines.Skip(i).TakeWhile(l => l.StartsWith('>')).Select(l => l.StartsWith("> ") ? l[2..] : l[1..]).ToList();
                html.Append("<blockquote>");
                AppendLines(html, quoted, quoteLevel + 1);
                html.Append("</blockquote>");
                i += quoted.Count - 1;
                continue;
            }

            // HTML would otherwise merge spaces.
            var line = WebUtility.HtmlEncode(lines[i]).Replace("  ", " &nbsp;");
            html.Append("<div>").Append(line.Length == 0 ? "<br>" : line).Append("</div>");
        }
    }

    // Leaves it alone if the user has changed it.
    public static string ReplaceSignature(string html, string old, string signature)
    {
        (old, signature) = (old.Trim('\n'), signature.Trim('\n'));
        var doc = Load(html);
        var node = doc.DocumentNode.Descendants("div").LastOrDefault(IsSignature);
        if (node is null)
            return old.Length > 0 || signature.Length == 0 ? html : html + "<div><br></div>" + SignatureHtml(signature);
        if (Shell.HtmlToText.Convert(node.OuterHtml) != Shell.HtmlToText.Convert(SignatureHtml(old)))
            return html;

        node.ParentNode.ReplaceChild(HtmlNode.CreateNode(SignatureHtml(signature)), node);
        return doc.DocumentNode.OuterHtml;
    }

    private static bool IsSignature(HtmlNode node) => node.GetAttributeValue("class", string.Empty) == SignatureClass;

    private static HtmlDocument Load(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc;
    }

    // Only what belongs in a message: parts of web pages and documents get pasted in, too.
    public static string Clean(string html) => Clean(Load(html)).DocumentNode.OuterHtml;

    private static HtmlDocument Clean(HtmlDocument doc)
    {
        foreach (var node in doc.DocumentNode.Descendants().ToList())
        {
            if (node.NodeType == HtmlNodeType.Text)
                continue;
            if (node.NodeType == HtmlNodeType.Comment || Dropped.Contains(node.Name)
                || (node.Name == "img" && !ImageData().IsMatch(node.GetAttributeValue("src", string.Empty))))
            {
                node.Remove();
                continue;
            }
            if (!Allowed.Contains(node.Name))
            {
                node.ParentNode?.RemoveChild(node, keepGrandChildren: true);
                continue;
            }

            foreach (var attribute in node.Attributes.ToList())
            {
                if (!IsAllowed(node, attribute))
                    attribute.Remove();
            }
        }
        return doc;
    }

    private static bool IsAllowed(HtmlNode node, HtmlAttribute attribute)
    {
        var value = HtmlEntity.DeEntitize(attribute.Value).Trim();
        return attribute.Name switch
        {
            "class" => node.Name == "div" && value == SignatureClass,
            "src" => node.Name == "img", // see above
            "href" => node.Name == "a" && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto",
            "style" => IsWantedCss(value),
            _ => AllowedAttributes.Contains(attribute.Name),
        };
    }

    internal static bool IsWantedCss(string css) => !UnwantedCss().IsMatch(css);

    // How much the pictures in it add to a message.
    public static long PictureBytes(string html) => ImageData().Matches(html).Sum(m => (long)m.Groups[2].Length) * 3 / 4;

    // Sets what the message says, along with the pictures.
    public static void Apply(BodyBuilder builder, string html)
    {
        var doc = Clean(Load(html));
        foreach (var image in doc.DocumentNode.Descendants("img").ToList())
        {
            var data = ImageData().Match(image.GetAttributeValue("src", string.Empty));
            byte[] content;
            try
            {
                content = Convert.FromBase64String(data.Groups[2].Value);
            }
            catch (FormatException)
            {
                image.Remove();
                continue;
            }

            var type = data.Groups[1].Value.ToLowerInvariant();
            var resource = builder.LinkedResources.Add(
                $"image{builder.LinkedResources.Count + 1}.{(type == "jpeg" ? "jpg" : type)}", content, new ContentType("image", type));
            resource.ContentId = MimeUtils.GenerateMessageId();
            image.SetAttributeValue("src", $"cid:{resource.ContentId}");
        }

        // What mail apps have no style of their own for.
        foreach (var quote in doc.DocumentNode.Descendants("blockquote").Where(q => q.Attributes["style"] is null))
            quote.SetAttributeValue("style", "margin:0 0 0 4px;padding-left:10px;border-left:2px solid #bbb;color:#555");
        builder.TextBody = Shell.HtmlToText.Convert(html).ReplaceLineEndings("\r\n");
        builder.HtmlBody = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head>"
            + $"<body><div style=\"font-family:'Yu Gothic UI',Meiryo,'Hiragino Sans',sans-serif;font-size:14px\">{doc.DocumentNode.OuterHtml}</div></body></html>";
    }

    // The way back, for a message that wasn't sent after all. null = it has no formatting.
    public static string? FromMessage(MimeMessage message)
    {
        if (message.HtmlBody is not { } html)
            return null;

        var doc = Load(html);
        foreach (var image in doc.DocumentNode.Descendants("img").ToList())
        {
            var source = HtmlEntity.DeEntitize(image.GetAttributeValue("src", string.Empty));
            if (source.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)
                && message.BodyParts.OfType<MimePart>().FirstOrDefault(p => p.ContentId == source[4..]) is { Content: { } content } part)
            {
                using var stream = new MemoryStream();
                content.DecodeTo(stream);
                image.SetAttributeValue("src", $"data:{part.ContentType.MimeType};base64,{Convert.ToBase64String(stream.ToArray())}");
            }
        }

        // Out of the frame that Apply put around it, or it would get another each time.
        var body = doc.DocumentNode.SelectSingleNode("//body") ?? doc.DocumentNode;
        return Clean((body.ChildNodes is [{ Name: "div" } frame] ? frame : body).InnerHtml);
    }

    [GeneratedRegex("data:image/(png|jpeg|gif|webp);base64,([A-Za-z0-9+/=]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ImageData();

    [GeneratedRegex(@"url\s*\(|expression|position\s*:|display\s*:\s*none|\\|@", RegexOptions.IgnoreCase)]
    private static partial Regex UnwantedCss();
}
