using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public interface IMessageTextSource
{
    // What the message says, without formatting. null = not on this PC, and it couldn't (or, without
    // download, shouldn't) be fetched.
    Task<string?> GetTextAsync(MailMessage message, bool download, CancellationToken ct);
}
