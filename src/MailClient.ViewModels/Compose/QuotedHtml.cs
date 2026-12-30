using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace MailClient.ViewModels.Compose;

// Someone else's HTML, made fit to be quoted in a message written with formatting: styles from style
// sheets are put where they apply, as the sheets can't come along, and the message's own pictures
// become part of it. Pictures from elsewhere leave their description behind: loading them would tell
// the sender, and passing them on would do so for every recipient.
public static partial class QuotedHtml
{
    private const int MaxLength = 500_000; // without pictures; the editor gets slow beyond that
    private const long MaxPictureBytes = 5_000_000;

    private static readonly HashSet<string> Blocks =
        ["center", "section", "article", "header", "footer", "main", "nav", "aside", "address", "figure", "figcaption", "form", "fieldset", "dl", "dt", "dd"];

    // getPicture: content id -> file. null = nothing worth quoting this way.
    public static async Task<string?> CreateAsync(string html, Func<string, Task<byte[]?>> getPicture)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        ApplyStyles(doc);

        var picturesLeft = MaxPictureBytes;
        foreach (var image in doc.DocumentNode.Descendants("img").ToList())
        {
            var source = WebUtility.HtmlDecode(image.GetAttributeValue("src", string.Empty)).Trim();
            if (source.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)
                && await getPicture(Uri.UnescapeDataString(source[4..])) is { } picture
                && TypeOf(picture) is { } type && picture.Length <= picturesLeft)
            {
                picturesLeft -= picture.Length;
                image.SetAttributeValue("src", $"data:image/{type};base64,{Convert.ToBase64String(picture)}");
            }
            else if (!source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || (picturesLeft -= source.Length * 3L / 4) < 0)
            {
                var description = image.GetAttributeValue("alt", string.Empty);
                image.ParentNode.ReplaceChild(doc.CreateTextNode(WebUtility.HtmlEncode(WebUtility.HtmlDecode(description))), image);
            }
        }

        // Or their lines would run together, as only the elements people write with are kept.
        foreach (var block in doc.DocumentNode.Descendants().Where(n => Blocks.Contains(n.Name)).ToList())
        {
            if (block.Name == "center")
                block.SetAttributeValue("align", "center");
            block.Name = "div";
        }

        var body = doc.DocumentNode.SelectSingleNode("//body");
        var content = RichText.Clean((body ?? doc.DocumentNode).InnerHtml);
        if (content.Length - RichText.PictureBytes(content) * 4 / 3 > MaxLength
            || (Shell.HtmlToText.Convert(content).Length == 0 && !content.Contains("<img", StringComparison.Ordinal)))
            return null;

        var style = string.Join(';', new[]
        {
            Color("background-color", body?.GetAttributeValue("bgcolor", string.Empty)),
            Color("color", body?.GetAttributeValue("text", string.Empty)),
            body?.GetAttributeValue("style", string.Empty),
        }.Where(s => !string.IsNullOrEmpty(s)));
        return RichText.Clean(style.Length == 0 ? $"<div>{content}</div>" : $"<div style=\"{style}\">{content}</div>");
    }

    private static string? Color(string property, string? value) =>
        value is not null && ColorValue().IsMatch(value) ? $"{property}:{value}" : null;

    // Goes by the content, as what a message says about its parts isn't always right.
    private static string? TypeOf(byte[] file) => file switch
    {
        [0x89, 0x50, 0x4E, 0x47, ..] => "png",
        [0xFF, 0xD8, 0xFF, ..] => "jpeg",
        [0x47, 0x49, 0x46, 0x38, ..] => "gif",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "webp",
        _ => null,
    };

    private sealed record Rule(string? Tag, string? Id, string[] Classes, int Weight, List<(string Name, string Value)> Declarations);

    private static void ApplyStyles(HtmlDocument doc)
    {
        var rules = new List<Rule>();
        foreach (var sheet in doc.DocumentNode.Descendants("style"))
            ReadRules(sheet.InnerHtml, rules);
        rules = rules.OrderBy(r => r.Weight).ToList(); // keeps the order of equals
        var byKey = rules.Select((rule, index) => (rule, index)).ToLookup(r => r.rule.Id is { } id ? "#" + id
            : r.rule.Classes.Length > 0 ? "." + r.rule.Classes[0] : r.rule.Tag!, StringComparer.Ordinal);

        foreach (var node in doc.DocumentNode.Descendants().Where(n => n.NodeType == HtmlNodeType.Element).ToList())
        {
            var id = node.GetAttributeValue("id", string.Empty);
            var classes = node.GetAttributeValue("class", string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var matching = classes.Distinct().Select(c => "." + c).Append("#" + id).Append(node.Name).SelectMany(key => byKey[key])
                .Where(r => (r.rule.Tag is null || r.rule.Tag == node.Name) && (r.rule.Id is null || r.rule.Id == id) && r.rule.Classes.All(classes.Contains))
                .OrderBy(r => r.index).SelectMany(r => r.rule.Declarations);

            // The later one wins, unless the earlier one is important. Moved to the end, as it may
            // also override part of another property (margin, margin-top).
            var style = new List<(string Name, string Value)>();
            foreach (var declaration in matching.Concat(ReadDeclarations(WebUtility.HtmlDecode(node.GetAttributeValue("style", string.Empty)))))
            {
                var index = style.FindIndex(s => s.Name == declaration.Name);
                if (index >= 0 && IsImportant(style[index].Value) && !IsImportant(declaration.Value))
                    continue;
                if (index >= 0)
                    style.RemoveAt(index);
                style.Add(declaration);
            }

            // Not meant to be seen, which it would be without its style.
            if (style.Any(s => (s.Name == "display" && s.Value.StartsWith("none", StringComparison.OrdinalIgnoreCase))
                || (s.Name == "mso-hide" && s.Value.StartsWith("all", StringComparison.OrdinalIgnoreCase))))
            {
                node.Remove();
                continue;
            }

            node.Attributes.Remove("class"); // may mean something else here
            var kept = string.Join(';', style.Where(s => s.Name[0] != '-' && !s.Name.StartsWith("mso-", StringComparison.Ordinal))
                .Select(s => $"{s.Name}:{s.Value}").Where(RichText.IsWantedCss));
            if (kept.Length > 0)
                node.SetAttributeValue("style", WebUtility.HtmlEncode(kept));
            else
                node.Attributes.Remove("style");
        }
    }

    private static bool IsImportant(string value) => value.EndsWith("!important", StringComparison.OrdinalIgnoreCase);

    // Only plain selectors (tag, class, id). Mail can't rely on more, and @media and the like are for
    // other screens.
    private static void ReadRules(string css, List<Rule> rules)
    {
        css = CssComment().Replace(css, " ").Replace("<!--", " ").Replace("-->", " ");
        for (var at = 0; at < css.Length;)
        {
            var open = css.IndexOf('{', at);
            if (open < 0)
                return;
            var selectors = css[at..open].Trim();
            if (selectors.StartsWith('@'))
            {
                var end = css.IndexOf(';', at);
                if (end >= 0 && end < open)
                {
                    at = end + 1; // @import, @charset
                    continue;
                }
                var depth = 1;
                for (at = open + 1; at < css.Length && depth > 0; at++)
                    depth += css[at] == '{' ? 1 : css[at] == '}' ? -1 : 0;
                continue;
            }

            var close = css.IndexOf('}', open);
            if (close < 0)
                close = css.Length;
            at = Math.Min(close + 1, css.Length);
            var declarations = ReadDeclarations(css[(open + 1)..close]);
            foreach (var selector in selectors.Split(',', StringSplitOptions.TrimEntries))
            {
                if (declarations.Count == 0 || !PlainSelector().IsMatch(selector) || selector.Length == 0)
                    continue;

                var parts = SelectorPart().Matches(selector).Select(m => m.Value).ToList();
                var tag = parts.FirstOrDefault(p => p[0] is not ('.' or '#'))?.ToLowerInvariant();
                var id = parts.FirstOrDefault(p => p[0] == '#')?[1..];
                var classes = parts.Where(p => p[0] == '.').Select(p => p[1..]).ToArray();
                rules.Add(new Rule(tag, id, classes, (id is null ? 0 : 100) + classes.Length * 10 + (tag is null ? 0 : 1), declarations));
            }
        }
    }

    // Semicolons may also be part of a text or an address.
    private static List<(string Name, string Value)> ReadDeclarations(string css)
    {
        var declarations = new List<(string, string)>();
        var current = new StringBuilder();
        var quote = '\0';
        var depth = 0;
        foreach (var c in css.Append(';'))
        {
            if (c == ';' && quote == '\0' && depth == 0)
            {
                var text = current.ToString();
                current.Clear();
                var colon = text.IndexOf(':');
                if (colon > 0 && PropertyName().IsMatch(text[..colon].Trim()) && text[(colon + 1)..].Trim() is { Length: > 0 } value)
                    declarations.Add((text[..colon].Trim().ToLowerInvariant(), value));
                continue;
            }

            if (quote != '\0')
                quote = c == quote ? '\0' : quote;
            else if (c is '"' or '\'')
                quote = c;
            else if (c == '(')
                depth++;
            else if (c == ')' && depth > 0)
                depth--;
            current.Append(c);
        }
        return declarations;
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CssComment();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]*(?:[.#][\w-]+)*$|^(?:[.#][\w-]+)+$")]
    private static partial Regex PlainSelector();

    [GeneratedRegex(@"[.#]?[\w-]+")]
    private static partial Regex SelectorPart();

    [GeneratedRegex(@"^[A-Za-z-]+$")]
    private static partial Regex PropertyName();

    [GeneratedRegex(@"^(?:#[0-9A-Fa-f]{3,8}|[A-Za-z]+)$")]
    private static partial Regex ColorValue();
}
