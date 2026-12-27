using System.Net; // WebUtility, because HtmlAgilityPack's own decoder garbles numeric emoji
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace MailClient.ViewModels.Shell;

// Readable plain text for quoting an HTML message in a reply or forward: keeps paragraphs, lists,
// link targets and quote levels. (SnippetBuilder flattens everything into one line instead.)
public static partial class HtmlToText
{
    private static readonly HashSet<string> Skipped = ["head", "script", "style", "title", "template", "noscript"];

    // Set apart by an empty line; Blocks merely start on a line of their own.
    private static readonly HashSet<string> Paragraphs = ["p", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "blockquote", "pre"];
    private static readonly HashSet<string> Blocks =
    [
        "div", "li", "tr", "table", "section", "article", "header", "footer", "main", "address", "dl", "dt", "dd", "center", "form", "hr",
    ];

    public static string Convert(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var writer = new Writer();
        var linkStarts = new Stack<int>();
        var preformatted = 0;

        // An explicit stack rather than recursion: the nesting depth is up to the sender, and a
        // stack overflow would take the whole app down.
        var pending = new Stack<(HtmlNode Node, bool Leaving)>();
        pending.Push((doc.DocumentNode, false));
        while (pending.TryPop(out var item))
        {
            var (node, leaving) = item;
            if (node.NodeType == HtmlNodeType.Text)
            {
                writer.Text(WebUtility.HtmlDecode(node.InnerText), preformatted > 0);
                continue;
            }
            if (node.NodeType == HtmlNodeType.Comment)
                continue;

            var name = node.Name;
            if (!leaving)
            {
                if (Skipped.Contains(name) || HiddenStyle().IsMatch(node.GetAttributeValue("style", string.Empty)))
                    continue;

                pending.Push((node, true));
                for (var child = node.LastChild; child is not null; child = child.PreviousSibling)
                    pending.Push((child, false));
            }

            if (Paragraphs.Contains(name))
                writer.Break(IsNestedList(node) ? 1 : 2);
            else if (Blocks.Contains(name))
                writer.Break(1);

            switch (name)
            {
                case "br" when !leaving:
                    writer.LineBreak();
                    break;
                case "hr" when !leaving:
                    writer.Text("----------", false);
                    break;
                case "li" when !leaving:
                    writer.Text(ListMarker(node), true);
                    break;
                case "td" or "th" when leaving:
                    writer.Text(" ", false);
                    break;
                case "img" when !leaving:
                    var alt = WebUtility.HtmlDecode(node.GetAttributeValue("alt", string.Empty)).Trim();
                    if (alt.Length > 0)
                        writer.Text($"[画像: {alt}]", false);
                    break;
                case "pre":
                    preformatted += leaving ? -1 : 1;
                    break;
                case "blockquote":
                    writer.QuoteLevel += leaving ? -1 : 1;
                    break;
                case "a" when !leaving:
                    linkStarts.Push(writer.Length);
                    break;
                case "a":
                    WriteLinkTarget(writer, linkStarts.Pop(), node);
                    break;
            }
        }

        return writer.ToString();
    }

    private static void WriteLinkTarget(Writer writer, int start, HtmlNode link)
    {
        var target = WebUtility.HtmlDecode(link.GetAttributeValue("href", string.Empty)).Trim();
        var label = writer.Since(start).Trim();
        if (label.Length == 0
            || !Uri.TryCreate(target, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return;

        // No need to repeat an address that is already written out.
        static string Bare(string url) => Scheme().Replace(url, string.Empty).TrimEnd('/');
        if (!string.Equals(Bare(label), Bare(target), StringComparison.OrdinalIgnoreCase))
            writer.Append($" <{target}>");
    }

    private static bool IsNestedList(HtmlNode node) =>
        node.Name is "ul" or "ol" && node.ParentNode?.Name is "li" or "ul" or "ol";

    private static string ListMarker(HtmlNode item)
    {
        var depth = item.Ancestors().Count(a => a.Name is "ul" or "ol");
        var marker = "- ";
        if (item.ParentNode?.Name == "ol")
        {
            var number = 1;
            for (var previous = item.PreviousSibling; previous is not null; previous = previous.PreviousSibling)
            {
                if (previous.Name == "li")
                    number++;
            }
            marker = $"{number}. ";
        }
        return new string(' ', Math.Clamp(depth - 1, 0, 8) * 2) + marker;
    }

    [GeneratedRegex(@"display\s*:\s*none", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenStyle();

    [GeneratedRegex(@"^https?://", RegexOptions.IgnoreCase)]
    private static partial Regex Scheme();

    private sealed class Writer
    {
        private readonly StringBuilder _text = new();
        private int _breaks;
        private bool _space;

        public int QuoteLevel { get; set; }
        public int Length => _text.Length;
        public string Since(int start) => _text.ToString(start, _text.Length - start);
        public void Append(string text) => _text.Append(text);

        // At least this many newlines before whatever comes next; adjacent blocks share them.
        public void Break(int count)
        {
            _breaks = Math.Max(_breaks, count);
            _space = false;
        }

        public void LineBreak()
        {
            _breaks = Math.Min(_breaks + 1, 2);
            _space = false;
        }

        public void Text(string text, bool preserveWhitespace)
        {
            foreach (var c in text)
            {
                // Padding characters marketing mail hides its preview text with.
                if (c is '\u00AD' or '\u034F' or '\u200B' or '\u200C' or '\uFEFF' or '\r')
                    continue;

                if (preserveWhitespace && c == '\n')
                    LineBreak();
                else if (preserveWhitespace || !char.IsWhiteSpace(c))
                    Write(c == '\u00A0' ? ' ' : c);
                else
                    _space = true;
            }
        }

        private void Write(char c)
        {
            if (_text.Length == 0 || _breaks > 0)
            {
                if (_text.Length > 0)
                    _text.Append('\n', _breaks);
                _text.Insert(_text.Length, "> ", QuoteLevel);
            }
            else if (_space && _text[^1] != ' ')
            {
                _text.Append(' ');
            }
            _breaks = 0;
            _space = false;
            _text.Append(c);
        }

        public override string ToString() =>
            string.Join('\n', _text.ToString().Split('\n').Select(line => line.TrimEnd())).Trim('\n');
    }
}
