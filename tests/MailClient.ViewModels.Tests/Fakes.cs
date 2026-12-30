using MailClient.Core.Abstractions;
using MailClient.Core.Events;
using MailClient.Core.Models;

namespace MailClient.ViewModels.Tests;

// Minimal stand-ins for MessageListViewModel's constructor dependencies. The tests in this
// project drive ApplyMessages directly via reflection (it's private, and there's no
// InternalsVisibleTo — see MessageListViewModelApplyMessagesTests for why that's the right call),
// so none of these fakes' methods are actually invoked; they only need to exist and compile so a
// MessageListViewModel instance can be constructed.
internal sealed class FakeMessageStore : IMessageStore
{
    public Task<IReadOnlyList<MailMessage>> GetPageAsync(Guid folderId, int skip, int take, CancellationToken ct) => throw new NotImplementedException();
    public Task<MailMessage?> GetByIdAsync(Guid id, CancellationToken ct) => throw new NotImplementedException();
    public Task<MailMessage?> GetByUidAsync(Guid folderId, uint uid, CancellationToken ct) => throw new NotImplementedException();
    public Task<uint?> GetMinUidAsync(Guid folderId, CancellationToken ct) => throw new NotImplementedException();
    public Task<(int Total, int Unread)> GetFolderCountsAsync(Guid folderId, CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<MailMessage>> GetFlaggedPageAsync(Guid accountId, int skip, int take, CancellationToken ct) => throw new NotImplementedException();
    public Task<int> GetFlaggedCountAsync(Guid accountId, CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<MailMessage>> GetInboxesPageAsync(int skip, int take, CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<MailMessage>> GetTodayPageAsync(Guid accountId, int skip, int take, CancellationToken ct) => throw new NotImplementedException();
    public Task<int> GetTodayCountAsync(Guid accountId, CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<MailMessage>> GetByAccountAsync(Guid accountId, CancellationToken ct) => throw new NotImplementedException();
    public Task<int> FixMojibakeSubjectsAsync(CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<MailMessage>> GetDownloadedBodyMessagesAsync(CancellationToken ct) => throw new NotImplementedException();
    public Task SaveAsync(MailMessage message, CancellationToken ct) => throw new NotImplementedException();
    public Task SetReplyHeadersAsync(Guid id, string replyTo, string unsubscribe, CancellationToken ct) => Task.CompletedTask;
    public Task MoveAsync(Guid id, Guid folderId, CancellationToken ct) => throw new NotImplementedException();
    public Task SetServerLocationAsync(Guid id, Guid serverFolderId, uint uid, CancellationToken ct) => throw new NotImplementedException();
    public Task UpdateDateAsync(Guid messageId, DateTimeOffset date, CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<Guid>> GetIdsWithoutBodyAsync(Guid accountId, CancellationToken ct) => throw new NotImplementedException();
    public Task<bool> SetBodyAsync(Guid id, string? textPath, string? htmlPath, string snippet, CancellationToken ct) => throw new NotImplementedException();
    public Task MarkDeletedAsync(Guid id, CancellationToken ct) => throw new NotImplementedException();
    public Task DeleteAsync(Guid id, CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<LocalMessageRef>> GetRefsByServerFolderAsync(Guid folderId, CancellationToken ct) => throw new NotImplementedException();
    public Task CorrectUidsAsync(Guid serverFolderId, IReadOnlyCollection<(LocalMessageRef Message, uint Uid)> corrections, bool forgetContent, CancellationToken ct) => throw new NotImplementedException();
    public Task ApplyServerStatesAsync(IReadOnlyCollection<(LocalMessageRef Message, ServerMessageState State)> changes, CancellationToken ct) => throw new NotImplementedException();
    public Task<bool> DeleteVanishedAsync(LocalMessageRef message, Guid folderId, CancellationToken ct) => throw new NotImplementedException();
    public Task SetReadAsync(Guid id, bool isRead, CancellationToken ct) => throw new NotImplementedException();
    public Task SetAnsweredAsync(Guid id, CancellationToken ct) => throw new NotImplementedException();
    public Task SetFlaggedAsync(Guid id, bool isFlagged, CancellationToken ct) => throw new NotImplementedException();
}

internal sealed class FakeFolderStore : IFolderStore
{
    public Task<IReadOnlyList<MailFolder>> GetAllAsync(CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<MailFolder>> GetByAccountAsync(Guid accountId, CancellationToken ct) => throw new NotImplementedException();
    public Task<MailFolder?> GetByIdAsync(Guid id, CancellationToken ct) => throw new NotImplementedException();
    public Task SaveAsync(MailFolder folder, CancellationToken ct) => throw new NotImplementedException();
    public Task UpdateCountsAsync(Guid folderId, int unreadCount, int totalCount, CancellationToken ct) => throw new NotImplementedException();
    public Task<(int Unread, int Total)?> AdjustCountsAsync(Guid folderId, int unreadDelta, int totalDelta, CancellationToken ct) => throw new NotImplementedException();
    public Task SetSyncStateAsync(Guid folderId, uint uidValidity, uint uidNext, int unreadCount, int totalCount, CancellationToken ct) => throw new NotImplementedException();
    public Task RenameAsync(MailFolder folder, string newFullName, char separator, string newDisplayName, CancellationToken ct) => throw new NotImplementedException();
    public Task DeleteAsync(Guid folderId, CancellationToken ct) => throw new NotImplementedException();
    public Task ReorderAsync(IReadOnlyList<Guid> orderedFolderIds, CancellationToken ct) => throw new NotImplementedException();
}

internal sealed class FakeMailSyncService : IMailSyncService
{
    public Task InitialSyncAsync(Guid accountId, CancellationToken ct) => Task.CompletedTask;
    public Task SyncFolderAsync(Guid folderId, SyncDepth depth, CancellationToken ct) => Task.CompletedTask;
    public Task SyncAllFolderCountsAsync(Guid accountId, CancellationToken ct) => Task.CompletedTask;
    public Task BackfillReceivedDatesAsync(Guid accountId, CancellationToken ct) => Task.CompletedTask;
    public Task AdjustFolderCountsAsync(Guid folderId, int unreadDelta, int totalDelta, CancellationToken ct) => Task.CompletedTask;
    public Task RefreshFlaggedFolderCountAsync(Guid accountId, CancellationToken ct) => Task.CompletedTask;
    public Task RefreshTodayFolderCountAsync(Guid accountId, CancellationToken ct) => Task.CompletedTask;
    public Task StartLiveUpdatesAsync(Guid accountId, CancellationToken ct) => Task.CompletedTask;
    public Task EmptyFolderAsync(Guid folderId, CancellationToken ct) => Task.CompletedTask;
    public Task StopLiveUpdatesAsync(Guid accountId) => Task.CompletedTask;

    public event EventHandler<MessageArrivedEventArgs>? MessageArrived;
    public event EventHandler<FolderSyncedEventArgs>? FolderSynced;
    public event EventHandler<SyncProgressEventArgs>? SyncProgressChanged;
    public event EventHandler<FolderCountsChangedEventArgs>? FolderCountsChanged;
}

internal sealed class FakeUiDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

internal sealed class FakeOutboxStore : IOutboxStore
{
    public Task ReplaceAsync(Guid actionId, IReadOnlyList<OutboxAction> followUps, CancellationToken ct) => throw new NotImplementedException();
    public Task UnblockAsync(Guid actionId, CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<OutboxAction>> GetUnsentAsync(CancellationToken ct) => throw new NotImplementedException();
    public Task EnqueueAsync(OutboxAction action, CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<OutboxAction>> GetPendingAsync(Guid accountId, CancellationToken ct) => throw new NotImplementedException();
    public Task MarkSucceededAsync(Guid actionId, CancellationToken ct) => throw new NotImplementedException();
    public Task MarkFailedAsync(Guid actionId, string error, bool isBlocked, CancellationToken ct) => throw new NotImplementedException();
}

internal sealed class FakeOutboxProcessor : IOutboxProcessor
{
    public Task ProcessAsync(Guid accountId, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> CancelSendAsync(OutboxAction action, CancellationToken ct) => throw new NotImplementedException();
    public event EventHandler<SendFailedEventArgs>? SendFailed { add { } remove { } }
    public event EventHandler? MessageSent { add { } remove { } }
}

internal sealed class FakeSenderLogoService : ISenderLogoService
{
    public Task<string?> GetLogoPathAsync(string emailAddress, CancellationToken ct) => Task.FromResult<string?>(null);

    // Always "cached" so PrefetchLogosAsync (fired unawaited from LoadAsync/RefreshCurrentAsync)
    // sees nothing to fetch and returns immediately — these tests care about ApplyMessages'
    // synchronous diffing, not the logo-prefetch side effect.
    public bool IsLogoCached(string emailAddress) => true;
    public string? GetCachedLogoPath(string emailAddress) => null;
}
