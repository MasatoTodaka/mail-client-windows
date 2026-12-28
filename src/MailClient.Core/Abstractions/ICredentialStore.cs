namespace MailClient.Core.Abstractions;

// Default implementation (MailClient.Platform.CredentialLockerStore) uses Windows Credential Locker.
// Passwords must never be persisted anywhere else (no SQLite columns, no config files).
public interface ICredentialStore
{
    void SaveImapPassword(Guid accountId, string password);
    void SaveSmtpPassword(Guid accountId, string password);

    // For an account signed in at its provider: replaces the passwords, which both of the getters
    // then return this for. (It isn't one: IAccessTokenSource turns it into what servers accept.)
    void SaveSignInToken(Guid accountId, string token);
    string? GetSignInToken(Guid accountId);

    // null = nothing stored.
    string? GetImapPassword(Guid accountId);
    string? GetSmtpPassword(Guid accountId);
    void Remove(Guid accountId);
}
