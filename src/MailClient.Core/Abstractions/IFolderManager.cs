using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

// Changes to the folders themselves. These need the server at once, unlike what is done to
// messages, and throw if it can't be reached or refuses.
public interface IFolderManager
{
    Task CreateAsync(Guid accountId, string name, CancellationToken ct);
    Task RenameAsync(MailFolder folder, string newName, CancellationToken ct);

    // Its messages go to the trash. On Gmail they stay wherever else they are.
    Task DeleteAsync(MailFolder folder, CancellationToken ct);

    // Forgets the folders that are no longer on the server, going by the list it has just given.
    // Returns those that rules moved messages to: these rules are gone as well.
    Task<IReadOnlyList<MailFolder>> ForgetMissingAsync(
        IImapAccountClient client, Guid accountId, IReadOnlyList<MailFolder> onServer, CancellationToken ct);
}
