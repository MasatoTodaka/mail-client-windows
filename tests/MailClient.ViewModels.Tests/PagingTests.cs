using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Shell;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class PagingTests
{
    private readonly List<MailMessage> _stored = [];
    private readonly MailFolder _folder = new()
    {
        Id = Guid.NewGuid(), AccountId = Guid.NewGuid(), ImapFullName = "INBOX", DisplayName = "", LastSyncedAt = DateTimeOffset.UtcNow,
    };
    private readonly MessageListViewModel _viewModel;
    private int _onServer;
    private uint _lowestUid;
    private int _extended;

    public PagingTests()
    {
        var store = Stub.Of<IMessageStore>((method, args) => method switch
        {
            "GetMinUidAsync" => Task.FromResult<uint?>(_stored.Min(m => m.Uid)),
            _ => Task.FromResult<IReadOnlyList<MailMessage>>(
                _stored.OrderByDescending(m => m.Uid).Skip((int)args[1]!).Take((int)args[2]!).ToList()),
        });
        var sync = Stub.Of<IMailSyncService>((method, args) =>
        {
            if (method == "SyncFolderAsync" && (SyncDepth)args[1]! == SyncDepth.ExtendBackward)
            {
                _extended++;
                var next = _stored.Min(m => m.Uid);
                for (var i = 0; i < 50 && _onServer > 0; i++, _onServer--)
                    _stored.Add(Message(--next));
            }
            return Task.CompletedTask;
        });
        var folders = new FakeFolderStore();
        _viewModel = new MessageListViewModel(store, folders, sync, new FakeUiDispatcher(),
            new MessageActionService(store, folders, new FakeOutboxStore(), new FakeOutboxProcessor(), sync), new FakeSenderLogoService(), new UndoViewModel(),
            Stub.Of<ISettingsStore>((_, _) => Task.FromResult(false)));
    }

    private MailMessage Message(uint uid) => new()
    {
        Id = Guid.NewGuid(), AccountId = _folder.AccountId, FolderId = _folder.Id, Uid = uid, Subject = "", FromDisplay = "",
        FromAddress = "", ToRecipients = "", Date = DateTimeOffset.UnixEpoch.AddDays(uid),
    };

    private void Store(int count, int onServer)
    {
        _onServer = onServer;
        _lowestUid = 1000;
        for (var i = 0; i < count; i++)
            _stored.Add(Message(_lowestUid + (uint)i));
    }

    [Fact]
    public async Task LoadMore_ShowsWhatIsStored_ThenAsksTheServer_UntilNothingIsLeft()
    {
        Store(450, onServer: 60);
        await _viewModel.LoadAsync(_folder);
        Assert.Equal((200, true, 0), (_viewModel.Messages.Count, _viewModel.CanLoadMore, _extended));

        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal((400, 0), (_viewModel.Messages.Count, _extended));
        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal((450, true, 0), (_viewModel.Messages.Count, _viewModel.CanLoadMore, _extended));

        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal((500, 1), (_viewModel.Messages.Count, _extended));
        await _viewModel.RefreshCurrentAsync();
        Assert.Equal(500, _viewModel.Messages.Count);

        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal((510, false), (_viewModel.Messages.Count, _viewModel.CanLoadMore));
        Assert.Equal(_viewModel.Messages.OrderByDescending(m => m.Uid), _viewModel.Messages);
    }

    [Fact]
    public async Task OpeningAFolder_StartsWithOnePageAgain_AlsoForVirtualOnes()
    {
        Store(450, onServer: 0);
        await _viewModel.LoadAsync(_folder);
        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        var flagged = new MailFolder { Id = Guid.NewGuid(), AccountId = _folder.AccountId, DisplayName = "", SpecialUse = MailFolderSpecialUse.Flagged };
        await _viewModel.LoadAsync(flagged);
        Assert.Equal((200, true), (_viewModel.Messages.Count, _viewModel.CanLoadMore));
        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal((450, false, 0), (_viewModel.Messages.Count, _viewModel.CanLoadMore, _extended));
    }
}
