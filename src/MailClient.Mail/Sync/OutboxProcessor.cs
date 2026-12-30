using System.Collections.Concurrent;
using System.Text.Json;
using MailClient.Core.Abstractions;
using MailClient.Core.Events;
using MailClient.Core.Models;
using MailKit;
using MailKit.Net.Imap;

namespace MailClient.Mail.Sync;

// Replays queued mutations (flag/read state, move, delete, send) against the server once
// connectivity is available. Each action is attempted independently — one failure doesn't block
// the rest — and a succeeded action is removed from the queue by IOutboxStore.MarkSucceededAsync.
public sealed class OutboxProcessor(
    IAccountStore accountStore,
    IFolderStore folderStore,
    IMessageStore messageStore,
    IOutboxStore outboxStore,
    ICredentialStore credentialStore,
    ISmtpSender smtpSender,
    Func<IImapAccountClient> imapClientFactory) : IOutboxProcessor
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<Guid, int> _retries = new(); // consecutive ones, per account
    private readonly ConcurrentDictionary<Guid, bool> _retryScheduled = new();
    private readonly ConcurrentDictionary<Guid, bool> _held = new(); // by action

    // Before trying again when the server couldn't be reached; the last one repeats.
    public TimeSpan[] RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];

    public event EventHandler<SendFailedEventArgs>? SendFailed;
    public event EventHandler? MessageSent;

    // One run at a time per account. Every message read or moved starts a run, so with a large
    // message still being sent, a second one would find it in the queue and send it again.
    public async Task ProcessAsync(Guid accountId, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        bool isDone;
        try
        {
            isDone = await ProcessPendingAsync(accountId, ct);
        }
        finally
        {
            gate.Release();
        }

        if (isDone)
            _retries.TryRemove(accountId, out _);
        else if (_retryScheduled.TryAdd(accountId, true))
            _ = RetryLaterAsync(accountId);
    }

    // Without a time chosen by the user, further ahead than anything is ever held back means that
    // the clock was changed.
    private static bool IsHeld(OutboxAction action) =>
        action.NotBefore - DateTimeOffset.UtcNow is { } remaining && remaining > TimeSpan.Zero
        && (action.IsScheduled || remaining < TimeSpan.FromMinutes(5));

    private async Task ProcessWhenDueAsync(OutboxAction action)
    {
        while (IsHeld(action))
        {
            // Not all at once: the PC may sleep meanwhile, which a delay doesn't count.
            var remaining = action.NotBefore!.Value - DateTimeOffset.UtcNow;
            await Task.Delay(remaining > TimeSpan.FromMinutes(1) ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(100));
        }
        _held.TryRemove(action.Id, out _);
        try
        {
            await ProcessAsync(action.AccountId, CancellationToken.None);
        }
        catch
        {
            // Still queued; the next action or restart picks it up.
        }
    }

    private async Task RetryLaterAsync(Guid accountId)
    {
        var attempt = _retries.AddOrUpdate(accountId, 0, (_, n) => n + 1);
        await Task.Delay(RetryDelays[Math.Min(attempt, RetryDelays.Length - 1)]);
        _retryScheduled.TryRemove(accountId, out _);
        try
        {
            await ProcessAsync(accountId, CancellationToken.None);
        }
        catch
        {
            // Still queued; the next action or restart picks it up.
        }
    }

    public async Task<bool> CancelSendAsync(OutboxAction action, CancellationToken ct)
    {
        // Waits for a run in progress, which may be sending this very message.
        var gate = _gates.GetOrAdd(action.AccountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if ((await outboxStore.GetPendingAsync(action.AccountId, ct)).All(a => a.Id != action.Id))
                return false;

            await outboxStore.MarkSucceededAsync(action.Id, ct); // i.e. remove
        }
        finally
        {
            gate.Release();
        }

        if (ReadPayload(action) is { } payload)
            TryDelete(payload.EmlFilePath);
        return true;
    }

    // Returns false if something is left that should be tried again later.
    private async Task<bool> ProcessPendingAsync(Guid accountId, CancellationToken ct)
    {
        var pending = (await outboxStore.GetPendingAsync(accountId, ct)).Where(a => !a.IsBlocked).ToList();
        foreach (var held in pending.Where(IsHeld).ToList())
        {
            pending.Remove(held);
            if (_held.TryAdd(held.Id, true))
                _ = ProcessWhenDueAsync(held);
        }
        if (pending.Count == 0)
            return true;

        var account = await accountStore.GetByIdAsync(accountId, ct);
        if (account is null)
            return true;

        using var client = imapClientFactory();
        var isConnected = false;
        if (credentialStore.GetImapPassword(accountId) is { } password)
        {
            try
            {
                await client.ConnectAsync(account, password, ct);
                isConnected = true;
            }
            catch (Exception)
            {
                // Still offline (or credentials changed) — leave everything queued for next time.
                // Messages can still go out: that is another server.
            }
        }

        var isDone = true;
        var followUps = new List<OutboxAction>();
        foreach (var action in pending)
        {
            var isSend = action.Type == OutboxActionType.SendMessage;
            if (!isSend && !isConnected)
            {
                isDone = false;
                continue;
            }

            try
            {
                if (isSend)
                {
                    await ApplySendMessageAsync(account, action, followUps, ct);
                    continue;
                }
                await ApplyAsync(client, action, ct);
                await outboxStore.MarkSucceededAsync(action.Id, ct);
            }
            catch (Exception ex) when (isSend)
            {
                var willRetry = ex is SmtpConnectionException or OperationCanceledException;
                await outboxStore.MarkFailedAsync(action.Id, ex.Message, isBlocked: !willRetry, ct);
                isDone &= !willRetry;
                if (action.AttemptCount == 0 || !willRetry)
                    SendFailed?.Invoke(this, new SendFailedEventArgs(action, ex.Message, willRetry));
            }
            catch (Exception ex)
            {
                await outboxStore.MarkFailedAsync(action.Id, ex.Message, isBlocked: false, ct);
            }
        }

        // Queued by the messages just sent, so not part of the list above.
        foreach (var action in followUps)
        {
            if (!isConnected)
            {
                isDone = false;
                break;
            }
            try
            {
                await ApplyAsync(client, action, ct);
                await outboxStore.MarkSucceededAsync(action.Id, ct);
            }
            catch (Exception ex)
            {
                await outboxStore.MarkFailedAsync(action.Id, ex.Message, isBlocked: false, ct);
            }
        }

        if (isConnected)
        {
            try
            {
                await client.DisconnectAsync();
            }
            catch (Exception)
            {
                // Everything is done by now.
            }
        }
        return isDone;
    }

    private async Task ApplyAsync(IImapAccountClient client, OutboxAction action, CancellationToken ct)
    {
        switch (action.Type)
        {
            case OutboxActionType.MarkRead:
            case OutboxActionType.MarkUnread:
            case OutboxActionType.MarkFlagged:
            case OutboxActionType.MarkUnflagged:
                await ApplyFlagChangeAsync(client, action, ct);
                break;

            case OutboxActionType.Move:
                await ApplyMoveAsync(client, action, ct);
                break;

            case OutboxActionType.Delete:
                await ApplyDeleteAsync(client, action, ct);
                break;

            case OutboxActionType.MarkAnswered:
                if (await LocateAsync(client, action, ct) is var (_, answeredFolder, answeredUid))
                    await client.MarkAnsweredAsync(answeredFolder, answeredUid, ct);
                break;

            case OutboxActionType.Append:
                // The copy for Sent of a message that went out.
                if (ReadPayload(action) is { } copy && File.Exists(copy.EmlFilePath))
                {
                    try
                    {
                        await AppendToSentAsync(client, action.AccountId, await File.ReadAllBytesAsync(copy.EmlFilePath, ct), ct);
                    }
                    catch (Exception ex) when (ex is ImapCommandException or FolderNotFoundException)
                    {
                        // Refused, which won't change by trying again.
                    }
                    TryDelete(copy.EmlFilePath);
                }
                break;

            default:
                throw new NotSupportedException($"未知のOutboxActionType: {action.Type}");
        }
    }

    private async Task ApplyFlagChangeAsync(IImapAccountClient client, OutboxAction action, CancellationToken ct)
    {
        if (await LocateAsync(client, action, ct) is not var (_, folderFullName, uid))
            return;

        // Only what the user changed. The other state may be different on the server by now.
        bool? isRead = action.Type switch
        {
            OutboxActionType.MarkRead => true,
            OutboxActionType.MarkUnread => false,
            _ => null,
        };
        bool? isFlagged = action.Type switch
        {
            OutboxActionType.MarkFlagged => true,
            OutboxActionType.MarkUnflagged => false,
            _ => null,
        };

        await client.SetFlagsAsync(folderFullName, uid, isRead, isFlagged, ct);
    }

    // Brings the server in line with the folder the message is shown in now, which isn't
    // necessarily this action's target: after several moves in a row the first one to get through
    // does the whole job, and a failed one that is retried later can't drag the message back.
    private async Task ApplyMoveAsync(IImapAccountClient client, OutboxAction action, CancellationToken ct)
    {
        if (await MessageOrNullAsync(action, ct) is not { } message || message.ServerFolderId == message.FolderId)
            return;

        var target = await ImapNameAsync(message.FolderId, ct);
        try
        {
            await ApplyMoveAsync(client, message, target, ct);
        }
        catch (FolderNotFoundException ex) when (ex.FolderName == target)
        {
            // Deleted or renamed on another device. Trying again won't help, and the message, which is
            // where it was on the server, would never be seen here again.
            await messageStore.MoveAsync(message.Id, message.ServerFolderId, ct);
        }
    }

    private async Task ApplyMoveAsync(IImapAccountClient client, MailMessage message, string target, CancellationToken ct)
    {
        uint? newUid;
        if (await client.FindUidAsync(await ImapNameAsync(message.ServerFolderId, ct), message, ct) is { } uid)
        {
            newUid = await client.MoveAsync(await ImapNameAsync(message.ServerFolderId, ct), uid, target, ct)
                ?? await client.FindUidAsync(target, message, ct);
        }
        else
        {
            // Not there any more. Fine if it already arrived, e.g. because the connection was
            // lost right after an earlier attempt.
            newUid = await client.FindUidAsync(target, message, ct);
        }

        if (newUid is null)
        {
            // Either deleted on another device in the meantime, or moved without any telling which
            // one it is over there. Forget it here; if it still exists, the next sync of its
            // folder brings it back with its real UID.
            await messageStore.DeleteAsync(message.Id, ct);
            return;
        }

        await messageStore.SetServerLocationAsync(message.Id, message.FolderId, newUid.Value, ct);
    }

    private async Task ApplyDeleteAsync(IImapAccountClient client, OutboxAction action, CancellationToken ct)
    {
        if (await MessageOrNullAsync(action, ct) is not { } message)
            return;

        var folderFullName = await ImapNameAsync(message.ServerFolderId, ct);
        var uid = await client.FindUidAsync(folderFullName, message, ct);
        if (uid is null && message.PendingServerFolderId is not null && message.MessageId is not null)
        {
            // The server may have moved it without us getting to know. Its UID says nothing there, so
            // this is only safe with an id to go by.
            folderFullName = await ImapNameAsync(message.FolderId, ct);
            uid = await client.FindUidAsync(folderFullName, message, ct);
        }
        if (uid is not null)
            await client.DeleteAsync(folderFullName, [uid.Value], ct);
        await messageStore.DeleteAsync(message.Id, ct);
        BodyFiles.Delete(message);
    }

    private static OutboxSendPayload? ReadPayload(OutboxAction action) =>
        action.PayloadJson is null ? null : JsonSerializer.Deserialize<OutboxSendPayload>(action.PayloadJson);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a leftover copy.
        }
    }

    // Removes the action itself. What needs the IMAP server is left to followUps.
    private async Task ApplySendMessageAsync(
        Account account, OutboxAction action, List<OutboxAction> followUps, CancellationToken ct)
    {
        var payload = ReadPayload(action) ?? throw new InvalidOperationException("送信内容を読み取れません。");
        if (!File.Exists(payload.EmlFilePath))
            throw new InvalidOperationException("送信するメッセージファイルが見つかりません。");

        var smtpPassword = credentialStore.GetSmtpPassword(account.Id)
            ?? throw new SmtpAuthenticationException("SMTP用の保存されたパスワードが見つかりません。");

        var mimeBytes = await File.ReadAllBytesAsync(payload.EmlFilePath, ct);
        await smtpSender.SendAsync(account, smtpPassword, mimeBytes, ct);

        // At once, as the message must never go out again, not even if the app ends right here. What is
        // left to do is queued on its own.
        await outboxStore.MarkSucceededAsync(action.Id, CancellationToken.None);
        MessageSent?.Invoke(this, EventArgs.Empty);

        // Best-effort: the message is delivered, so nothing below may turn into a retry of all this.
        try
        {
            // Google and Microsoft file a copy in Sent themselves, which would make it two.
            if (account.SignIn == SignInMethod.Password)
                await EnqueueFollowUpAsync(OutboxActionType.Append, messageId: null, action.PayloadJson);
            else
                TryDelete(payload.EmlFilePath);
        }
        catch
        {
            TryDelete(payload.EmlFilePath);
        }

        // Best-effort for the same reason.
        try
        {
            if (payload.AnswersMessageId is { } messageId && await messageStore.GetByIdAsync(messageId, ct) is not null)
            {
                await messageStore.SetAnsweredAsync(messageId, ct);
                await EnqueueFollowUpAsync(OutboxActionType.MarkAnswered, messageId, payloadJson: null);
            }
        }
        catch
        {
            // Ignored — see comment above.
        }

        async Task EnqueueFollowUpAsync(OutboxActionType type, Guid? messageId, string? payloadJson)
        {
            var followUp = new OutboxAction
            {
                Id = Guid.NewGuid(), AccountId = account.Id, Type = type,
                MessageId = messageId, PayloadJson = payloadJson, CreatedAt = DateTimeOffset.UtcNow,
            };
            await outboxStore.EnqueueAsync(followUp, ct);
            followUps.Add(followUp);
        }
    }

    private async Task AppendToSentAsync(IImapAccountClient client, Guid accountId, byte[] mimeBytes, CancellationToken ct)
    {
        var folders = await folderStore.GetByAccountAsync(accountId, ct);
        if (folders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Sent)?.ImapFullName is { } sent)
            await client.AppendAsync(sent, mimeBytes, ct);
    }

    // Where the action's message is on the server right now. Looked up when the action runs, not
    // when it was queued: a move queued before it changes both folder and UID. null = the message
    // is no longer known locally, so there is nothing left to do.
    private async Task<(MailMessage Message, string FolderFullName, uint Uid)?> LocateAsync(
        IImapAccountClient client, OutboxAction action, CancellationToken ct)
    {
        if (await MessageOrNullAsync(action, ct) is not { } message)
            return null;

        var folderFullName = await ImapNameAsync(message.ServerFolderId, ct);
        var uid = await client.FindUidAsync(folderFullName, message, ct)
            ?? throw new InvalidOperationException("サーバー上にメールが見つかりません。");
        if (uid != message.Uid)
            await messageStore.SetServerLocationAsync(message.Id, message.ServerFolderId, uid, ct);
        return (message, folderFullName, uid);
    }

    private async Task<string> ImapNameAsync(Guid folderId, CancellationToken ct) =>
        (await folderStore.GetByIdAsync(folderId, ct))?.ImapFullName
            ?? throw new InvalidOperationException("フォルダが見つかりません。");

    private async Task<MailMessage?> MessageOrNullAsync(OutboxAction action, CancellationToken ct) =>
        action.MessageId is { } messageId ? await messageStore.GetByIdAsync(messageId, ct) : null;
}
