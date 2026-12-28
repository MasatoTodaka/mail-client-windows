using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public interface IAccessTokenSource
{
    // What the servers of an account signed in at its provider accept for about an hour.
    // Throws SignInRequiredException if only the user can help.
    Task<string> GetAccessTokenAsync(Account account, CancellationToken ct);

    // The server didn't accept it: the next one is a new one.
    void ForgetAccessToken(Guid accountId);
}

// Email: the address signed in with. Token: for ICredentialStore. IsWork: of a company or a school.
public sealed record SignInResult(string Email, string Token, bool IsWork);

public interface IProviderSignIn
{
    // Waits for the user, who does this in the browser.
    Task<SignInResult> SignInAsync(SignInMethod provider, string? address, Func<Uri, Task> openBrowser, CancellationToken ct);

    // The key that goes with Google's client id. Empty = remove.
    void SaveGoogleClientSecret(string secret);
    bool HasGoogleClientSecret { get; }
}

public sealed class SignInRequiredException(string message) : Exception(message);
