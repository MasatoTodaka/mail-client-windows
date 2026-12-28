using MailClient.Core.Abstractions;
using Windows.Security.Credentials;

namespace MailClient.Platform;

// Passwords round-trip exclusively through Windows Credential Locker (PasswordVault) — never
// through SQLite or any file. PasswordVault requires package identity, which is why the app is
// packaged as MSIX (see MailClient.App.csproj) rather than run as a plain unpackaged exe.
public sealed class CredentialLockerStore : ICredentialStore
{
    private const string ImapResource = "MailClient.Imap";
    private const string SmtpResource = "MailClient.Smtp";
    private const string TokenResource = "MailClient.Token";

    // The locker takes about 1,200 characters at a time, and Microsoft's tokens can be longer.
    private const int TokenPartLength = 1000;
    private const int MaxTokenParts = 8;

    // Replacing a token takes several steps, during which others must not find it missing or incomplete.
    private readonly object _gate = new();

    public void SaveImapPassword(Guid accountId, string password)
    {
        lock (_gate)
        {
            RemoveToken(accountId);
            Save(ImapResource, accountId, password);
        }
    }

    public void SaveSmtpPassword(Guid accountId, string password)
    {
        lock (_gate)
        {
            RemoveToken(accountId);
            Save(SmtpResource, accountId, password);
        }
    }

    public void SaveSignInToken(Guid accountId, string token)
    {
        var parts = token.Chunk(TokenPartLength).Select(p => new string(p)).ToList();
        if (parts.Count is 0 or > MaxTokenParts)
            throw new InvalidOperationException("サインインの情報を保存できません。");

        lock (_gate)
        {
            Remove(accountId);
            for (var i = 0; i < parts.Count; i++)
                Save($"{TokenResource}.{i}", accountId, parts[i]);
        }
    }

    public string? GetSignInToken(Guid accountId)
    {
        lock (_gate)
        {
            var parts = Enumerable.Range(0, MaxTokenParts).Select(i => TryRetrieve($"{TokenResource}.{i}", accountId)).TakeWhile(p => p is not null);
            return string.Concat(parts) is { Length: > 0 } token ? token : null;
        }
    }

    private static void RemoveToken(Guid accountId)
    {
        for (var i = 0; i < MaxTokenParts; i++)
            RemoveIfExists($"{TokenResource}.{i}", accountId);
    }

    public string? GetImapPassword(Guid accountId) => TryRetrieve(ImapResource, accountId) ?? GetSignInToken(accountId);

    public string? GetSmtpPassword(Guid accountId) => TryRetrieve(SmtpResource, accountId) ?? GetSignInToken(accountId);

    public void Remove(Guid accountId)
    {
        RemoveIfExists(ImapResource, accountId);
        RemoveIfExists(SmtpResource, accountId);
        RemoveToken(accountId);
    }

    private static void Save(string resource, Guid accountId, string password)
    {
        RemoveIfExists(resource, accountId);
        new PasswordVault().Add(new PasswordCredential(resource, accountId.ToString(), password));
    }

    private static string? TryRetrieve(string resource, Guid accountId)
    {
        try
        {
            var credential = new PasswordVault().Retrieve(resource, accountId.ToString());
            credential.RetrievePassword();
            return credential.Password;
        }
        catch (Exception)
        {
            // PasswordVault has no TryGet API — it throws when the (resource, user) pair is absent.
            return null;
        }
    }

    private static void RemoveIfExists(string resource, Guid accountId)
    {
        try
        {
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(resource, accountId.ToString()));
        }
        catch (Exception)
        {
            // Nothing stored yet — nothing to remove.
        }
    }
}
