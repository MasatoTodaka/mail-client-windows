using System.Net;
using System.Net.Sockets;
using System.Text;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Mail.Smtp;
using Xunit;

namespace MailClient.Infrastructure.Tests;

// Against a real socket: what matters is what the recipients get to see.
public sealed class SmtpSenderTests
{
    [Fact]
    public async Task BccRecipients_GetTheMessage_ButAreNotMentionedInIt()
    {
        var (commands, data) = await SendAsync(_ => null);
        Assert.Contains("RCPT TO:<visible@example.test>", commands);
        Assert.Contains("RCPT TO:<hidden@example.test>", commands);
        Assert.Contains("Subject: x", data);
        Assert.DoesNotContain("hidden", data);
    }

    [Fact]
    public async Task ARefusedRecipient_IsNotWorthRetrying()
    {
        var ex = await Assert.ThrowsAsync<SmtpRejectedException>(
            () => SendAsync(c => c.StartsWith("RCPT") ? "550 no such user" : null));
        Assert.Contains("visible@example.test", ex.Message);
    }

    [Fact]
    public async Task ABusyServer_IsWorthRetrying() =>
        await Assert.ThrowsAsync<SmtpConnectionException>(() => SendAsync(c => c.StartsWith("MAIL") ? "451 try later" : null));

    [Fact]
    public async Task AConnectionLostAfterDelivery_IsNoFailure()
    {
        var (_, data) = await SendAsync(c => c == "QUIT" ? "" : null);
        Assert.Contains("Subject: x", data);
    }

    // answer: null = the usual reply, "" = hang up.
    private static async Task<(List<string> Commands, string Data)> SendAsync(Func<string, string?> answer)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        List<string> commands = [];
        var data = new StringBuilder();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
            await using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync("220 test");
            while (await reader.ReadLineAsync() is { } command)
            {
                commands.Add(command);
                var reply = answer(command);
                if (reply == "")
                    return;
                await writer.WriteLineAsync(reply ?? command.Split(' ')[0] switch
                {
                    "EHLO" => "250-test\r\n250 AUTH PLAIN",
                    "AUTH" => "235 ok",
                    "DATA" => "354 go",
                    "QUIT" => "221 bye",
                    _ => "250 ok",
                });
                if (command != "DATA")
                    continue;
                while (await reader.ReadLineAsync() is { } line && line != ".")
                    data.AppendLine(line);
                await writer.WriteLineAsync("250 delivered");
            }
        });

        var account = new Account
        {
            Id = Guid.NewGuid(), DisplayName = "", EmailAddress = "me@example.test",
            ImapHost = "", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "",
            SmtpHost = "127.0.0.1", SmtpPort = ((IPEndPoint)listener.LocalEndpoint).Port, SmtpSecurity = SecurityMode.None, SmtpUsername = "u",
        };
        var mime = "From: me@example.test\r\nTo: visible@example.test\r\nBcc: hidden@example.test\r\nSubject: x\r\n\r\nbody\r\n"u8.ToArray();
        await new SmtpSender().SendAsync(account, "p", mime, default).WaitAsync(TimeSpan.FromSeconds(20));
        await server.WaitAsync(TimeSpan.FromSeconds(20));
        return (commands, data.ToString());
    }
}
