using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public interface IMailRuleEngine
{
    // Applies the account's first matching rule to the message (in the order
    // the user gave them), if any. Returns true if there was something to do.
    Task<bool> TryApplyAsync(MailMessage message, CancellationToken ct);

    // Runs TryApplyAsync over every locally-known message for the account (e.g. after the user
    // adds a new rule and wants it applied retroactively). Returns how many messages
    // that concerned. Leaves out what was sent or
    // thrown away. Rules about the text only see messages whose text is on this PC.
    Task<int> RunNowAsync(Guid accountId, CancellationToken ct);
}
