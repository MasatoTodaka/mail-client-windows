using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Search;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class BodyIndexerTests
{
    [Fact]
    public void SearchText_JoinsWrappedJapanese_AndPrefersHtml()
    {
        Assert.Equal("明日の会議資料です。 See you there", BodyIndexer.ToSearchText("明日の会\r\n議資料です。\n\nSee you\nthere", null));
        Assert.Contains("本文", BodyIndexer.ToSearchText("HTMLで表示してください", "<p>本文</p>"));
        Assert.Equal("text", BodyIndexer.ToSearchText("text", "<p></p>"));
    }

    [Fact]
    public async Task MissingBodies_ComeFromTheirFiles_AndOneBadFileDoesNotStopTheRest()
    {
        var file = Path.GetTempFileName();
        await File.WriteAllTextAsync(file, "本文");
        MailMessage[] messages = [New(null), New(file)];
        Dictionary<Guid, string> indexed = [];
        var store = Stub.Of<IMessageStore>((_, args) => Task.FromResult<MailMessage?>(messages.Single(m => m.Id == (Guid)args[0]!)));
        var index = Stub.Of<ISearchIndex>((method, args) =>
        {
            if (method == "GetUnindexedBodiesAsync")
                return Task.FromResult<IReadOnlyList<Guid>>(messages.Select(m => m.Id).ToList());
            indexed[(Guid)args[0]!] = (string)args[1]!;
            return Task.CompletedTask;
        });

        await new BodyIndexer(store, index).IndexMissingAsync(default);

        Assert.Equal(["preview", "本文"], messages.Select(m => indexed[m.Id]));
        File.Delete(file);

        static MailMessage New(string? path) => new()
        {
            Id = Guid.NewGuid(), AccountId = Guid.NewGuid(), FolderId = Guid.NewGuid(), Uid = 1, Subject = "", FromDisplay = "",
            FromAddress = "", ToRecipients = "", Date = DateTimeOffset.UtcNow, Snippet = "preview", BodyTextPath = path,
        };
    }
}
