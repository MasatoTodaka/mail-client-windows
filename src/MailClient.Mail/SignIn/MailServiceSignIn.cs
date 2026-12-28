using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailKit;
using MailKit.Security;

namespace MailClient.Mail.SignIn;

internal static class MailServiceSignIn
{
    public static async Task SignInAsync(
        this IMailService client, Account account, string userName, string password, IAccessTokenSource? tokens, CancellationToken ct)
    {
        if (account.SignIn == SignInMethod.Password)
        {
            await client.AuthenticateAsync(userName, password, ct);
            return;
        }

        if (tokens is null)
            throw new InvalidOperationException("サインインの方法に対応していません。");
        var token = await tokens.GetAccessTokenAsync(account, ct);
        try
        {
            await client.AuthenticateAsync(new SaslMechanismOAuth2(userName, token), ct);
        }
        catch (AuthenticationException)
        {
            tokens.ForgetAccessToken(account.Id);
            throw;
        }
    }
}
