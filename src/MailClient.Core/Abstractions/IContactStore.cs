using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public interface IContactStore
{
    // Everyone the user has written to or received mail from, the likeliest recipients first.
    Task<IReadOnlyList<Contact>> GetAllAsync(CancellationToken ct);
}
