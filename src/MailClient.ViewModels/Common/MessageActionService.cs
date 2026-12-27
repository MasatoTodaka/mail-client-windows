using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;

namespace MailClient.ViewModels.Common;

// Shared flag/read/move mutation logic used by both the reading pane's toolbar and the message
// list's right-click menu, so the two don't duplicate the Outbox-queueing pattern (M6: act on
// local state immediately, then queue the matching OutboxAction so it survives being offline and
// replays once connectivity returns).
public sealed class MessageActionService(
    IMessageStore messageStore,
    IFolderStore folderStore,
    IOutboxStore outboxStore,
    IOutboxProcessor outboxProcessor,
    IMailSyncService mailSyncService)
{
    public Task ToggleFlagAsync(MailMessage message, CancellationToken ct) => SetFlaggedAsync(message, !message.IsFlagged, ct);

    public async Task SetFlaggedAsync(MailMessage message, bool newFlagged, CancellationToken ct)
    {
        if (message.IsFlagged == newFlagged)
            return;

        message.IsFlagged = newFlagged;
        await messageStore.SetFlaggedAsync(message.Id, newFlagged, ct);

        await EnqueueOutboxActionAsync(
            message.AccountId,
            newFlagged ? OutboxActionType.MarkFlagged : OutboxActionType.MarkUnflagged,
            message.Id,
            targetFolderId: null);

        await mailSyncService.RefreshFlaggedFolderCountAsync(message.AccountId, ct);
    }

    public async Task SetReadAsync(MailMessage message, bool isRead, CancellationToken ct)
    {
        if (message.IsRead == isRead)
            return;

        message.IsRead = isRead;
        await messageStore.SetReadAsync(message.Id, isRead, ct);

        await mailSyncService.AdjustFolderCountsAsync(message.FolderId, isRead ? -1 : 1, 0, ct);

        await EnqueueOutboxActionAsync(
            message.AccountId,
            isRead ? OutboxActionType.MarkRead : OutboxActionType.MarkUnread,
            message.Id,
            targetFolderId: null);
    }

    public async Task<string?> MoveToSpecialFolderAsync(MailMessage message, MailFolderSpecialUse targetUse, CancellationToken ct)
    {
        var accountFolders = await folderStore.GetByAccountAsync(message.AccountId, ct);
        var target = accountFolders.FirstOrDefault(f => f.SpecialUse == targetUse);
        if (target is null)
            return $"{DescribeSpecialUse(targetUse)}フォルダが見つかりません。";
        if (target.Id == message.FolderId)
            return $"すでに{DescribeSpecialUse(targetUse)}にあります。";

        return await MoveToFolderAsync(message, target, ct);
    }

    public async Task<string?> MoveToFolderAsync(MailMessage message, MailFolder target, CancellationToken ct)
    {
        if (target.Id == message.FolderId)
            return null;
        if (target.ImapFullName is null)
            return "このフォルダには移動できません。";

        await messageStore.MoveAsync(message.Id, target.Id, ct);

        var unread = message.IsRead ? 0 : 1;
        await mailSyncService.AdjustFolderCountsAsync(message.FolderId, -unread, -1, ct);
        await mailSyncService.AdjustFolderCountsAsync(target.Id, unread, 1, ct);

        await EnqueueOutboxActionAsync(message.AccountId, OutboxActionType.Move, message.Id, target.Id);

        if (message.IsFlagged)
            await mailSyncService.RefreshFlaggedFolderCountAsync(message.AccountId, ct);

        return null;
    }

    private async Task EnqueueOutboxActionAsync(
        Guid accountId, OutboxActionType type, Guid? messageId, Guid? targetFolderId)
    {
        var action = new OutboxAction
        {
            Id = Guid.NewGuid(),
            AccountId = accountId,
            Type = type,
            MessageId = messageId,
            TargetFolderId = targetFolderId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await outboxStore.EnqueueAsync(action, CancellationToken.None);

        // Best-effort immediate replay; if offline this just no-ops and stays queued.
        _ = outboxProcessor.ProcessAsync(accountId, CancellationToken.None);
    }

    private static string DescribeSpecialUse(MailFolderSpecialUse use) => use switch
    {
        MailFolderSpecialUse.Trash => "ゴミ箱",
        MailFolderSpecialUse.Archive => "アーカイブ",
        _ => use.ToString(),
    };
}
