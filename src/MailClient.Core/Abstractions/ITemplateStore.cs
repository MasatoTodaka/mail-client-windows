using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public interface ITemplateStore
{
    Task<IReadOnlyList<MessageTemplate>> GetAllAsync(CancellationToken ct); // by name
    Task SaveAsync(MessageTemplate template, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
}
