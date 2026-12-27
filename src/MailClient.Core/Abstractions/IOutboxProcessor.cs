using MailClient.Core.Events;
using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

// Replays queued OutboxAction rows for an account against the server (implemented over MailKit
// in MailClient.Mail). Safe to call opportunistically — a no-op if nothing is pending, and a
// no-op (leaving everything queued) if the account can't currently be reached, in which case it
// tries again by itself after a while.
public interface IOutboxProcessor
{
    Task ProcessAsync(Guid accountId, CancellationToken ct);

    // Takes a message out of the queue. false = too late, it has been sent.
    Task<bool> CancelSendAsync(OutboxAction action, CancellationToken ct);

    // Both may be raised on any thread. SendFailed: once per message, not for every retry.
    event EventHandler<SendFailedEventArgs>? SendFailed;
    event EventHandler? MessageSent;
}
