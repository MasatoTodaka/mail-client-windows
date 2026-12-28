using MailClient.ViewModels.Compose;
using MailClient.ViewModels.Shell;
using Xunit;

namespace MailClient.ViewModels.Tests;

public sealed class LinkTests
{
    [Theory]
    [InlineData("https://bank.co.jp/login", "https://evil.example/x", "bank.co.jp")]
    [InlineData("www.bank.co.jp", "https://bank.co.jp.evil.example/", "bank.co.jp")]
    [InlineData("詳しくは bank.com へ", "https://evil.example/", "bank.com")]
    [InlineData("こちら", "https://bank.com@evil.example/", "evil.example")]
    [InlineData("こちら", "http://192.0.2.1/", "192.0.2.1")]
    [InlineData("こちら", "https://\u0430pple.com/", "xn--")]
    [InlineData("https://bank.co.jp/login", "https://www.bank.co.jp/other", null)]
    [InlineData("shop.com", "https://click.mail.shop.com/a?b=1&amp;c=2", null)]
    [InlineData("こちら", "https://evil.example/", null)]
    [InlineData("report.pdf (1.2.3)", "https://example.com/", null)]
    [InlineData("me@bank.com に連絡", "https://example.com/", null)]
    [InlineData("日本語.jp", "https://日本語.jp/", null)]
    public void MisleadingLinks_AreFound(string text, string href, string? expected)
    {
        var problem = LinkInspector.FindProblem($"<p><a href=\"{href}\"><b>{text}</b></a>", new Uri(System.Net.WebUtility.HtmlDecode(href)));
        if (expected is null)
            Assert.Null(problem);
        else
            Assert.Contains(expected, problem);
    }

    [Fact]
    public void Mailto_TakesOverOnlyWhatIsHarmless()
    {
        Assert.Equal(new MailtoLink("a@x; b@x", "c@x", "件名 1+1", "l1\nl2"),
            MailtoLink.Parse("mailto:a@x?to=b@x&cc=c%40x&subject=%E4%BB%B6%E5%90%8D%201+1&body=l1%0D%0Al2&bcc=spy@x&attach=C:/secret"));
        Assert.Null(MailtoLink.Parse("https://x"));
    }
}
