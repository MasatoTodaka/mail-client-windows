using System.Collections.Concurrent;
using System.Text.Json;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;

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

    // One run at a time per account. Every message read or moved starts a run, so with a large
    // message still being sent, a second one would find it in the queue and send it again.
    public async Task ProcessAsync(Guid accountId, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await ProcessPendingAsync(accountId, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ProcessPendingAsync(Guid accountId, CancellationToken ct)
    {
        var pending = await outboxStore.GetPendingAsync(accountId, ct);
        if (pending.Count == 0)
            return;

        var account = await accountStore.GetByIdAsync(accountId, ct);
        var password = account is null ? null : credentialStore.GetImapPassword(accountId);
        if (account is null || password is null)
            return;

        using var client = imapClientFactory();
        try
        {
            await client.ConnectAsync(account, password, ct);
        }
        catch (Exception)
        {
            // Still offline (or credentials changed) — leave everything queued for next time.
            return;
        }

        foreach (var action in pending)
        {
            try
            {
                await ApplyAsync(client, account, action, ct);
                await outboxStore.MarkSucceededAsync(action.Id, ct);
            }
            catch (Exception ex)
            {
                await outboxStore.MarkFailedAsync(action.Id, ex.Message, ct);
            }
        }

        await client.DisconnectAsync();
    }

    private async Task ApplyAsync(IImapAccountClient client, Account account, OutboxAction action, CancellationToken ct)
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

            case OutboxActionType.SendMessage:
                await ApplySendMessageAsync(client, account, action, ct);
                break;

            case OutboxActionType.Append:
                throw new NotSupportedException("Appendは未実装です。");

            default:
                throw new NotSupportedException($"未知のOutboxActionType: {action.Type}");
        }
    }

    private async Task ApplyFlagChangeAsync(IImapAccountClient client, OutboxAction action, CancellationToken ct)
    {
        if (await LocateAsync(client, action, ct) is not var (message, folderFullName, uid))
            return;

        // SetFlagsAsync takes the full desired (isRead, isFlagged) state, but this action only
        // knows about ONE of those two dimensions changing — take the other one from the current
        // message row so we don't clobber it.
        var isRead = action.Type switch
        {
            OutboxActionType.MarkRead => true,
            OutboxActionType.MarkUnread => false,
            _ => message.IsRead,
        };
        var isFlagged = action.Type switch
        {
            OutboxActionType.MarkFlagged => true,
            OutboxActionType.MarkUnflagged => false,
            _ => message.IsFlagged,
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
        uint? newUid;
        if (await client.FindUidAsync(await ImapNameAsync(message.ServerFolderId, ct), message, ct) is { } uid)
        {
            newUid = await client.MoveAsync(await ImapNameAsync(message.ServerFolderId, ct), uid, target, ct)
                ?? await client.FindUidAsync(target, message, ct);

            if (newUid is null)
            {
                // Moved, but there is no telling which one it is over there. Forget it here; the
                // next sync of that folder brings it back with its real UID.
                await messageStore.DeleteAsync(message.Id, ct);
                return;
            }
        }
        else
        {
            // Not there any more. Fine if it already arrived, e.g. because the connection was
            // lost right after an earlier attempt.
            newUid = await client.FindUidAsync(target, message, ct)
                ?? throw new InvalidOperationException("サーバー上に移動するメールが見つかりません。");
        }

        await messageStore.SetServerLocationAsync(message.Id, message.FolderId, newUid.Value, ct);
    }

    private async Task ApplyDeleteAsync(IImapAccountClient client, OutboxAction action, CancellationToken ct)
    {
        if (await LocateAsync(client, action, ct) is var (_, folderFullName, uid))
            await client.DeleteAsync(folderFullName, uid, ct);
    }

    private async Task ApplySendMessageAsync(IImapAccountClient client, Account account, OutboxAction action, CancellationToken ct)
    {
        if (action.PayloadJson is null)
            throw new InvalidOperationException("Outboxアクションに送信内容がありません。");

        var payload = JsonSerializer.Deserialize<OutboxSendPayload>(action.PayloadJson)
            ?? throw new InvalidOperationException("送信内容を読み取れません。");
        if (!File.Exists(payload.EmlFilePath))
            throw new InvalidOperationException("送信するメッセージファイルが見つかりません。");

        var smtpPassword = credentialStore.GetSmtpPassword(account.Id)
            ?? throw new SmtpAuthenticationException("SMTP用の保存されたパスワードが見つかりません。");

        var mimeBytes = await File.ReadAllBytesAsync(payload.EmlFilePath, ct);
        await smtpSender.SendAsync(account, smtpPassword, mimeBytes, ct);

        // Best-effort: file a copy in Sent. The message is already delivered at this point, so a
        // missing Sent folder or a server that refuses the APPEND must not turn into a retry
        // (which would resend the message) — swallow and move on.
        try
        {
            var folders = await folderStore.GetByAccountAsync(account.Id, ct);
            var sent = folders.FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Sent);
            if (sent?.ImapFullName is not null)
                await client.AppendAsync(sent.ImapFullName, mimeBytes, ct);
        }
        catch
        {
            // Ignored — see comment above.
        }

        File.Delete(payload.EmlFilePath);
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
