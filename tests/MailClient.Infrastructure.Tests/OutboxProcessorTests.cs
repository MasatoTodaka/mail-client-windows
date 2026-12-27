using System.Text.Json;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Data;
using MailClient.Data.Repositories;
using MailClient.Mail.Sync;
using Xunit;

namespace MailClient.Infrastructure.Tests;

public sealed class OutboxProcessorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mailclient-test-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AMessageStillBeingSent_IsNotSentAgainByAnOverlappingRun()
    {
        var db = new MailDbContext(Path.Combine(_root, "test.db"));
        await db.MigrateAsync();
        var account = new Account
        {
            Id = Guid.NewGuid(), DisplayName = "t", EmailAddress = "t@x",
            ImapHost = "x", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "t",
            SmtpHost = "x", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "t",
        };
        var accounts = new AccountRepository(db);
        await accounts.SaveAsync(account, default);
        var eml = Path.Combine(_root, "a.eml");
        await File.WriteAllTextAsync(eml, "Subject: x\r\n\r\n");
        var outbox = new OutboxRepository(db);
        await outbox.EnqueueAsync(new OutboxAction
        {
            Id = Guid.NewGuid(), AccountId = account.Id, Type = OutboxActionType.SendMessage,
            PayloadJson = JsonSerializer.Serialize(new OutboxSendPayload(eml)), CreatedAt = DateTimeOffset.UtcNow,
        }, default);

        var smtp = new SlowSender();
        var processor = new OutboxProcessor(
            accounts, new FolderRepository(db), new MessageRepository(db), outbox, new Passwords(), smtp,
            () => System.Reflection.DispatchProxy.Create<IImapAccountClient, UnreadBadgeTests.NoOp>());

        var first = processor.ProcessAsync(account.Id, default);
        await smtp.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = processor.ProcessAsync(account.Id, default);
        await Task.Delay(200); // enough for the second run to reach the sender, if it were let through
        smtp.Finish.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, smtp.Count);
        Assert.Empty(await outbox.GetPendingAsync(account.Id, default));
    }

    private sealed class SlowSender : ISmtpSender
    {
        private int _count;
        public int Count => _count;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAsync(Account account, string password, byte[] mimeMessage, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            Started.TrySetResult();
            return Finish.Task;
        }
    }

    private sealed class Passwords : ICredentialStore
    {
        public void SaveImapPassword(Guid accountId, string password) { }
        public void SaveSmtpPassword(Guid accountId, string password) { }
        public string? GetImapPassword(Guid accountId) => "p";
        public string? GetSmtpPassword(Guid accountId) => "p";
        public void Remove(Guid accountId) { }
    }
}
