using System.Collections.Concurrent;
using MailClient.Core.Abstractions;
using MailClient.Core.Events;
using MailClient.Core.Models;
using MailClient.Mail.Imap;

namespace MailClient.Mail.Sync;

public sealed class MailSyncService(
    IAccountStore accountStore,
    IFolderStore folderStore,
    IMessageStore messageStore,
    ICredentialStore credentialStore,
    ISettingsStore settingsStore,
    Func<IImapAccountClient> imapClientFactory,
    IAccessTokenSource? tokens = null) : IMailSyncService
{
    private const int RecentHeaderCount = 50;
    // Per sync; a larger gap is closed over the following ones.
    private const int MissingHeaderCount = 500;
    private const int ReceivedDateBackfillBatchSize = 500;

    private readonly ConcurrentDictionary<Guid, ImapIdleWatcher> _watchers = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _folderGates = new();

    public event EventHandler<MessageArrivedEventArgs>? MessageArrived;
    public event EventHandler<FolderSyncedEventArgs>? FolderSynced;
    public event EventHandler<SyncProgressEventArgs>? SyncProgressChanged;
    public event EventHandler<FolderCountsChangedEventArgs>? FolderCountsChanged;

    public async Task InitialSyncAsync(Guid accountId, CancellationToken ct)
    {
        var folders = await folderStore.GetByAccountAsync(accountId, ct);
        var inbox = folders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Inbox)
            ?? folders.FirstOrDefault(f => string.Equals(f.ImapFullName, "INBOX", StringComparison.OrdinalIgnoreCase));

        if (inbox is null)
            return;

        await SyncFolderAsync(inbox.Id, SyncDepth.RecentOnly, ct);

        // New accounts start with only the most recent ~50 INBOX messages locally, so page all
        // the way back through history up front rather than making the user click "もっと読み込む"
        // repeatedly. Runs fire-and-forget from the caller, so it doesn't block the UI. On an
        // account that's already fully synced (every subsequent app launch), the first
        // GetMinUidAsync check is already at the true floor and this is a no-op.
        uint? previousMinUid = null;
        while (!ct.IsCancellationRequested)
        {
            var minUid = await messageStore.GetMinUidAsync(inbox.Id, ct);
            if (minUid is null or <= 1)
                break;

            // Guards against a stuck loop if the low end of the UID range is a gap left by
            // server-side deletions (ExtendBackward would otherwise keep re-fetching the same
            // empty range forever without minUid ever moving).
            if (minUid == previousMinUid)
                break;
            previousMinUid = minUid;

            await SyncFolderAsync(inbox.Id, SyncDepth.ExtendBackward, ct);
        }
    }

    public async Task SyncFolderAsync(Guid folderId, SyncDepth depth, CancellationToken ct)
    {
        if (depth == SyncDepth.Full)
            throw new NotSupportedException("SyncDepth.Full は未実装です。ExtendBackward で少しずつ過去のメールを読み込んでください。");

        // One at a time per folder: opening the inbox while new mail is coming in would otherwise
        // have two syncs adding the same messages.
        var gate = _folderGates.GetOrAdd(folderId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await SyncFolderCoreAsync(folderId, depth, ct);
        }
        finally
        {
            gate.Release();
        }

        if (depth == SyncDepth.RecentOnly)
            FolderSynced?.Invoke(this, new FolderSyncedEventArgs(folderId));
    }

    private async Task SyncFolderCoreAsync(Guid folderId, SyncDepth depth, CancellationToken ct)
    {
        var folder = await folderStore.GetByIdAsync(folderId, ct)
            ?? throw new InvalidOperationException($"フォルダが見つかりません: {folderId}");
        if (folder.ImapFullName is null)
            return; // local-only folder (e.g. future Outbox) — nothing to sync from IMAP

        var account = await accountStore.GetByIdAsync(folder.AccountId, ct)
            ?? throw new InvalidOperationException($"アカウントが見つかりません: {folder.AccountId}");
        var password = credentialStore.GetImapPassword(account.Id)
            ?? throw new ImapAuthenticationException("保存されたパスワードが見つかりません。アカウントを再作成してください。");

        uint fromUid = 1;
        uint? toUid = null;

        if (depth == SyncDepth.ExtendBackward)
        {
            var minUid = await messageStore.GetMinUidAsync(folder.Id, ct);
            if (minUid is null or <= 1)
            {
                // Nothing local yet, or already at the oldest message — nothing further to fetch.
                SyncProgressChanged?.Invoke(this, new SyncProgressEventArgs(account.Id, folder.Id, "これ以上過去のメールはありません", isComplete: true));
                return;
            }
            toUid = minUid.Value - 1;
        }

        SyncProgressChanged?.Invoke(this, new SyncProgressEventArgs(account.Id, folder.Id, "同期中...", isComplete: false));

        try
        {
            using var client = imapClientFactory();
            await client.ConnectAsync(account, password, ct);
            var (uidValidity, uidNext) = await client.SelectFolderAsync(folder.ImapFullName, ct);

            // Read before asking the server, so that a message the Outbox moves into this folder
            // in between can't look like one the server no longer has.
            var known = depth == SyncDepth.RecentOnly
                ? await messageStore.GetRefsByServerFolderAsync(folder.Id, ct)
                : [];

            // UIDs only mean something together with the folder's UIDVALIDITY. If that isn't the
            // one ours were stored under, find out which message is which first.
            var uidsChecked = false;
            var uidsAreCurrent = known.Count == 0 || folder.UidValidity == uidValidity;
            if (depth == SyncDepth.RecentOnly && !uidsAreCurrent)
            {
                uidsAreCurrent = uidsChecked = await RematchAsync(client, folder, known, ct);
                known = await messageStore.GetRefsByServerFolderAsync(folder.Id, ct);
            }

            var headers = await client.FetchHeadersAsync(folder.ImapFullName, fromUid, toUid, maxCount: RecentHeaderCount, ct);
            var (vanished, missing, changed) = depth == SyncDepth.RecentOnly
                ? await CompareAsync(client, folder.ImapFullName, known, headers, ct)
                : ([], [], []);

            var vanishedById = vanished.Where(m => m.MessageId is not null).ToLookup(m => m.MessageId);
            var knownById = known.ToDictionary(m => m.Id);
            var isInbox = folder.SpecialUse == MailFolderSpecialUse.Inbox
                || string.Equals(folder.ImapFullName, "INBOX", StringComparison.OrdinalIgnoreCase);

            foreach (var (header, isRecent) in headers.Select(h => (h, true)).Concat(missing.Select(h => (h, false))))
            {
                var existing = await messageStore.GetByUidAsync(folder.Id, header.Uid, ct);
                if (existing is not null && existing.MessageId != header.MessageId)
                {
                    // Our UID for that message is outdated (earlier versions kept the old one
                    // after a move). Without this, the new one would inherit its body.
                    if (await client.FindUidAsync(folder.ImapFullName, existing, ct) is { } actualUid)
                        await messageStore.SetServerLocationAsync(existing.Id, folder.Id, actualUid, ct);
                    else
                        await messageStore.DeleteAsync(existing.Id, ct);
                    existing = null;
                }

                // The same message under a UID that is gone: keep it, along with its body.
                if (existing is null && header.MessageId is not null && vanishedById[header.MessageId].FirstOrDefault() is { } same)
                {
                    await messageStore.SetServerLocationAsync(same.Id, folder.Id, header.Uid, ct);
                    existing = await messageStore.GetByIdAsync(same.Id, ct);
                }

                var toSave = Reconcile(header, folder.Id, existing);

                // Marked read or flagged here without the server's answer reflecting it yet: still
                // queued, or done while this sync was running. Ours is the newer state.
                if (existing is not null && knownById.TryGetValue(existing.Id, out var before)
                    && (before.AreFlagsPending || (before.IsRead, before.IsFlagged) != (existing.IsRead, existing.IsFlagged)))
                    (toSave.IsRead, toSave.IsFlagged) = (existing.IsRead, existing.IsFlagged);

                await messageStore.SaveAsync(toSave, ct);

                // Only the newest messages of a RecentOnly sync represent genuinely new mail;
                // ExtendBackward is the user deliberately paging into history.
                if (existing is null && isRecent && isInbox && depth == SyncDepth.RecentOnly
                    // Without an id there is no telling whether it was here before the UIDs changed.
                    && !(uidsChecked && header.MessageId is null))
                    MessageArrived?.Invoke(this, new MessageArrivedEventArgs(toSave));
            }

            // Ones that got a new UID above no longer match their reference and stay.
            var removedAny = false;
            foreach (var message in vanished)
                removedAny |= await RemoveVanishedAsync(message, folder.Id, ct);

            await messageStore.ApplyServerStatesAsync(changed, ct);

            await client.DisconnectAsync();

            // New mail can shift what counts as "今日" even without a flag/read change, so
            // refresh that badge here rather than only on account reconnect.
            if (depth == SyncDepth.RecentOnly && (headers.Count > 0 || removedAny))
                await RefreshTodayFolderCountAsync(account.Id, ct);
            if (depth == SyncDepth.RecentOnly)
                await RefreshFlaggedFolderCountAsync(account.Id, ct);

            // Reflects all locally-known messages for the folder (grows as ExtendBackward pages
            // further back), not the server's true folder total — full-history tracking would
            // need SyncDepth.Full.
            var (totalCount, unreadCount) = await messageStore.GetFolderCountsAsync(folder.Id, ct);

            var updatedFolder = new MailFolder
            {
                Id = folder.Id,
                AccountId = folder.AccountId,
                ImapFullName = folder.ImapFullName,
                DisplayName = folder.DisplayName,
                SpecialUse = folder.SpecialUse,
                ParentFolderId = folder.ParentFolderId,
                // Kept as it was, the next RecentOnly sync does the check.
                UidValidity = depth == SyncDepth.RecentOnly && uidsAreCurrent ? uidValidity : folder.UidValidity,
                UidNext = uidNext,
                HighestModSeq = folder.HighestModSeq,
                UnreadCount = unreadCount,
                TotalCount = totalCount,
                LastSyncedAt = DateTimeOffset.UtcNow,
                SortOrder = folder.SortOrder,
            };
            await folderStore.SaveAsync(updatedFolder, ct);

            FolderCountsChanged?.Invoke(this, new FolderCountsChangedEventArgs(folder.Id, unreadCount, totalCount));
            SyncProgressChanged?.Invoke(this, new SyncProgressEventArgs(account.Id, folder.Id, "同期完了", isComplete: true));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SyncProgressChanged?.Invoke(this, new SyncProgressEventArgs(account.Id, folder.Id, $"同期エラー: {ex.Message}", isComplete: true));
            throw;
        }
    }

    // Gives every message known here its current UID, going by Message-Id, and removes those that are
    // gone. Returns false if the server's answer was incomplete, in which case nothing changes.
    private async Task<bool> RematchAsync(
        IImapAccountClient client, MailFolder folder, IReadOnlyList<LocalMessageRef> known, CancellationToken ct)
    {
        if (await client.ListMessageIdsAsync(folder.ImapFullName!, ct) is not { } onServer)
            return false;

        // 0: the folder wasn't renumbered, but single UIDs may be outdated (see migration 10).
        var wasRenumbered = folder.UidValidity != 0;
        var correct = known.Where(m => onServer.TryGetValue(m.Uid, out var id) && id == m.MessageId
            && (id is not null || !wasRenumbered)).ToHashSet();
        var taken = correct.Select(m => m.Uid).ToHashSet();
        var free = onServer.Where(e => e.Value is not null && !taken.Contains(e.Key))
            .GroupBy(e => e.Value!)
            .ToDictionary(g => g.Key, g => new Queue<uint>(g.Select(e => e.Key).OrderDescending()));

        var corrections = new List<(LocalMessageRef, uint)>();
        foreach (var message in known.Where(m => !correct.Contains(m)))
        {
            if (message.MessageId is not null && free.TryGetValue(message.MessageId, out var uids) && uids.TryDequeue(out var uid))
                corrections.Add((message, uid));
            else if (!message.IsMovePending) // that one is the Outbox's to deal with
                await RemoveVanishedAsync(message, folder.Id, ct);
        }
        await messageStore.CorrectUidsAsync(folder.Id, corrections, forgetContent: !wasRenumbered, ct);
        return true;
    }

    // Vanished: known here, but no longer in the folder on the server (deleted or moved on another
    // device). Missing: headers of messages within the range already loaded that aren't known here
    // (more new mail than one sync fetches, or moved in with an older UID than the recent ones).
    // Changed: marked read or flagged differently on the server.
    private static async Task<(
        IReadOnlyList<LocalMessageRef> Vanished, IReadOnlyList<MailMessage> Missing,
        IReadOnlyList<(LocalMessageRef Message, ServerMessageState State)> Changed)> CompareAsync(
        IImapAccountClient client, string imapFullName, IReadOnlyList<LocalMessageRef> known,
        IReadOnlyList<MailMessage> recent, CancellationToken ct)
    {
        if (known.Count == 0 || await client.ListStatesAsync(imapFullName, ct) is not { } onServer)
            return ([], [], []);

        var here = known.Select(m => m.Uid).Concat(recent.Select(m => m.Uid)).ToHashSet();

        // Anything older than the oldest loaded message is left to "もっと読み込む".
        var oldest = here.Where(onServer.ContainsKey).DefaultIfEmpty(uint.MaxValue).Min();
        var missingUids = onServer.Keys.Where(uid => uid > oldest && !here.Contains(uid))
            .OrderDescending().Take(MissingHeaderCount).ToList();

        return (
            // One the user has moved is the Outbox's to deal with.
            known.Where(m => !m.IsMovePending && !onServer.ContainsKey(m.Uid)).ToList(),
            missingUids.Count == 0 ? [] : await client.FetchHeadersByUidAsync(imapFullName, missingUids, ct),
            known.Where(m => !m.IsMovePending && !m.AreFlagsPending
                    && onServer.TryGetValue(m.Uid, out var state) && state != new ServerMessageState(m.IsRead, m.IsFlagged))
                .Select(m => (m, onServer[m.Uid])).ToList());
    }

    private async Task<bool> RemoveVanishedAsync(LocalMessageRef vanished, Guid folderId, CancellationToken ct)
    {
        var message = await messageStore.GetByIdAsync(vanished.Id, ct);
        if (message is null || !await messageStore.DeleteVanishedAsync(vanished, folderId, ct))
            return false;

        BodyFiles.Delete(message);
        return true;
    }

    public async Task EmptyFolderAsync(Guid folderId, CancellationToken ct)
    {
        var gate = _folderGates.GetOrAdd(folderId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var folder = await folderStore.GetByIdAsync(folderId, ct);
            if (folder?.ImapFullName is not { } imapFullName || await accountStore.GetByIdAsync(folder.AccountId, ct) is not { } account)
                throw new InvalidOperationException("フォルダが見つかりません。");
            var password = credentialStore.GetImapPassword(account.Id)
                ?? throw new ImapAuthenticationException("保存されたパスワードが見つかりません。");

            using var client = imapClientFactory();
            await client.ConnectAsync(account, password, ct);
            await client.SelectFolderAsync(imapFullName, ct);
            var onServer = await client.ListStatesAsync(imapFullName, ct)
                ?? throw new InvalidOperationException("フォルダの内容を確認できませんでした。もう一度お試しください。");

            // One the user has taken out of here must survive, even if the server doesn't know yet.
            var known = await messageStore.GetRefsByServerFolderAsync(folderId, ct);
            var doomed = onServer.Keys.ToHashSet();
            foreach (var rescued in known.Where(m => m.IsMovePending))
            {
                if (await messageStore.GetByIdAsync(rescued.Id, ct) is { } message
                    && await client.FindUidAsync(imapFullName, message, ct) is { } uid)
                    doomed.Remove(uid);
            }

            // In portions: a server may limit the length of a command.
            foreach (var portion in doomed.Chunk(500))
            {
                await client.DeleteAsync(imapFullName, portion, ct);
                var gone = portion.ToHashSet();
                foreach (var message in known.Where(m => !m.IsMovePending && gone.Contains(m.Uid)))
                    await RemoveVanishedAsync(message, folderId, ct);
            }
            await client.DisconnectAsync();

            var (total, unread) = await messageStore.GetFolderCountsAsync(folderId, ct);
            await folderStore.UpdateCountsAsync(folderId, unread, total, ct);
            FolderCountsChanged?.Invoke(this, new FolderCountsChangedEventArgs(folderId, unread, total));
            await RefreshFlaggedFolderCountAsync(account.Id, ct);
            await RefreshTodayFolderCountAsync(account.Id, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SyncAllFolderCountsAsync(Guid accountId, CancellationToken ct)
    {
        var account = await accountStore.GetByIdAsync(accountId, ct);
        var password = account is null ? null : credentialStore.GetImapPassword(accountId);
        if (account is null || password is null)
            return;

        var folders = await folderStore.GetByAccountAsync(accountId, ct);

        try
        {
            using var client = imapClientFactory();
            await client.ConnectAsync(account, password, ct);

            foreach (var folder in folders)
            {
                if (ct.IsCancellationRequested || folder.ImapFullName is null)
                    continue;

                try
                {
                    var (totalCount, unreadCount) = await client.GetFolderStatusAsync(folder.ImapFullName, ct);
                    if (totalCount == folder.TotalCount && unreadCount == folder.UnreadCount)
                        continue;

                    await folderStore.UpdateCountsAsync(folder.Id, unreadCount, totalCount, ct);
                    FolderCountsChanged?.Invoke(this, new FolderCountsChangedEventArgs(folder.Id, unreadCount, totalCount));
                }
                catch
                {
                    // Best-effort per folder — one folder's STATUS failing (e.g. renamed/removed
                    // server-side) must not block badging the rest.
                }
            }

            await client.DisconnectAsync();
        }
        catch
        {
            // Best-effort: the account may be temporarily unreachable; live IDLE/RecentOnly
            // syncs will naturally correct counts once it's back.
        }
    }

    public async Task BackfillReceivedDatesAsync(Guid accountId, CancellationToken ct)
    {
        if (await settingsStore.GetReceivedDateBackfillCompleteAsync(accountId, ct))
            return;

        var account = await accountStore.GetByIdAsync(accountId, ct);
        var password = account is null ? null : credentialStore.GetImapPassword(accountId);
        if (account is null || password is null)
            return;

        var folders = await folderStore.GetByAccountAsync(accountId, ct);
        var messagesByFolder = (await messageStore.GetByAccountAsync(accountId, ct))
            .GroupBy(m => m.ServerFolderId)
            .ToDictionary(g => g.Key, g => g.ToList());

        try
        {
            using var client = imapClientFactory();
            await client.ConnectAsync(account, password, ct);

            foreach (var folder in folders)
            {
                if (ct.IsCancellationRequested || folder.ImapFullName is null)
                    continue;
                if (!messagesByFolder.TryGetValue(folder.Id, out var localMessages) || localMessages.Count == 0)
                    continue;

                foreach (var batch in localMessages.Chunk(ReceivedDateBackfillBatchSize))
                {
                    if (ct.IsCancellationRequested)
                        break;

                    try
                    {
                        var uids = batch.Select(m => m.Uid).ToList();
                        var internalDates = await client.FetchInternalDatesAsync(folder.ImapFullName, uids, ct);
                        foreach (var message in batch)
                        {
                            if (internalDates.TryGetValue(message.Uid, out var date) && date != message.Date)
                                await messageStore.UpdateDateAsync(message.Id, date, ct);
                        }
                    }
                    catch
                    {
                        // Best-effort per batch — one batch failing must not block the rest,
                        // and must not stop the whole backfill from eventually being marked done.
                    }
                }
            }

            await client.DisconnectAsync();
            await settingsStore.SetReceivedDateBackfillCompleteAsync(accountId, ct);
        }
        catch
        {
            // Connection-level failure (account unreachable): don't mark complete, so this
            // retries on a future launch instead of silently leaving stale dates forever.
        }
    }

    public async Task AdjustFolderCountsAsync(Guid folderId, int unreadDelta, int totalDelta, CancellationToken ct)
    {
        if (await folderStore.AdjustCountsAsync(folderId, unreadDelta, totalDelta, ct) is { } counts)
            FolderCountsChanged?.Invoke(this, new FolderCountsChangedEventArgs(folderId, counts.Unread, counts.Total));
    }

    public async Task RefreshFlaggedFolderCountAsync(Guid accountId, CancellationToken ct)
    {
        var folders = await folderStore.GetByAccountAsync(accountId, ct);
        var flaggedFolder = folders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Flagged);
        if (flaggedFolder is null)
            return;

        var count = await messageStore.GetFlaggedCountAsync(accountId, ct);
        if (count == flaggedFolder.TotalCount && count == flaggedFolder.UnreadCount)
            return;

        await folderStore.UpdateCountsAsync(flaggedFolder.Id, count, count, ct);
        FolderCountsChanged?.Invoke(this, new FolderCountsChangedEventArgs(flaggedFolder.Id, count, count));
    }

    public async Task RefreshTodayFolderCountAsync(Guid accountId, CancellationToken ct)
    {
        var folders = await folderStore.GetByAccountAsync(accountId, ct);
        var todayFolder = folders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Today);
        if (todayFolder is null)
            return;

        var count = await messageStore.GetTodayCountAsync(accountId, ct);
        if (count == todayFolder.TotalCount && count == todayFolder.UnreadCount)
            return;

        await folderStore.UpdateCountsAsync(todayFolder.Id, count, count, ct);
        FolderCountsChanged?.Invoke(this, new FolderCountsChangedEventArgs(todayFolder.Id, count, count));
    }

    public async Task StartLiveUpdatesAsync(Guid accountId, CancellationToken ct)
    {
        if (_watchers.ContainsKey(accountId))
            return; // already watching

        var account = await accountStore.GetByIdAsync(accountId, ct);
        var password = account is null ? null : credentialStore.GetImapPassword(accountId);
        if (account is null || password is null)
            return;

        var folders = await folderStore.GetByAccountAsync(accountId, ct);
        var inbox = folders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Inbox)
            ?? folders.FirstOrDefault(f => string.Equals(f.ImapFullName, "INBOX", StringComparison.OrdinalIgnoreCase));
        if (inbox?.ImapFullName is null)
            return;

        // A burst of arrivals (or EXISTS + EXPUNGE from a server-side rule) raises FolderChanged
        // several times in quick succession. Rather than opening a separate IMAP connection and
        // syncing once per event, run at most one sync at a time and fold every request that
        // comes in meanwhile into a single follow-up sync.
        var pendingRequests = 0;
        var watcher = new ImapIdleWatcher(tokens);
        watcher.FolderChanged += async (_, _) =>
        {
            if (Interlocked.Increment(ref pendingRequests) != 1)
                return; // a sync is already running and will re-run to pick this up

            int handled;
            do
            {
                handled = Volatile.Read(ref pendingRequests);
                try
                {
                    await SyncFolderAsync(inbox.Id, SyncDepth.RecentOnly, CancellationToken.None);
                }
                catch
                {
                    // SyncFolderAsync already reports this via SyncProgressChanged; the watcher loop
                    // itself must keep running regardless.
                }
            }
            while (Interlocked.Add(ref pendingRequests, -handled) != 0);
        };

        if (!_watchers.TryAdd(accountId, watcher))
        {
            await watcher.DisposeAsync();
            return;
        }

        try
        {
            await watcher.StartAsync(account, password, inbox.ImapFullName, ct);
        }
        catch
        {
            _watchers.TryRemove(accountId, out _);
            await watcher.DisposeAsync();
            throw;
        }
    }

    public async Task StopLiveUpdatesAsync(Guid accountId)
    {
        if (_watchers.TryRemove(accountId, out var watcher))
            await watcher.DisposeAsync();
    }

    // Keeps the message's local identity and any already-downloaded body across re-syncs of
    // the same (folder, uid), and the folder it's shown in if the user has moved it but the server
    // hasn't yet — re-fetching headers must not clobber M5's downloaded body state.
    private static MailMessage Reconcile(MailMessage header, Guid folderId, MailMessage? existing) => new()
    {
        Id = existing?.Id ?? header.Id,
        AccountId = header.AccountId,
        FolderId = existing?.FolderId ?? folderId,
        PendingServerFolderId = existing?.PendingServerFolderId,
        Uid = header.Uid,
        MessageId = header.MessageId,
        InReplyTo = header.InReplyTo,
        References = header.References,
        Subject = header.Subject,
        FromDisplay = header.FromDisplay,
        FromAddress = header.FromAddress,
        ToRecipients = header.ToRecipients,
        CcRecipients = header.CcRecipients,
        ReplyTo = header.ReplyTo,
        Unsubscribe = header.Unsubscribe,
        Date = header.Date,
        Snippet = header.Snippet,
        IsRead = header.IsRead,
        IsFlagged = header.IsFlagged,
        // Nothing ever takes it back, and the server may not have heard of our reply yet.
        IsAnswered = header.IsAnswered || existing?.IsAnswered == true,
        IsDraft = header.IsDraft,
        HasAttachments = header.HasAttachments,
        Size = header.Size,
        IsBodyDownloaded = existing?.IsBodyDownloaded ?? false,
        BodyTextPath = existing?.BodyTextPath,
        BodyHtmlPath = existing?.BodyHtmlPath,
    };
}
