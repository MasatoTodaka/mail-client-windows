using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Mail.SignIn;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace MailClient.Mail.Smtp;

public sealed class SmtpSender(IAccessTokenSource? tokens = null) : ISmtpSender
{
    public async Task SendAsync(Account account, string password, byte[] mimeMessage, CancellationToken ct)
    {
        using var stream = new MemoryStream(mimeMessage);
        var message = await MimeMessage.LoadAsync(stream, ct);

        var options = account.SmtpSecurity switch
        {
            SecurityMode.SslOnConnect => SecureSocketOptions.SslOnConnect,
            SecurityMode.StartTls => SecureSocketOptions.StartTls,
            _ => SecureSocketOptions.None,
        };

        using var client = new SmtpClient();
        try
        {
            await client.ConnectAsync(account.SmtpHost, account.SmtpPort, options, ct);
            await client.SignInAsync(account, account.SmtpUsername, password, tokens, ct);
            await client.SendAsync(message, ct);
        }
        catch (SignInRequiredException ex)
        {
            throw new SmtpAuthenticationException(ex.Message, ex);
        }
        catch (AuthenticationException ex)
        {
            throw new SmtpAuthenticationException(
                account.SignIn == SignInMethod.Password
                    ? "SMTP認証に失敗しました。ユーザー名またはパスワードを確認してください。"
                    : "送信サーバーがサインインを受け付けませんでした。会社や学校のアカウントでは、管理者が SMTP での送信を許可している必要があります。", ex);
        }
        catch (SmtpCommandException ex) when ((int)ex.StatusCode >= 500)
        {
            throw new SmtpRejectedException(
                ex.Mailbox is null
                    ? $"サーバーが送信を拒否しました: {ex.Message}"
                    : $"サーバーが宛先「{ex.Mailbox.Address}」を受け付けませんでした: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is not SmtpAuthenticationException and not OperationCanceledException)
        {
            throw new SmtpConnectionException($"SMTPサーバーに接続または送信できませんでした: {ex.Message}", ex);
        }

        // Outside the above: the message is on its way, and reporting a failure would send it twice.
        try
        {
            await client.DisconnectAsync(true, ct);
        }
        catch
        {
            // Disposed below anyway.
        }
    }
}
