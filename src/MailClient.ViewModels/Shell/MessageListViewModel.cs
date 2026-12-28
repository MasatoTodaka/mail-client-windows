using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core.Abstractions;
using MailClient.Core.Events;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;

namespace MailClient.ViewModels.Shell;

// M4: loads (and, on first view, synchronizes) the selected folder's most recent headers.
// M5: reports which message the user opened, and can be told to refresh (e.g. after the
// reading pane marks a message read) so the list's unread styling stays in sync.
// M8: also refreshes automatically whenever the folder currently displayed has been synchronized,
// be it because it was opened or because IMAP IDLE/polling reported a change.
public sealed partial class MessageListViewModel : ViewModelBase
{
    private const int PageSize = 200;

    private readonly IMessageStore _messageStore;
    private readonly IFolderStore _folderStore;
    private readonly IMailSyncService _syncService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly MessageActionService _messageActions;
    private readonly ISenderLogoService _senderLogoService;
    private readonly UndoViewModel _undo;
    private readonly ISettingsStore _settingsStore;
    private MailFolder? _currentFolder;
    private DateTimeOffset _lastCatchUp; // of _currentFolder

    // Snapshot of each row's displayed fields as of the last ApplyMessages pass, keyed by message
    // Id — see the comment on ApplyMessages for why this can't just compare against the live
    // MailMessage objects sitting in Messages.
    private readonly Dictionary<Guid, DisplayState> _lastAppliedState = [];

    public MessageListViewModel(
        IMessageStore messageStore,
        IFolderStore folderStore,
        IMailSyncService syncService,
        IUiDispatcher uiDispatcher,
        MessageActionService messageActions,
        ISenderLogoService senderLogoService,
        UndoViewModel undo,
        ISettingsStore settingsStore)
    {
        _messageStore = messageStore;
        _folderStore = folderStore;
        _syncService = syncService;
        _uiDispatcher = uiDispatcher;
        _messageActions = messageActions;
        _senderLogoService = senderLogoService;
        _undo = undo;
        _settingsStore = settingsStore;
        _syncService.FolderSynced += OnFolderSynced;
    }

    public ObservableCollection<MailMessage> Messages { get; } = [];

    [ObservableProperty]
    private string? _folderDisplayName;

    // Drives the "もっと読み込む" button's Visibility. True until proven otherwise, so the button
    // doesn't flash away and back while the very first check is still in flight.
    [ObservableProperty]
    private bool _canLoadMore = true;

    [ObservableProperty]
    private bool _isTrash;

    // One row per conversation.
    [ObservableProperty]
    private bool _isConversationView;

    private bool _isConversationViewLoaded;
    private readonly HashSet<Guid> _expanded = []; // messages of the conversations opened out
    private Conversations? _conversations;
    private IReadOnlyList<Guid> _sentFolderIds = [];

    partial void OnIsConversationViewChanged(bool value)
    {
        if (!_isConversationViewLoaded)
            return; // being loaded

        _ = _settingsStore.SetConversationViewAsync(value, CancellationToken.None);
        _ = ShowAsync();

        async Task ShowAsync()
        {
            await RefreshCurrentAsync();
            await SyncSentAsync();
        }
    }

    public Task ToggleConversationAsync(MailMessage message)
    {
        if (_conversations?.OthersOf(message) is not { Count: > 0 } others)
            return Task.CompletedTask;

        var ids = others.Select(m => m.Id).Append(message.Id).ToList();
        if (ids.Any(_expanded.Contains))
            _expanded.ExceptWith(ids);
        else
            _expanded.UnionWith(ids);
        return RefreshCurrentAsync();
    }

    // Together with what is folded up behind them.
    public IReadOnlyList<MailMessage> WithConversations(IReadOnlyList<MailMessage> messages) =>
        messages.SelectMany(m => (_conversations?.HiddenBehind(m) ?? []).Prepend(m)).DistinctBy(m => m.Id).ToList();

    // The user's own replies are part of a conversation, but their folder may never have been opened.
    private async Task SyncSentAsync()
    {
        foreach (var sentFolderId in _sentFolderIds)
        {
            try
            {
                await _syncService.SyncFolderAsync(sentFolderId, SyncDepth.RecentOnly, CancellationToken.None);
            }
            catch
            {
                // Offline: what is stored has to do.
            }
        }
    }

    public event EventHandler<MailMessage>? MessageSelected;

    [RelayCommand]
    private void SelectMessage(MailMessage message) => MessageSelected?.Invoke(this, message);

    public async Task LoadAsync(MailFolder folder)
    {
        _currentFolder = folder;
        _limit = PageSize;
        _isOldestLoaded = false;
        _expanded.Clear();
        FolderDisplayName = folder.DisplayName;
        IsTrash = folder.SpecialUse == MailFolderSpecialUse.Trash;
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            if (!_isConversationViewLoaded)
            {
                IsConversationView = await _settingsStore.GetConversationViewAsync(CancellationToken.None);
                _isConversationViewLoaded = true;
            }

            // "フラグ付き"/"今日" are virtual aggregates (no ImapFullName) — there's nothing to
            // sync from IMAP directly; they just reflect locally-known messages.
            var isFirstView = folder.LastSyncedAt is null;
            if (!IsVirtualFolder(folder) && isFirstView)
            {
                _lastCatchUp = DateTimeOffset.UtcNow;
                await _syncService.SyncFolderAsync(folder.Id, SyncDepth.RecentOnly, CancellationToken.None);
            }

            var messages = await LoadPageAsync(folder);
            if (!ReferenceEquals(_currentFolder, folder))
                return; // another folder was opened meanwhile

            ApplyMessages(messages);
            _ = PrefetchLogosAsync(messages);
            await UpdateCanLoadMoreAsync(folder);

            // Only the inbox is watched live, so catch up with what happened to the folder since
            // it was last opened. Not awaited: what is stored locally is already on screen, and
            // OnFolderSynced updates it.
            if (HasSource(folder) && (!isFirstView || IsVirtualFolder(folder)))
                _ = CatchUpAsync(folder);
            _ = SyncSentAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"メッセージの取得に失敗しました: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // For coming back to the window: only the inbox is watched live, and not every server reports
    // read/flagged changes even there.
    public Task CatchUpIfOlderThanAsync(TimeSpan age) =>
        _currentFolder is { } folder && HasSource(folder) && DateTimeOffset.UtcNow - _lastCatchUp >= age
            ? CatchUpAsync(folder)
            : Task.CompletedTask;

    private async Task CatchUpAsync(MailFolder folder)
    {
        _lastCatchUp = DateTimeOffset.UtcNow;
        List<Guid> ids = [folder.Id];
        if (folder.SpecialUse == MailFolderSpecialUse.AllInboxes)
            ids = (await _folderStore.GetAllAsync(CancellationToken.None))
                .Where(f => f.SpecialUse == MailFolderSpecialUse.Inbox).Select(f => f.Id).ToList();
        await Task.WhenAll(ids.Select(async id => // one account being offline doesn't concern the others
        {
            try
            {
                await _syncService.SyncFolderAsync(id, SyncDepth.RecentOnly, CancellationToken.None);
            }
            catch
            {
                // Offline: the stored messages stay as they are, which is not worth an error.
            }
        }));
    }

    // Shows one more page: from local storage as long as there is more, then from the server
    // (SyncDepth.ExtendBackward).
    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (_currentFolder is not { } folder)
            return;

        ErrorMessage = null;
        IsBusy = true;
        try
        {
            var isLocal = _hasMoreLocally;
            _limit = _loaded.Count + PageSize;
            if (!isLocal && !IsVirtualFolder(folder))
            {
                var before = await _messageStore.GetMinUidAsync(folder.Id, CancellationToken.None);
                await _syncService.SyncFolderAsync(folder.Id, SyncDepth.ExtendBackward, CancellationToken.None);

                // UIDs don't have to start at 1, so only asking tells that there is nothing older.
                if (ReferenceEquals(_currentFolder, folder))
                    _isOldestLoaded = before == await _messageStore.GetMinUidAsync(folder.Id, CancellationToken.None);
            }
            await RefreshCurrentAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"読み込みに失敗しました: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Re-reads the current folder's messages from local storage (no re-sync) so read/flag
    // state changes made elsewhere (e.g. the reading pane) show up in the list.
    public async Task RefreshCurrentAsync()
    {
        if (_currentFolder is not { } folder)
            return;

        var messages = await LoadPageAsync(folder);
        if (!ReferenceEquals(_currentFolder, folder))
            return; // another folder was opened meanwhile

        ApplyMessages(messages);
        _ = PrefetchLogosAsync(messages);
        await UpdateCanLoadMoreAsync(folder);
    }

    // The server can only have more for a real folder not known down to its oldest message; the
    // virtual ones (フラグ付き/今日) are made up of what is stored here.
    private async Task UpdateCanLoadMoreAsync(MailFolder folder)
    {
        var canLoadMore = _hasMoreLocally;
        if (!canLoadMore && !IsVirtualFolder(folder) && !_isOldestLoaded)
            canLoadMore = await _messageStore.GetMinUidAsync(folder.Id, CancellationToken.None) > 1;
        if (ReferenceEquals(_currentFolder, folder))
            CanLoadMore = canLoadMore;
    }

    // In-place diff/reconcile rather than Clear()+Add() — the ListView visually collapses to
    // empty and rebuilds on Clear() (losing scroll position and producing the "jumps like a
    // pull-to-refresh" motion users noticed after every read/flag/logo-driven refresh). Ending
    // up at the same final list via targeted Replace/Move/Insert/Remove keeps everything else
    // in the ListView undisturbed.
    //
    // Every call re-queries the store, so even an unchanged row arrives as a brand new MailMessage
    // instance — replacing the collection slot unconditionally would still touch all ~200 rows on
    // every refresh (each Replace nudges the ListView's item-reveal transition), reproducing the
    // same jump this diff is meant to avoid. Only rows whose displayed fields actually changed
    // since the last pass (per _lastAppliedState) get replaced.
    //
    // Deliberately NOT compared against the live MailMessage sitting in Messages[i]: MessageActionService
    // mutates that exact shared instance in place (e.g. message.IsRead = true) before this runs, so
    // by the time ApplyMessages sees it, the "old" and "new" objects already agree — comparing
    // against them would silently swallow the very change we're here to pick up (this is what
    // broke "既読にする" after the previous fix). _lastAppliedState is a separate snapshot that
    // only this method ever writes, so it still reflects what was actually shown last time.
    //
    // IsRead/IsFlagged (and IsAnswered, the same way) are excluded from that snapshot and handled separately (just below): they're
    // the two fields MessageActionService mutates in place and MailMessage now raises
    // PropertyChanged for, and MessageListView binds Mode=OneWay, so propagating them onto the
    // existing row's setter is enough to update just the unread dot / flag icon — no need to
    // replace the row (which would otherwise recreate its container and disturb its selection
    // highlight) just because the user marked it read or flagged it.
    //
    // forceReplaceAddresses covers a case DisplayState can't see at all: the sender logo Ellipse
    // binds FromAddress through a OneTime converter that only re-checks disk for a cached file when
    // its row's container gets rebound. A freshly-fetched logo landing in PrefetchLogosAsync changes
    // nothing about the row's own fields (FromAddress didn't change), so without this the row would
    // never replace and the new logo would silently never appear until something else about that
    // row happened to change for an unrelated reason.
    private void ApplyMessages(IReadOnlyList<MailMessage> messages, IReadOnlySet<string>? forceReplaceAddresses = null)
    {
        var newIds = messages.Select(m => m.Id).ToHashSet();
        for (var i = Messages.Count - 1; i >= 0; i--)
        {
            if (!newIds.Contains(Messages[i].Id))
            {
                _lastAppliedState.Remove(Messages[i].Id);
                Messages.RemoveAt(i);
            }
        }

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];

            if (i < Messages.Count && Messages[i].Id == message.Id)
            {
                var existing = Messages[i];
                existing.IsRead = message.IsRead;
                existing.IsFlagged = message.IsFlagged;
                existing.IsAnswered = message.IsAnswered;
                existing.Snippet = message.Snippet;
                existing.ConversationLabel = message.ConversationLabel;
                existing.IsConversationChild = message.IsConversationChild;

                var newState = DisplayState.From(message);
                var forceReplace = forceReplaceAddresses is not null && forceReplaceAddresses.Contains(message.FromAddress);
                if (forceReplace || !_lastAppliedState.TryGetValue(message.Id, out var previousState) || previousState != newState)
                {
                    Messages[i] = message;
                    _lastAppliedState[message.Id] = newState;
                }
                continue;
            }

            var existingIndex = -1;
            for (var j = i; j < Messages.Count; j++)
            {
                if (Messages[j].Id == message.Id)
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                Messages.Move(existingIndex, i);
                i--; // now that it is in place, take over its state above
                continue;
            }

            Messages.Insert(i, message);
            _lastAppliedState[message.Id] = DisplayState.From(message);
        }
    }

    // Plain-value snapshot of the message list's DataTemplate-bound fields that are still
    // effectively OneTime (i.e. everything except IsRead/IsFlagged, which are live-notified —
    // see ApplyMessages above), used solely to detect real changes between ApplyMessages passes.
    //
    // Deliberately excludes IsBodyDownloaded/BodyTextPath/BodyHtmlPath: nothing in the row
    // DataTemplate displays them, but ReadingPaneViewModel.FetchAndCacheBodyAsync flips
    // IsBodyDownloaded to true in place on this exact shared instance as soon as a message is
    // opened for the first time (before MarkAsReadAsync even runs) — comparing it here made
    // opening any not-yet-downloaded message look like a "real" change and force a full row
    // replace, which lost the selection highlight and reset the sender logo to its fallback
    // (this is what broke "既読にする際に選択の青色を保つ" after the previous fix).
    private readonly record struct DisplayState(
        uint Uid,
        Guid FolderId,
        string Subject,
        string FromDisplay,
        string FromAddress,
        DateTimeOffset Date,
        bool IsDraft,
        bool HasAttachments)
    {
        public static DisplayState From(MailMessage m) => new(
            m.Uid, m.FolderId, m.Subject, m.FromDisplay, m.FromAddress, m.Date,
            m.IsDraft, m.HasAttachments);
    }

    // Fire-and-forget: makes sure every unique sender domain on the page has its logo cached
    // (a no-op per domain once already cached), then re-applies the page once so any logos that
    // were genuinely fetched just now show up immediately instead of waiting for some unrelated
    // refresh trigger. Calls ApplyMessages directly (not RefreshCurrentAsync) so this doesn't
    // recursively kick off another prefetch pass.
    // How many logo fetches (each up to 3 sequential network hops now that BIMI/Simple
    // Icons/favicon are all tried in priority order — see SenderLogoService) run at once. Purely a
    // throttle, not a hard limit tied to anything about the domains themselves; chosen to match
    // the handful of concurrent connections a browser opens per host, low enough to stay a good
    // network citizen while still being a large win over doing 100+ domains one at a time.
    private const int LogoPrefetchConcurrency = 6;

    private async Task PrefetchLogosAsync(IReadOnlyList<MailMessage> messages)
    {
        try
        {
            var addressesToFetch = messages
                .Select(m => m.FromAddress)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Distinct()
                .Where(a => !_senderLogoService.IsLogoCached(a))
                .ToList();

            if (addressesToFetch.Count == 0)
                return;

            // Fetches used to run one domain at a time, which was fine when each was a single
            // favicon request but got noticeably slow once BIMI (a DNS lookup plus an SVG fetch,
            // tried before Simple Icons and the favicon fallback) made a first-time domain lookup
            // up to three sequential network round trips. Fetching a bounded number of domains
            // concurrently instead cut a full-page first-load from tens of seconds to a few.
            var fetchedAddresses = new ConcurrentBag<string>();
            using var throttle = new SemaphoreSlim(LogoPrefetchConcurrency);
            var fetchTasks = addressesToFetch.Select(async address =>
            {
                await throttle.WaitAsync();
                try
                {
                    if (await _senderLogoService.GetLogoPathAsync(address, CancellationToken.None) is not null)
                        fetchedAddresses.Add(address);
                }
                finally
                {
                    throttle.Release();
                }
            });
            await Task.WhenAll(fetchTasks);

            if (fetchedAddresses.IsEmpty || _currentFolder is not { } folder)
                return;

            var current = await LoadPageAsync(folder);
            if (ReferenceEquals(_currentFolder, folder))
                ApplyMessages(current, fetchedAddresses.ToHashSet());
        }
        catch
        {
            // Best-effort: a logo prefetch failure must never disturb the message list itself.
        }
    }

    private int _limit = PageSize;
    private bool _hasMoreLocally;
    private IReadOnlyList<MailMessage> _loaded = []; // of the current folder, whether shown or folded up
    private bool _isOldestLoaded;

    private async Task<IReadOnlyList<MailMessage>> LoadPageAsync(MailFolder folder)
    {
        int limit = _limit, take = limit + 1; // one more, to know whether there are any
        var messages = folder.SpecialUse switch
        {
            MailFolderSpecialUse.Flagged => await _messageStore.GetFlaggedPageAsync(folder.AccountId, skip: 0, take, CancellationToken.None),
            MailFolderSpecialUse.Today => await _messageStore.GetTodayPageAsync(folder.AccountId, skip: 0, take, CancellationToken.None),
            MailFolderSpecialUse.AllInboxes => await _messageStore.GetInboxesPageAsync(skip: 0, take, CancellationToken.None),
            _ => await _messageStore.GetPageAsync(folder.Id, skip: 0, take, CancellationToken.None),
        };
        var hasMore = messages.Count > limit;
        messages = messages.Take(limit).ToList();

        List<Guid> sentFolderIds = [];
        Conversations? conversations = null;
        if (IsConversationView)
        {
            var isUnified = folder.SpecialUse == MailFolderSpecialUse.AllInboxes;
            List<MailMessage> sent = [];
            if (isUnified || folder.SpecialUse is MailFolderSpecialUse.Inbox or MailFolderSpecialUse.Archive or MailFolderSpecialUse.None)
            {
                var folders = isUnified
                    ? await _folderStore.GetAllAsync(CancellationToken.None)
                    : await _folderStore.GetByAccountAsync(folder.AccountId, CancellationToken.None);
                sentFolderIds = folders.Where(f => f.SpecialUse == MailFolderSpecialUse.Sent)
                    .DistinctBy(f => f.AccountId).Select(f => f.Id).ToList();
                foreach (var id in sentFolderIds)
                    sent.AddRange(await _messageStore.GetPageAsync(id, skip: 0, limit, CancellationToken.None));
                sent = sent.OrderByDescending(m => m.Date).ToList();
            }
            conversations = new Conversations(messages, sent, _expanded);
        }

        if (ReferenceEquals(_currentFolder, folder))
            (_hasMoreLocally, _loaded, _conversations, _sentFolderIds) = (hasMore, messages, conversations, sentFolderIds);
        return conversations?.Rows ?? messages;
    }

    private static bool IsVirtualFolder(MailFolder folder) =>
        folder.SpecialUse is MailFolderSpecialUse.Flagged or MailFolderSpecialUse.Today or MailFolderSpecialUse.AllInboxes;

    // Whether there is something on the server that opening the folder should catch up with.
    private static bool HasSource(MailFolder folder) =>
        !IsVirtualFolder(folder) || folder.SpecialUse == MailFolderSpecialUse.AllInboxes;

    // Available move targets for the right-click "移動" submenu: every real folder of the account,
    // except the one the messages are all in already. None for messages of several accounts.
    // Goes by the messages' own folder (not _currentFolder) since when viewing a virtual
    // aggregate folder, _currentFolder is the virtual folder itself, not where the message
    // actually lives.
    public async Task<IReadOnlyList<MailFolder>> GetMoveTargetFoldersAsync(IReadOnlyList<MailMessage> messages)
    {
        if (messages.Select(m => m.AccountId).Distinct().Count() != 1)
            return [];

        var folders = await _folderStore.GetByAccountAsync(messages[0].AccountId, CancellationToken.None);
        return folders
            .Where(f => f.ImapFullName is not null && messages.Any(m => m.FolderId != f.Id))
            .OrderBy(f => f.DisplayName, StringComparer.Ordinal)
            .ToList();
    }

    // Raised with the ids of messages that have left their folder, from here (not the reading pane).
    public event EventHandler<IReadOnlyCollection<Guid>>? MessagesMoved;

    public event EventHandler? MovesUndone;

    private static readonly TimeSpan UndoTime = TimeSpan.FromSeconds(10);

    // Being moved right now. Holding down Delete must not move the same message twice.
    private readonly HashSet<Guid> _moving = [];

    // The menu and the shortcuts offer one of the two for the whole selection: read if anything is
    // unread, unread if nothing is. Likewise for the flag.
    public static bool WouldMarkRead(IReadOnlyList<MailMessage> messages) => messages.Any(m => !m.IsRead);
    public static bool WouldFlag(IReadOnlyList<MailMessage> messages) => messages.Any(m => !m.IsFlagged);

    public Task ToggleReadAsync(IReadOnlyList<MailMessage> messages)
    {
        var isRead = WouldMarkRead(messages);
        return ForEachAsync(messages, async m =>
        {
            await _messageActions.SetReadAsync(m, isRead, CancellationToken.None);
            return null;
        });
    }

    public Task ToggleFlagAsync(IReadOnlyList<MailMessage> messages)
    {
        var isFlagged = WouldFlag(messages);
        return ForEachAsync(messages, async m =>
        {
            await _messageActions.SetFlaggedAsync(m, isFlagged, CancellationToken.None);
            return null;
        });
    }

    // These three return false if a message had to stay, with the reason in ErrorMessage.
    public Task<bool> DeleteAsync(IReadOnlyList<MailMessage> messages) =>
        MoveAsync(messages, "ゴミ箱に移動しました", m => _messageActions.MoveToSpecialFolderAsync(m, MailFolderSpecialUse.Trash, CancellationToken.None));

    public Task<bool> ArchiveAsync(IReadOnlyList<MailMessage> messages) =>
        MoveAsync(messages, "アーカイブしました", m => _messageActions.MoveToSpecialFolderAsync(m, MailFolderSpecialUse.Archive, CancellationToken.None));

    public Task<bool> MoveAsync(IReadOnlyList<MailMessage> messages, MailFolder target) =>
        MoveAsync(
            messages.Where(m => m.FolderId != target.Id).ToList(),
            $"「{target.DisplayName}」に移動しました",
            m => _messageActions.MoveToFolderAsync(m, target, CancellationToken.None));

    public Task<bool> SetJunkAsync(IReadOnlyList<MailMessage> messages, bool isJunk) => isJunk
        ? MoveAsync(messages, "迷惑メールに移動しました", m => _messageActions.MoveToSpecialFolderAsync(m, MailFolderSpecialUse.Junk, CancellationToken.None))
        : MoveAsync(messages, "受信トレイに戻しました", m => _messageActions.MoveToSpecialFolderAsync(m, MailFolderSpecialUse.Inbox, CancellationToken.None));

    // No way back, so the view asks first.
    public Task<bool> DeletePermanentlyAsync(IReadOnlyList<MailMessage> messages) =>
        MoveAsync(messages, null, async m =>
        {
            await _messageActions.DeletePermanentlyAsync(m, CancellationToken.None);
            return null;
        });

    // The kind of folder all of the messages are in; None if they are in different ones.
    public async Task<MailFolderSpecialUse> GetCommonUseAsync(IReadOnlyList<MailMessage> messages)
    {
        var uses = new HashSet<MailFolderSpecialUse>();
        foreach (var folderId in messages.Select(m => m.FolderId).Distinct())
            uses.Add((await _folderStore.GetByIdAsync(folderId, CancellationToken.None))?.SpecialUse ?? MailFolderSpecialUse.None);
        return uses.Count == 1 ? uses.Single() : MailFolderSpecialUse.None;
    }

    [RelayCommand]
    private async Task EmptyTrashAsync()
    {
        if (_currentFolder is not { SpecialUse: MailFolderSpecialUse.Trash } trash)
            return;

        ErrorMessage = null;
        IsBusy = true;
        var ids = _loaded.Select(m => m.Id).ToList();
        try
        {
            await _messageActions.EmptyFolderAsync(trash, CancellationToken.None);
            MessagesMoved?.Invoke(this, ids);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"ゴミ箱を空にできませんでした: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            await RefreshCurrentAsync();
        }
    }

    private async Task UndoMoveAsync(IReadOnlyList<(Guid Id, Guid FolderId)> moved)
    {
        string? firstError = null;
        foreach (var (id, folderId) in moved)
        {
            try
            {
                var error = await _messageActions.MoveBackAsync(id, folderId, CancellationToken.None);
                firstError ??= error;
            }
            catch (Exception ex)
            {
                firstError ??= $"元に戻せませんでした: {ex.Message}";
            }
        }
        ErrorMessage = firstError;
        MovesUndone?.Invoke(this, EventArgs.Empty);
        await RefreshCurrentAsync();
    }

    // description: what to say when offering to undo it; null = can't be undone.
    private async Task<bool> MoveAsync(IReadOnlyList<MailMessage> messages, string? description, Func<MailMessage, Task<string?>> move)
    {
        var mine = messages.Where(m => _moving.Add(m.Id)).ToList();
        if (mine.Count == 0)
            return true; // under way already

        var moved = new List<(Guid Id, Guid FolderId)>();
        try
        {
            return await ForEachAsync(mine, async m =>
            {
                var error = await move(m);
                if (error is null)
                    moved.Add((m.Id, m.FolderId));
                return error;
            }, () =>
            {
                MessagesMoved?.Invoke(this, moved.Select(m => m.Id).ToList());
                if (description is not null && moved.Count > 0)
                    _undo.Offer(moved.Count == 1 ? description : $"{moved.Count}件を{description}", "元に戻す", UndoTime, () => UndoMoveAsync(moved));
            });
        }
        finally
        {
            foreach (var message in mine)
                _moving.Remove(message.Id);
        }
    }

    // One failure must not keep the others from being done.
    private async Task<bool> ForEachAsync(IReadOnlyList<MailMessage> messages, Func<MailMessage, Task<string?>> action, Action? done = null)
    {
        string? firstError = null;
        foreach (var message in messages)
        {
            string? error;
            try
            {
                error = await action(message);
            }
            catch (Exception ex)
            {
                error = $"操作に失敗しました: {ex.Message}";
            }
            firstError ??= error;
        }
        ErrorMessage = firstError;
        done?.Invoke();
        await RefreshCurrentAsync();
        return firstError is null;
    }

    // What to go on with once some of a list are gone: the one after them, or else the one before.
    public static T? Neighbor<T>(IReadOnlyList<T> items, Func<T, bool> isLeaving) where T : class
    {
        var last = -1;
        for (var i = 0; i < items.Count; i++)
        {
            if (isLeaving(items[i]))
                last = i;
        }
        return last < 0 ? null : items.Skip(last + 1).FirstOrDefault() ?? items.Take(last).LastOrDefault(i => !isLeaving(i));
    }

    // May fire from the IMAP IDLE watcher's background thread, so everything here — including
    // reading _currentFolder — must run after the hop back onto the UI thread.
    private void OnFolderSynced(object? sender, FolderSyncedEventArgs e)
    {
        _uiDispatcher.Post(() =>
        {
            // The virtual folders draw on every real one.
            if (_currentFolder is { } folder && (e.FolderId == folder.Id || _sentFolderIds.Contains(e.FolderId) || IsVirtualFolder(folder)))
                _ = RefreshCurrentAsync();
        });
    }
}
