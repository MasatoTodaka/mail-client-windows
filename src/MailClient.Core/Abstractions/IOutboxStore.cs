using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public interface IOutboxStore
{
    Task EnqueueAsync(OutboxAction action, CancellationToken ct);
    Task<IReadOnlyList<OutboxAction>> GetPendingAsync(Guid accountId, CancellationToken ct);
    Task MarkSucceededAsync(Guid actionId, CancellationToken ct);
    // Removes an action that is done and queues what follows from it, all or nothing.
    Task ReplaceAsync(Guid actionId, IReadOnlyList<OutboxAction> followUps, CancellationToken ct);
    Task MarkFailedAsync(Guid actionId, string error, bool isBlocked, CancellationToken ct);
    // Lets a blocked or held-back action go ahead.
    Task UnblockAsync(Guid actionId, CancellationToken ct);

    // Messages of all accounts that are still waiting to be sent.
    Task<IReadOnlyList<OutboxAction>> GetUnsentAsync(CancellationToken ct);
}
