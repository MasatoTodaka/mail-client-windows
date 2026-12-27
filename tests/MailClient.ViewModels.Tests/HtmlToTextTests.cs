using MailClient.ViewModels.Shell;
using Xunit;

namespace MailClient.ViewModels.Tests;

public sealed class HtmlToTextTests
{
    [Theory]
    [InlineData("<p>お世話に<b>なって</b>\n  おります。</p><p>次の段落</p>", "お世話になって おります。\n\n次の段落")]
    [InlineData("<div>a</div><div>b</div>", "a\nb")]
    [InlineData("a<br>b<br><br>c<br><br><br><br>d", "a\nb\n\nc\n\nd")]
    [InlineData("<div>a</div><div><br></div><div>b</div>", "a\n\nb")]
    [InlineData("<div><div><p>a</p></div></div><div><p>b</p></div>", "a\n\nb")]
    [InlineData("<ul><li>a</li><li>b<ul><li>c</li></ul></li></ul>x", "- a\n- b\n  - c\n\nx")]
    [InlineData("<ol><li>a</li><li>b</li></ol>", "1. a\n2. b")]
    [InlineData("<table><tr><td>品名</td><td>数量</td></tr><tr><td>A</td><td>2</td></tr></table>", "品名 数量\nA 2")]
    [InlineData("<ul>\n <li>\n  a </li>\n <li> b</li>\n</ul>", "- a\n- b")]
    [InlineData("<pre>a\n  b</pre>", "a\n  b")]
    [InlineData("a &amp; b&nbsp;&lt;c&gt; &#x1F600;", "a & b <c> 😀")]
    public void KeepsTheStructure(string html, string expected) => Assert.Equal(expected, HtmlToText.Convert(html));

    [Theory]
    [InlineData("<a href='https://example.com/x?a=1&amp;b=2'>詳細</a>はこちら", "詳細 <https://example.com/x?a=1&b=2>はこちら")]
    [InlineData("<a href='https://example.com/'>example.com</a>", "example.com")]
    [InlineData("<a href='mailto:a@example.com'>a@example.com</a>", "a@example.com")]
    [InlineData("<a href='javascript:alert(1)'>x</a>", "x")]
    [InlineData("<a href='https://example.com/'><img src='p.gif'></a>a", "a")]
    [InlineData("<a href='https://example.com/'><img alt='ロゴ'></a>", "[画像: ロゴ] <https://example.com/>")]
    public void KeepsLinkTargets(string html, string expected) => Assert.Equal(expected, HtmlToText.Convert(html));

    [Fact]
    public void QuotesInsideTheMessage_StayQuotes() =>
        Assert.Equal(
            "new\n\n> old\n> line\n\n> > older\n\nend",
            HtmlToText.Convert("new<blockquote>old<br>line<blockquote>older</blockquote></blockquote>end"));

    [Theory]
    [InlineData("<html><head><title>t</title><style>p{}</style></head><body><!-- c --><script>x()</script><p>a</p></body></html>", "a")]
    [InlineData("<div style='DISPLAY : none'>preheader</div>a&#847;&zwnj;", "a")]
    [InlineData("<img src='cid:x'>", "")]
    [InlineData(null, "")]
    public void LeavesOutWhatIsNotShown(string? html, string expected) => Assert.Equal(expected, HtmlToText.Convert(html));

    [Fact]
    public void DeepNesting_DoesNotOverflowTheStack()
    {
        var html = string.Concat(Enumerable.Repeat("<div>", 20_000)) + "deep";
        Assert.Equal("deep", HtmlToText.Convert(html));
    }
}
