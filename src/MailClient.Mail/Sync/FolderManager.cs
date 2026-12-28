using MailClient.Core.Abstractions;
using MailClient.Core.Models;

namespace MailClient.Mail.Sync;

public sealed class FolderManager(
    IAccountStore accountStore,
    IFolderStore folderStore,
    IMessageStore messageStore,
    ICredentialStore credentialStore,
    IOutboxProcessor outboxProcessor,
    Func<IImapAccountClient> imapClientFactory) : IFolderManager
{
    public Task CreateAsync(Guid accountId, string name, CancellationToken ct) =>
        WithClientAsync(accountId, client => client.CreateFolderAsync(Checked(name), ct), ct);

    public async Task RenameAsync(MailFolder folder, string newName, CancellationToken ct)
    {
        newName = Checked(newName);
        var (stored, imapFullName) = await GetOrdinaryAsync(folder.Id, ct);
        await WithClientAsync(stored.AccountId, async client =>
        {
            var (fullName, separator) = await client.RenameFolderAsync(imapFullName, newName, ct);
            await folderStore.RenameAsync(stored, fullName, separator, newName, ct);
        }, ct);
    }

    public async Task DeleteAsync(MailFolder folder, CancellationToken ct)
    {
        var (stored, imapFullName) = await GetOrdinaryAsync(folder.Id, ct);
        var trash = (await folderStore.GetByAccountAsync(stored.AccountId, ct)).FirstOrDefault(f => f.SpecialUse == MailFolderSpecialUse.Trash);
        if (trash?.ImapFullName is not { } trashFullName)
            throw new InvalidOperationException("ゴミ箱が見つからないため、フォルダを削除できません。");

        // First, whatever is still to be moved in or out.
        await outboxProcessor.ProcessAsync(stored.AccountId, ct);
        if ((await messageStore.GetRefsByServerFolderAsync(stored.Id, ct)).Any(m => m.IsMovePending))
            throw new InvalidOperationException("このフォルダから移動中のメールがあります。しばらくしてからもう一度お試しください。");

        await WithClientAsync(stored.AccountId, client => client.DeleteFolderAsync(imapFullName, trashFullName, ct), ct);

        // They are in the trash now, and come back with the next sync of that.
        var messages = await messageStore.GetPageAsync(stored.Id, skip: 0, take: int.MaxValue, ct);
        await folderStore.DeleteAsync(stored.Id, ct);
        foreach (var message in messages)
            BodyFiles.Delete(message);
    }

    private static string Checked(string name) =>
        name.Trim() is { Length: > 0 and <= 100 } trimmed ? trimmed : throw new InvalidOperationException("フォルダ名を1～100文字で入力してください。");

    // The others have a purpose, for the server or for this app.
    private async Task<(MailFolder Folder, string ImapFullName)> GetOrdinaryAsync(Guid folderId, CancellationToken ct)
    {
        var folder = await folderStore.GetByIdAsync(folderId, ct) ?? throw new InvalidOperationException("フォルダが見つかりません。");
        return folder is { SpecialUse: MailFolderSpecialUse.None, ImapFullName: { } imapFullName }
            ? (folder, imapFullName)
            : throw new InvalidOperationException("このフォルダは変更できません。");
    }

    private async Task WithClientAsync(Guid accountId, Func<IImapAccountClient, Task> action, CancellationToken ct)
    {
        var account = await accountStore.GetByIdAsync(accountId, ct) ?? throw new InvalidOperationException("アカウントが見つかりません。");
        var password = credentialStore.GetImapPassword(accountId)
            ?? throw new ImapAuthenticationException("保存されたパスワードが見つかりません。");
        using var client = imapClientFactory();
        await client.ConnectAsync(account, password, ct);
        await action(client);
        await client.DisconnectAsync();
    }
}
