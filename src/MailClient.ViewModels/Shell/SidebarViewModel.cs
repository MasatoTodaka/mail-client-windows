using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core.Abstractions;
using MailClient.Core.Events;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;

namespace MailClient.ViewModels.Shell;

// M3: connects on demand and lists real folders. M4: kicks off INBOX header sync once folders
// are known, and reports which folder the user selected so MessageListViewModel can load it.
// M6: a successful connect is also the natural "we're back online" signal, so it drains any
// actions queued in the Outbox while this account was unreachable.
public sealed partial class SidebarViewModel : ViewModelBase
{
    private readonly IAccountStore _accountStore;
    private readonly IFolderStore _folderStore;
    private readonly ICredentialStore _credentialStore;
    private readonly IMailSyncService _mailSyncService;
    private readonly IOutboxProcessor _outboxProcessor;
    private readonly Func<IImapAccountClient> _imapClientFactory;
    private readonly IFolderManager _folderManager;

    public SidebarViewModel(
        IAccountStore accountStore,
        IFolderStore folderStore,
        ICredentialStore credentialStore,
        IMailSyncService mailSyncService,
        IOutboxProcessor outboxProcessor,
        IUiDispatcher uiDispatcher,
        Func<IImapAccountClient> imapClientFactory,
        IFolderManager folderManager)
    {
        _accountStore = accountStore;
        _folderStore = folderStore;
        _credentialStore = credentialStore;
        _mailSyncService = mailSyncService;
        _outboxProcessor = outboxProcessor;
        _imapClientFactory = imapClientFactory;
        _folderManager = folderManager;

        // FolderCountsChanged can fire from the IMAP IDLE watcher's background thread (same
        // hazard as M10's MessageArrived), so this hop onto the UI thread before touching
        // AccountNode/Folders is required, not optional.
        mailSyncService.FolderCountsChanged += (_, e) => uiDispatcher.Post(() => OnFolderCountsChanged(e));
    }

    public ObservableCollection<AccountNode> Accounts { get; } = [];

    // The entry for all inboxes together; empty with a single account, where it would be no use.
    public ObservableCollection<MailFolder> UnifiedFolders { get; } = [];

    private readonly MailFolder _allInboxes = new()
    {
        Id = new Guid("a11b0c5e-0000-4000-8000-000000000001"),
        AccountId = Guid.Empty,
        DisplayName = "すべての受信トレイ",
        SpecialUse = MailFolderSpecialUse.AllInboxes,
    };

    private void RecalculateUnread(AccountNode node)
    {
        node.RecalculateUnreadTotal();
        _allInboxes.UnreadCount = Accounts.SelectMany(a => a.Folders)
            .Where(f => f.SpecialUse == MailFolderSpecialUse.Inbox).Sum(f => f.UnreadCount);
    }

    public event EventHandler<MailFolder>? FolderSelected;

    [RelayCommand]
    private void SelectFolder(MailFolder folder) => FolderSelected?.Invoke(this, folder);

    [RelayCommand]
    public async Task LoadAsync()
    {
        var accounts = await _accountStore.GetAllAsync(CancellationToken.None);

        Accounts.Clear();
        foreach (var account in accounts)
            Accounts.Add(new AccountNode(account));

        if (Accounts.Count < 2)
            UnifiedFolders.Clear();
        else if (UnifiedFolders.Count == 0)
            UnifiedFolders.Add(_allInboxes);

        foreach (var node in Accounts)
            _ = ConnectAndListFoldersAsync(node);
    }

    [RelayCommand]
    private Task RetryAsync(AccountNode node) => ConnectAndListFoldersAsync(node);

    private void OnFolderCountsChanged(FolderCountsChangedEventArgs e)
    {
        foreach (var node in Accounts)
        {
            if (node.Folders.FirstOrDefault(f => f.Id == e.FolderId) is not { } folder)
                continue;

            folder.UnreadCount = e.UnreadCount;
            folder.TotalCount = e.TotalCount;
            RecalculateUnread(node);
            return;
        }
    }

    public async Task ConnectAndListFoldersAsync(AccountNode node)
    {
        node.ErrorMessage = null;
        node.IsConnecting = true;
        try
        {
            var password = _credentialStore.GetImapPassword(node.Account.Id)
                ?? throw new ImapAuthenticationException("保存されたパスワードが見つかりません。アカウントを再作成してください。");

            var existingFolders = await _folderStore.GetByAccountAsync(node.Account.Id, CancellationToken.None);
            var existingByFullName = existingFolders
                .Where(f => f.ImapFullName is not null)
                .GroupBy(f => f.ImapFullName!)
                .ToDictionary(g => g.Key, g => g.First()); // a duplicate must not lock the user out
            // Newly-discovered folders append after whatever the user has already arranged,
            // rather than defaulting to sort_order 0 and jumping to the front.
            var nextNewSortOrder = existingFolders.Count == 0 ? 0 : existingFolders.Max(f => f.SortOrder) + 1;

            using var client = _imapClientFactory();
            await client.ConnectAsync(node.Account, password, CancellationToken.None);
            var remoteFolders = await client.ListFoldersAsync(CancellationToken.None);
            var notice = await ForgetMissingFoldersAsync(client, node.Account.Id, remoteFolders);
            await client.DisconnectAsync();

            var reconciled = new List<MailFolder>();
            foreach (var remoteFolder in remoteFolders)
            {
                var folderToSave = ReconcileWithExisting(remoteFolder, existingByFullName, ref nextNewSortOrder);
                await _folderStore.SaveAsync(folderToSave, CancellationToken.None);
                reconciled.Add(folderToSave);
            }

            // "フラグ付き" is a local-only virtual folder (no ImapFullName) that aggregates
            // flagged messages across every real folder — created once, then just re-included
            // on every reconnect so its Id/SortOrder (and any future drag-reorder) stick.
            var flaggedFolder = existingFolders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Flagged);
            if (flaggedFolder is null)
            {
                flaggedFolder = new MailFolder
                {
                    Id = Guid.NewGuid(),
                    AccountId = node.Account.Id,
                    DisplayName = "フラグ付き",
                    SpecialUse = MailFolderSpecialUse.Flagged,
                    SortOrder = -1,
                };
                await _folderStore.SaveAsync(flaggedFolder, CancellationToken.None);
            }
            reconciled.Add(flaggedFolder);

            // "今日" is the same kind of local-only virtual folder, aggregating messages
            // received (IMAP INTERNALDATE) since local midnight across every real folder.
            var todayFolder = existingFolders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Today);
            if (todayFolder is null)
            {
                todayFolder = new MailFolder
                {
                    Id = Guid.NewGuid(),
                    AccountId = node.Account.Id,
                    DisplayName = "今日",
                    SpecialUse = MailFolderSpecialUse.Today,
                    SortOrder = -2,
                };
                await _folderStore.SaveAsync(todayFolder, CancellationToken.None);
            }
            reconciled.Add(todayFolder);

            node.Folders.Clear();
            foreach (var folder in reconciled.OrderBy(f => f.SortOrder).ThenBy(f => f.DisplayName, StringComparer.Ordinal))
                node.Folders.Add(folder);
            RecalculateUnread(node);
            node.ErrorMessage = notice;

            // Fire-and-forget: warms up INBOX so it's ready by the time the user clicks it.
            // MessageListViewModel syncs on-demand too, so a race here just means a redundant sync.
            _ = _mailSyncService.InitialSyncAsync(node.Account.Id, CancellationToken.None);

            // Fire-and-forget: badges every folder's unread/total count (lightweight IMAP
            // STATUS, no header fetch) so folders the user hasn't opened yet aren't stuck
            // showing stale/zero counts.
            _ = _mailSyncService.SyncAllFolderCountsAsync(node.Account.Id, CancellationToken.None);

            // Fire-and-forget: badges the virtual "フラグ付き" folder with the current local
            // flagged count (pure local query, no IMAP needed).
            _ = _mailSyncService.RefreshFlaggedFolderCountAsync(node.Account.Id, CancellationToken.None);

            // Fire-and-forget: badges the virtual "今日" folder (pure local query, no IMAP).
            _ = _mailSyncService.RefreshTodayFolderCountAsync(node.Account.Id, CancellationToken.None);

            // Fire-and-forget, one-time per account: corrects already-cached messages' sort
            // date to IMAP INTERNALDATE (actual received time) instead of the sender's Date:
            // header, which is what caused messages to occasionally sort out of order.
            _ = _mailSyncService.BackfillReceivedDatesAsync(node.Account.Id, CancellationToken.None);

            // We just proved this account is reachable — drain anything queued while it wasn't.
            _ = _outboxProcessor.ProcessAsync(node.Account.Id, CancellationToken.None);

            // Start (or no-op if already running) IDLE/polling so new INBOX mail shows up live.
            _ = _mailSyncService.StartLiveUpdatesAsync(node.Account.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            node.ErrorMessage = DescribeError(ex);
        }
        finally
        {
            node.IsConnecting = false;
        }
    }

    private async Task<string?> ForgetMissingFoldersAsync(IImapAccountClient client, Guid accountId, IReadOnlyList<MailFolder> remoteFolders)
    {
        try
        {
            var forgotten = await _folderManager.ForgetMissingAsync(client, accountId, remoteFolders, CancellationToken.None);
            return forgotten.Count == 0 ? null
                : $"サーバーからなくなったフォルダへの仕分けルールを削除しました: {string.Join("、", forgotten.Select(f => f.DisplayName))}";
        }
        catch
        {
            return null; // Only tidying up, so the next connection will do.
        }
    }

    // What becomes of the messages in it.
    public string DescribeDeletion(MailFolder folder)
    {
        var account = NodeOf(folder).Account;
        var isGmail = account.SignIn == SignInMethod.Google
            || account.ImapHost.EndsWith("gmail.com", StringComparison.OrdinalIgnoreCase)
            || account.ImapHost.EndsWith("googlemail.com", StringComparison.OrdinalIgnoreCase);
        return (isGmail
            ? "Gmail ではフォルダ（ラベル）だけを削除します。中のメールは「すべてのメール」などに残ります。"
            : "フォルダの中のメールはゴミ箱へ移動します。") + "このフォルダへ移動する仕分けルールも削除します。";
    }

    // Keeps the folder's local identity (and any sync-state already recorded for it) stable
    // across repeated ListFoldersAsync calls, so re-connecting doesn't duplicate rows.
    private static MailFolder ReconcileWithExisting(
        MailFolder remote, Dictionary<string, MailFolder> existingByFullName, ref int nextNewSortOrder)
    {
        if (remote.ImapFullName is null || !existingByFullName.TryGetValue(remote.ImapFullName, out var existing))
        {
            remote.SortOrder = nextNewSortOrder++;
            return remote;
        }

        return new MailFolder
        {
            Id = existing.Id,
            AccountId = remote.AccountId,
            ImapFullName = remote.ImapFullName,
            DisplayName = remote.DisplayName,
            SpecialUse = remote.SpecialUse,
            ParentFolderId = existing.ParentFolderId,
            UidValidity = existing.UidValidity,
            UidNext = existing.UidNext,
            HighestModSeq = existing.HighestModSeq,
            UnreadCount = existing.UnreadCount,
            TotalCount = existing.TotalCount,
            LastSyncedAt = existing.LastSyncedAt,
            SortOrder = existing.SortOrder,
        };
    }

    public Task CreateFolderAsync(AccountNode node, string name) =>
        ChangeFoldersAsync(node, "作成", () => _folderManager.CreateAsync(node.Account.Id, name, CancellationToken.None));

    public Task RenameFolderAsync(MailFolder folder, string name) =>
        ChangeFoldersAsync(NodeOf(folder), "変更", () => _folderManager.RenameAsync(folder, name, CancellationToken.None));

    public async Task DeleteFolderAsync(MailFolder folder)
    {
        var node = NodeOf(folder);
        if (!await ChangeFoldersAsync(node, "削除", () => _folderManager.DeleteAsync(folder, CancellationToken.None)))
            return;

        // It may have been open.
        if (node.Folders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Inbox) is { } inbox)
            SelectFolder(inbox);
        if (node.Folders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Trash) is { } trash)
        {
            try
            {
                await _mailSyncService.SyncFolderAsync(trash.Id, SyncDepth.RecentOnly, CancellationToken.None);
            }
            catch
            {
                // Done when the trash is opened.
            }
        }
    }

    private AccountNode NodeOf(MailFolder folder) => Accounts.First(a => a.Account.Id == folder.AccountId);

    private async Task<bool> ChangeFoldersAsync(AccountNode node, string what, Func<Task> change)
    {
        node.ErrorMessage = null;
        node.IsConnecting = true;
        try
        {
            await change();
        }
        catch (Exception ex)
        {
            node.ErrorMessage = $"フォルダを{what}できませんでした: {ex.Message}";
            return false;
        }
        finally
        {
            node.IsConnecting = false;
        }
        await ConnectAndListFoldersAsync(node);
        return true;
    }

    // Persists the sidebar's current on-screen folder order for this account (e.g. after a drag
    // reorder already mutated node.Folders in place).
    [RelayCommand]
    private Task ReorderFoldersAsync(AccountNode node) =>
        _folderStore.ReorderAsync(node.Folders.Select(f => f.Id).ToList(), CancellationToken.None);

    private static string DescribeError(Exception ex) => ex switch
    {
        ImapAuthenticationException { InnerException: SignInRequiredException } signIn => signIn.Message,
        ImapAuthenticationException => "認証に失敗しました。ユーザー名またはパスワードを確認してください。",
        ImapConnectionException connEx => $"サーバーに接続できませんでした: {connEx.Message}",
        _ => $"接続エラー: {ex.Message}",
    };
}
