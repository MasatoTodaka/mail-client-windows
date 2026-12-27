using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public interface IDraftStore
{
    Task<IReadOnlyList<Draft>> GetAllAsync(CancellationToken ct); // newest first
    Task SaveAsync(Draft draft, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
}
