using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Shell;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class ConversationTests
{
    private readonly MailFolder _inbox = Folder(MailFolderSpecialUse.Inbox), _sent = Folder(MailFolderSpecialUse.Sent), _otherSent = Folder(MailFolderSpecialUse.Sent);
    private readonly List<MailMessage> _stored = [];
    private readonly MessageListViewModel _viewModel;
    private readonly List<bool> _saved = [];

    public ConversationTests()
    {
        var store = Stub.Of<IMessageStore>((method, args) => method == "GetMinUidAsync"
            ? Task.FromResult<uint?>(1)
            : method == "GetInboxesPageAsync"
            ? Task.FromResult<IReadOnlyList<MailMessage>>(
                _stored.Where(m => m.FolderId != _sent.Id && m.FolderId != _otherSent.Id).OrderByDescending(m => m.Date).Take((int)args[1]!).Select(Copy).ToList())
            : Task.FromResult<IReadOnlyList<MailMessage>>(
                _stored.Where(m => m.FolderId == (Guid)args[0]!).OrderByDescending(m => m.Date).Take((int)args[2]!).Select(Copy).ToList()));
        var folders = Stub.Of<IFolderStore>((_, _) => Task.FromResult<IReadOnlyList<MailFolder>>([_inbox, _sent, _otherSent]));
        var settings = Stub.Of<ISettingsStore>((method, args) =>
        {
            if (method == "GetConversationViewAsync")
                return Task.FromResult(true);
            _saved.Add((bool)args[0]!);
            return Task.CompletedTask;
        });
        var sync = new FakeMailSyncService();
        _viewModel = new MessageListViewModel(store, folders, sync, new FakeUiDispatcher(),
            new MessageActionService(store, folders, new FakeOutboxStore(), new FakeOutboxProcessor(), sync),
            new FakeSenderLogoService(), new UndoViewModel(), settings);
    }

    private static MailFolder Folder(MailFolderSpecialUse use) => new()
    {
        Id = Guid.NewGuid(), AccountId = Guid.NewGuid(), ImapFullName = "f", DisplayName = "f", SpecialUse = use, LastSyncedAt = DateTimeOffset.UtcNow,
    };

    // Like the database, a new instance every time.
    private static MailMessage Copy(MailMessage m) => new()
    {
        Id = m.Id, AccountId = m.AccountId, FolderId = m.FolderId, Uid = m.Uid, MessageId = m.MessageId, InReplyTo = m.InReplyTo,
        References = m.References, Subject = m.Subject, FromDisplay = "", FromAddress = "", ToRecipients = "", Date = m.Date, IsRead = m.IsRead,
    };

    private void Add(string id, string? inReplyTo = null, string? references = null, bool isRead = true, MailFolder? folder = null) =>
        _stored.Add(new MailMessage
        {
            Id = Guid.NewGuid(), AccountId = _inbox.AccountId, FolderId = (folder ?? _inbox).Id, Uid = (uint)_stored.Count + 1,
            MessageId = id, InReplyTo = inReplyTo, References = references, Subject = id, FromDisplay = "", FromAddress = "",
            ToRecipients = "", Date = DateTimeOffset.UnixEpoch.AddDays(_stored.Count), IsRead = isRead,
        });

    [Fact]
    public async Task AllInboxes_IncludeTheRepliesFromEveryAccount()
    {
        Add("a");
        Add("b", folder: Folder(MailFolderSpecialUse.Inbox));
        Add("re-a", "a", folder: _sent);
        Add("re-b", "b", folder: _otherSent);
        await _viewModel.LoadAsync(new MailFolder
        {
            Id = Guid.NewGuid(), AccountId = Guid.Empty, DisplayName = "", SpecialUse = MailFolderSpecialUse.AllInboxes,
        });

        Assert.Equal(["b ▸ 2件", "a ▸ 2件"], _viewModel.Messages.Select(m => $"{m.Subject} {m.ConversationLabel}"));
        Assert.False(_viewModel.CanLoadMore);
    }

    private string Rows => string.Join(" ", _viewModel.Messages.Select(m => (m.IsConversationChild ? "-" : "") + m.Subject));

    private MailMessage Row(string subject) => _viewModel.Messages.Single(m => m.Subject == subject);

    [Fact]
    public async Task RepliesShareARow_WhichCanBeOpenedOut()
    {
        Add("a1", isRead: false);
        Add("b1");
        Add("a2", inReplyTo: "<a1>");
        Add("mine", references: "a1 a2", folder: _sent);
        Add("unrelated", folder: _sent);
        Add("a3", references: "a1 a2 mine");
        Add("c1");
        await _viewModel.LoadAsync(_inbox);
        Assert.Equal("c1 a3 b1", Rows);
        Assert.Equal((null, "▸ 4件・未読1"), (Row("c1").ConversationLabel, Row("a3").ConversationLabel));

        await _viewModel.ToggleConversationAsync(Row("a3"));
        Assert.Equal("c1 a3 -mine -a2 -a1 b1", Rows);
        Assert.Equal("▾ 4件", Row("a3").ConversationLabel);

        // A new message takes the lead, and the conversation stays open.
        Add("a4", inReplyTo: "a3");
        await _viewModel.RefreshCurrentAsync();
        Assert.Equal("a4 -a3 -mine -a2 -a1 c1 b1", Rows);
        Assert.Null(Row("a3").ConversationLabel);

        await _viewModel.ToggleConversationAsync(Row("a4"));
        Assert.Equal("a4 c1 b1", Rows);
        _viewModel.IsConversationView = false;
        Assert.Equal("a4 c1 a3 a2 b1 a1", Rows);
        Assert.All(_viewModel.Messages, m => Assert.Null(m.ConversationLabel));
        Assert.Equal([false], _saved);
    }

    [Fact]
    public async Task ARowStandsForItsFoldedUpMessages_ButNotForSentOnes()
    {
        Add("a1");
        Add("mine", inReplyTo: "a1", folder: _sent);
        Add("a2", inReplyTo: "mine");
        Add("b1");
        await _viewModel.LoadAsync(_inbox);
        Assert.Equal(["b1", "a2", "a1"], _viewModel.WithConversations(_viewModel.Messages).Select(m => m.Subject));

        await _viewModel.ToggleConversationAsync(Row("a2"));
        Assert.Equal(["a2"], _viewModel.WithConversations([Row("a2")]).Select(m => m.Subject));
    }

    [Fact]
    public async Task OwnMessagesAlone_AndCopiesToOneself_AddNothing()
    {
        Add("self");
        Add("self", folder: _sent);
        Add("no-reply-yet", folder: _sent);
        await _viewModel.LoadAsync(_inbox);
        Assert.Equal("self", Rows);
        Assert.Null(Row("self").ConversationLabel);
    }

    [Fact]
    public async Task MoreMessages_AreCountedByWhatIsLoaded_NotByRows()
    {
        for (var i = 0; i < 450; i++)
            Add($"x{i}", references: "x0");
        await _viewModel.LoadAsync(_inbox);
        Assert.Equal((1, "▸ 200件", true), (_viewModel.Messages.Count, _viewModel.Messages[0].ConversationLabel, _viewModel.CanLoadMore));
        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal((1, "▸ 450件"), (_viewModel.Messages.Count, _viewModel.Messages[0].ConversationLabel));
    }
}
