using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

// Changes to the folders themselves. These need the server at once, unlike what is done to
// messages, and throw if it can't be reached or refuses.
public interface IFolderManager
{
    Task CreateAsync(Guid accountId, string name, CancellationToken ct);
    Task RenameAsync(MailFolder folder, string newName, CancellationToken ct);

    // Its messages go to the trash.
    Task DeleteAsync(MailFolder folder, CancellationToken ct);
}
