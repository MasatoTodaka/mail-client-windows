using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Shell;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class BulkActionTests
{
    private static readonly Guid Account = Guid.NewGuid();
    private readonly MailFolder _inbox = Folder("INBOX", MailFolderSpecialUse.Inbox);
    private readonly MailFolder _trash = Folder("Trash", MailFolderSpecialUse.Trash);
    private readonly MailFolder _other = Folder("Other", MailFolderSpecialUse.None);
    private readonly List<OutboxAction> _queued = [];
    private readonly HashSet<Guid> _failing = [];
    private readonly MessageListViewModel _viewModel;
    private TaskCompletionSource? _hold;

    public BulkActionTests()
    {
        var messages = Stub.Of<IMessageStore>((method, args) =>
            method == "MoveAsync" && _failing.Contains((Guid)args[0]!) ? Task.FromException(new IOException("disk"))
            : method == "MoveAsync" && _hold is not null ? _hold.Task
            : Task.CompletedTask);
        var folders = Stub.Of<IFolderStore>((_, _) => Task.FromResult<IReadOnlyList<MailFolder>>([_inbox, _trash, _other]));
        var outbox = Stub.Of<IOutboxStore>((_, args) =>
        {
            _queued.Add((OutboxAction)args[0]!);
            return Task.CompletedTask;
        });
        var sync = new FakeMailSyncService();
        _viewModel = new MessageListViewModel(messages, folders, sync, new FakeUiDispatcher(),
            new MessageActionService(messages, folders, outbox, new FakeOutboxProcessor(), sync), new FakeSenderLogoService());
    }

    private static MailFolder Folder(string name, MailFolderSpecialUse use) => new()
    {
        Id = Guid.NewGuid(), AccountId = Account, ImapFullName = name, DisplayName = name, SpecialUse = use,
    };

    private MailMessage Message(bool isRead = false, bool isFlagged = false, MailFolder? folder = null) => new()
    {
        Id = Guid.NewGuid(), AccountId = Account, FolderId = (folder ?? _inbox).Id, Uid = 1, Subject = "", FromDisplay = "",
        FromAddress = "", ToRecipients = "", Date = DateTimeOffset.UtcNow, IsRead = isRead, IsFlagged = isFlagged,
    };

    [Fact]
    public async Task MixedSelection_EndsUpAllTheSame_AndOnlyChangesAreQueued()
    {
        MailMessage[] messages = [Message(isRead: true, isFlagged: true), Message()];
        await _viewModel.ToggleReadAsync(messages);
        await _viewModel.ToggleFlagAsync(messages);
        Assert.All(messages, m => Assert.True(m.IsRead && m.IsFlagged));
        Assert.Equal([OutboxActionType.MarkRead, OutboxActionType.MarkFlagged], _queued.Select(a => a.Type));

        await _viewModel.ToggleReadAsync(messages);
        await _viewModel.ToggleFlagAsync(messages);
        Assert.All(messages, m => Assert.False(m.IsRead || m.IsFlagged));
    }

    [Fact]
    public async Task OneFailure_DoesNotStopTheOthers_AndIsReported()
    {
        MailMessage[] messages = [Message(), Message(), Message()];
        _failing.Add(messages[1].Id);
        IReadOnlyCollection<Guid> moved = [];
        _viewModel.MessagesMoved += (_, ids) => moved = ids;

        Assert.False(await _viewModel.DeleteAsync(messages));
        Assert.Equal([messages[0].Id, messages[2].Id], moved);
        Assert.Equal(2, _queued.Count);
        Assert.Contains("disk", _viewModel.ErrorMessage);
    }

    [Fact]
    public async Task HoldingDownDelete_MovesAMessageOnce()
    {
        _hold = new TaskCompletionSource();
        var message = Message();
        var first = _viewModel.DeleteAsync([message]);
        await _viewModel.DeleteAsync([message]);
        _hold.SetResult();
        Assert.True(await first);
        Assert.Single(_queued);
    }

    [Fact]
    public async Task DeletingFromTheTrash_SaysWhyNothingHappens()
    {
        Assert.False(await _viewModel.DeleteAsync([Message(folder: _trash)]));
        Assert.Contains("ゴミ箱", _viewModel.ErrorMessage);
        Assert.Empty(_queued);
    }

    [Fact]
    public async Task MoveTargets_LeaveOutTheCommonFolder_AndNeedOneAccount()
    {
        Assert.Equal(["Other", "Trash"], (await _viewModel.GetMoveTargetFoldersAsync([Message(), Message()])).Select(f => f.DisplayName));
        Assert.Equal(3, (await _viewModel.GetMoveTargetFoldersAsync([Message(), Message(folder: _other)])).Count);

        await _viewModel.MoveAsync([Message(), Message(folder: _other)], _other);
        Assert.Equal(_other.Id, Assert.Single(_queued).TargetFolderId);
    }

    [Theory]
    [InlineData("b", "c")]
    [InlineData("d", "c")]
    [InlineData("cd", "b")]
    [InlineData("ac", "d")]
    [InlineData("abcd", null)]
    [InlineData("x", null)]
    public void Neighbor_IsTheNextOne_OrElseThePreviousOne(string leaving, string? expected) =>
        Assert.Equal(expected, MessageListViewModel.Neighbor<string>(["a", "b", "c", "d"], leaving.Contains));
}
