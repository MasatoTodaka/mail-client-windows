using MailClient.Core.Abstractions;
using MailClient.Core.Models;

namespace MailClient.Mail.Rules;

public sealed class MailRuleEngine(
    IMailRuleStore ruleStore,
    IMessageStore messageStore,
    IFolderStore folderStore,
    IMailSyncService syncService,
    IOutboxStore outboxStore,
    IOutboxProcessor outboxProcessor,
    IMessageTextSource textSource) : IMailRuleEngine
{
    public async Task<bool> TryApplyAsync(MailMessage message, CancellationToken ct) =>
        await TryApplyAsync(await ruleStore.GetByAccountAsync(message.AccountId, ct), message, download: true, ct);

    public async Task<int> RunNowAsync(Guid accountId, CancellationToken ct)
    {
        var rules = await ruleStore.GetByAccountAsync(accountId, ct);
        if (rules.Count == 0)
            return 0;

        // Not what the user has sent, thrown away or not finished: rules are about incoming mail.
        var folders = (await folderStore.GetByAccountAsync(accountId, ct)).Where(f => f.SpecialUse is
            MailFolderSpecialUse.Sent or MailFolderSpecialUse.Drafts or MailFolderSpecialUse.Trash or MailFolderSpecialUse.Junk);
        var excluded = folders.Select(f => f.Id).ToHashSet();
        var count = 0;
        foreach (var message in (await messageStore.GetByAccountAsync(accountId, ct)).Where(m => !excluded.Contains(m.FolderId)))
        {
            if (await TryApplyAsync(rules, message, download: false, ct))
                count++;
        }
        return count;
    }

    private async Task<bool> TryApplyAsync(IReadOnlyList<MailRule> rules, MailMessage message, bool download, CancellationToken ct)
    {
        string? text = null;
        var isTextLoaded = false;
        foreach (var rule in rules.OrderBy(r => r.SortOrder))
        {
            if (!MatchesHeaders(rule, message))
                continue;

            if (!string.IsNullOrWhiteSpace(rule.BodyContains))
            {
                // Only now, as it may have to come from the server.
                if (!isTextLoaded)
                    text = await textSource.GetTextAsync(message, download, ct);
                isTextLoaded = true;
                if (!Contains(text, rule.BodyContains))
                    continue;
            }
            return await ApplyAsync(rule, message, ct);
        }
        return false;
    }

    private static bool Contains(string? text, string part) => text?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;

    private static bool MatchesHeaders(MailRule rule, MailMessage message)
    {
        // A rule with no conditions would match everything -- refuse it.
        if (new[] { rule.SenderContains, rule.RecipientContains, rule.SubjectContains, rule.BodyContains }.All(string.IsNullOrWhiteSpace))
            return false;

        static bool Matches(string? part, params string?[] texts) =>
            string.IsNullOrWhiteSpace(part) || texts.Any(t => Contains(t, part));
        return Matches(rule.SenderContains, message.FromAddress, message.FromDisplay)
            && Matches(rule.RecipientContains, message.ToRecipients, message.CcRecipients)
            && Matches(rule.SubjectContains, message.Subject);
    }

    // Like MessageActionService: act on the local state at once and leave the server to the
    // Outbox, since this must survive being offline the same way.
    private async Task<bool> ApplyAsync(MailRule rule, MailMessage matched, CancellationToken ct)
    {
        // As it is now: getting the text takes a while, in which the user may have dealt with it.
        if (await messageStore.GetByIdAsync(matched.Id, ct) is not { } message || message.FolderId != matched.FolderId)
            return false;

        List<OutboxAction> actions = [];
        void Enqueue(OutboxActionType type, Guid? targetFolderId = null) => actions.Add(new OutboxAction
        {
            Id = Guid.NewGuid(),
            AccountId = message.AccountId,
            Type = type,
            MessageId = message.Id,
            TargetFolderId = targetFolderId,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        if (rule.MarkRead && !message.IsRead)
        {
            await messageStore.SetReadAsync(message.Id, true, ct);
            message.IsRead = true;
            await syncService.AdjustFolderCountsAsync(message.FolderId, -1, 0, ct);
            Enqueue(OutboxActionType.MarkRead);
        }

        if (rule.MarkFlagged && !message.IsFlagged)
        {
            await messageStore.SetFlaggedAsync(message.Id, true, ct);
            message.IsFlagged = true;
            Enqueue(OutboxActionType.MarkFlagged);
        }

        if (rule.TargetFolderId is { } target && target != message.FolderId)
        {
            await messageStore.MoveAsync(message.Id, target, ct);
            var unread = message.IsRead ? 0 : 1;
            await syncService.AdjustFolderCountsAsync(message.FolderId, -unread, -1, ct);
            await syncService.AdjustFolderCountsAsync(target, unread, 1, ct);
            Enqueue(OutboxActionType.Move, target);
        }

        if (actions.Count == 0)
            return false;
        foreach (var action in actions)
            await outboxStore.EnqueueAsync(action, ct);
        if (rule.MarkFlagged)
            await syncService.RefreshFlaggedFolderCountAsync(message.AccountId, ct);

        // Best-effort immediate replay; if offline this just no-ops and stays queued.
        _ = outboxProcessor.ProcessAsync(message.AccountId, CancellationToken.None);
        return true;
    }
}
