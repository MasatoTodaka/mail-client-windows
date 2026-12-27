using MailClient.Core.Text;
using Xunit;

namespace MailClient.Infrastructure.Tests;

public sealed class SafeFileNameTests
{
    [Theory]
    [InlineData("請求書 2026.pdf", "請求書 2026.pdf")]
    [InlineData("../../evil.pdf", ".._.._evil.pdf")]
    [InlineData("C:\\Windows\\a.pdf", "C__Windows_a.pdf")]
    [InlineData("a.pdf:stream", "a.pdf_stream")]
    [InlineData("invoice\u202Efdp.exe", "invoicefdp.exe")]
    [InlineData("NUL.txt", "_NUL.txt")]
    [InlineData("name. . ", "name")]
    [InlineData("..", "attachment")]
    [InlineData("", "attachment")]
    [InlineData(null, "attachment")]
    public void From_ReturnsAHarmlessName(string? input, string expected) =>
        Assert.Equal(expected, SafeFileName.From(input));

    [Fact]
    public void From_KeepsTheExtensionOfALongName()
    {
        var result = SafeFileName.From(new string('あ', 300) + ".pdf");
        Assert.Equal(120, result.Length);
        Assert.EndsWith(".pdf", result);
    }
}
