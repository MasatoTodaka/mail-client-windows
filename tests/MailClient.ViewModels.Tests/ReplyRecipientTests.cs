using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Compose;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class ReplyRecipientTests
{
    [Theory]
    // from, reply-to, to, cc => reply; reply all (to / cc)
    [InlineData("a@x", "a@x", "me@x;b@x", "c@x;ME@x", "a@x", "a@x; b@x", "c@x")]
    [InlineData("a@x", null, "me@x", null, "a@x", "a@x", "")]
    [InlineData("a@x", "", "me@x", "", "a@x", "a@x", "")]
    [InlineData("a@x", "list@x", "list@x", "c@x;b@x", "list@x", "list@x", "c@x; b@x")]
    [InlineData("a@x", "d@x;e@x", "me@x", "d@x", "d@x; e@x", "d@x; e@x", "")]
    [InlineData("me@x", "me@x", "b@x;c@x", "d@x", "b@x; c@x", "b@x; c@x", "d@x")]
    [InlineData("me@x", "me@x", "me@x", "", "me@x", "me@x", "")]
    public void Replies_GoToTheRightPeople(
        string from, string? replyTo, string to, string? cc, string reply, string allTo, string allCc)
    {
        var source = new MailMessage
        {
            Id = Guid.NewGuid(), AccountId = Guid.NewGuid(), FolderId = Guid.NewGuid(), Uid = 1, Subject = "", FromDisplay = "",
            FromAddress = from, ReplyTo = replyTo, ToRecipients = to, CcRecipients = cc, Date = DateTimeOffset.UtcNow,
        };
        var single = New();
        single.Prepare(ComposeMode.Reply, source, null, ownAddress: "me@x");
        Assert.Equal((reply, ""), (single.To, single.Cc));

        var all = New();
        all.Prepare(ComposeMode.ReplyAll, source, null, ownAddress: "me@x");
        Assert.Equal((allTo, allCc), (all.To, all.Cc));
    }

    private static ComposeViewModel New() => new(
        Stub.Of<IAccountStore>((_, _) => null), new FakeOutboxStore(), new FakeOutboxProcessor(), new AppDataPaths("unused"),
        Stub.Of<IDraftStore>((_, _) => null), Stub.Of<IContactStore>((_, _) => null));
}
