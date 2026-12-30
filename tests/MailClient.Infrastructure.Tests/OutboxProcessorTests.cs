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

    private async Task<(OutboxProcessor, OutboxRepository, MessageRepository, Account, MailMessage)> CreateAsync(
        ISmtpSender smtp, Func<bool> isImapReachable, List<string> imapCalls, SignInMethod signIn = SignInMethod.Password,
        Func<Task>? append = null)
    {
        var db = new MailDbContext(Path.Combine(_root, "test.db"));
        await db.MigrateAsync();
        var account = new Account
        {
            Id = Guid.NewGuid(), DisplayName = "t", EmailAddress = "t@x", Signature = "s", SignIn = signIn,
            ImapHost = "x", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "t",
            SmtpHost = "x", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "t",
        };
        var accounts = new AccountRepository(db);
        await accounts.SaveAsync(account, default);
        Assert.Equal("s", (await accounts.GetByIdAsync(account.Id, default))!.Signature);

        var folders = new FolderRepository(db);
        MailFolder NewFolder(string name, MailFolderSpecialUse use) => new()
        {
            Id = Guid.NewGuid(), AccountId = account.Id, ImapFullName = name, DisplayName = name, SpecialUse = use, UidValidity = 1,
        };
        var inbox = NewFolder("INBOX", MailFolderSpecialUse.Inbox);
        await folders.SaveAsync(inbox, default);
        await folders.SaveAsync(NewFolder("Sent", MailFolderSpecialUse.Sent), default);
        var messages = new MessageRepository(db);
        var original = new MailMessage
        {
            Id = Guid.NewGuid(), AccountId = account.Id, FolderId = inbox.Id, Uid = 5, MessageId = "o@x", Subject = "",
            FromDisplay = "", FromAddress = "a@x", ToRecipients = "", Date = DateTimeOffset.UtcNow,
        };
        await messages.SaveAsync(original, default);

        var outbox = new OutboxRepository(db);
        var eml = Path.Combine(_root, "a.eml");
        await File.WriteAllTextAsync(eml, "Subject: x\r\n\r\n");
        await outbox.EnqueueAsync(new OutboxAction
        {
            Id = Guid.NewGuid(), AccountId = account.Id, Type = OutboxActionType.SendMessage,
            PayloadJson = JsonSerializer.Serialize(new OutboxSendPayload(eml, original.Id)), CreatedAt = DateTimeOffset.UtcNow,
        }, default);

        var processor = new OutboxProcessor(accounts, folders, messages, outbox, new Passwords(), smtp, () =>
            MovedMessageTests.Stub.Of<IImapAccountClient>((method, args) =>
            {
                if (method.Name == "ConnectAsync" && !isImapReachable())
                    return Task.FromException(new ImapConnectionException("offline"));
                if (method.Name is "MarkAnsweredAsync" or "AppendAsync")
                    lock (imapCalls)
                        imapCalls.Add($"{method.Name} {args[0]}");
                if (method.Name == "AppendAsync" && append is not null)
                    return append();
                return method.ReturnType == typeof(Task<uint?>) ? Task.FromResult<uint?>(5)
                    : method.ReturnType == typeof(void) ? null
                    : Task.CompletedTask;
            })) { RetryDelays = [TimeSpan.FromMilliseconds(20)] };
        return (processor, outbox, messages, account, original);
    }

    private sealed class Sender(Func<int, Exception?> fail) : ISmtpSender
    {
        private int _attempts;
        public int Attempts => _attempts;

        public Task SendAsync(Account account, string password, byte[] mimeMessage, CancellationToken ct) =>
            fail(Interlocked.Increment(ref _attempts)) is { } ex ? Task.FromException(ex) : Task.CompletedTask;
    }

    [Fact]
    public async Task ATemporaryFailure_IsReportedOnce_AndRetriedUntilItWorks()
    {
        List<string> calls = [];
        var smtp = new Sender(n => n < 4 ? new SmtpConnectionException("offline") : null);
        var (processor, outbox, messages, account, original) = await CreateAsync(smtp, () => true, calls);
        var failures = 0;
        var sent = new TaskCompletionSource();
        processor.SendFailed += (_, e) => failures += e.WillRetry ? 1 : 100;
        processor.MessageSent += (_, _) => sent.TrySetResult();

        await processor.ProcessAsync(account.Id, default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForAsync(() => calls.Count == 2);

        Assert.Equal((4, 1), (smtp.Attempts, failures));
        Assert.Equal(["AppendAsync Sent", "MarkAnsweredAsync INBOX"], calls);
        Assert.True((await messages.GetByIdAsync(original.Id, default))!.IsAnswered);
    }

    [Fact]
    public async Task ARejectedMessage_WaitsForTheUser()
    {
        var smtp = new Sender(n => n == 1 ? new SmtpRejectedException("no such user") : null);
        var (processor, outbox, _, account, _) = await CreateAsync(smtp, () => true, []);
        var willRetry = true;
        processor.SendFailed += (_, e) => willRetry = e.WillRetry;

        await processor.ProcessAsync(account.Id, default);
        await processor.ProcessAsync(account.Id, default);
        Assert.Equal((1, false), (smtp.Attempts, willRetry));
        var unsent = Assert.Single(await outbox.GetUnsentAsync(default));
        Assert.Equal((true, "no such user"), (unsent.IsBlocked, unsent.LastError));

        await outbox.UnblockAsync(unsent.Id, default);
        await processor.ProcessAsync(account.Id, default);
        Assert.Empty(await outbox.GetUnsentAsync(default));
        Assert.Equal(2, smtp.Attempts);
    }

    [Fact]
    public async Task WithoutImap_MessagesStillGoOut_AndTheRestFollowsLater()
    {
        List<string> calls = [];
        var isReachable = false;
        var smtp = new Sender(_ => null);
        var (processor, outbox, _, account, _) = await CreateAsync(smtp, () => Volatile.Read(ref isReachable), calls);

        await processor.ProcessAsync(account.Id, default);
        Assert.Equal(1, smtp.Attempts);
        Assert.Empty(await outbox.GetUnsentAsync(default));

        Volatile.Write(ref isReachable, true);
        await WaitForAsync(() => calls.Count == 2);
        Assert.Equal(["AppendAsync Sent", "MarkAnsweredAsync INBOX"], calls);
        await WaitForAsync(() => !File.Exists(Path.Combine(_root, "a.eml")));
        Assert.Equal(1, smtp.Attempts);
    }

    [Fact]
    public async Task ACancelledMessage_IsNeverSent()
    {
        var smtp = new Sender(_ => null);
        var (processor, outbox, _, account, _) = await CreateAsync(smtp, () => true, []);
        var action = Assert.Single(await outbox.GetUnsentAsync(default));

        Assert.True(await processor.CancelSendAsync(action, default));
        Assert.False(await processor.CancelSendAsync(action, default));
        await processor.ProcessAsync(account.Id, default);
        Assert.Equal(0, smtp.Attempts);
        Assert.False(File.Exists(Path.Combine(_root, "a.eml")));
    }

    [Fact]
    public async Task AHeldBackMessage_GoesOutWhenItsTimeHasCome_AndHoldsUpNothingElse()
    {
        var smtp = new Sender(_ => null);
        List<string> calls = [];
        var (processor, outbox, _, account, original) = await CreateAsync(smtp, () => true, calls);
        var first = Assert.Single(await outbox.GetUnsentAsync(default));
        await outbox.MarkSucceededAsync(first.Id, default);
        await outbox.EnqueueAsync(new OutboxAction
        {
            Id = first.Id, AccountId = account.Id, Type = first.Type, PayloadJson = first.PayloadJson,
            CreatedAt = first.CreatedAt, NotBefore = DateTimeOffset.UtcNow.AddSeconds(1.5),
        }, default);
        await outbox.EnqueueAsync(new OutboxAction
        {
            Id = Guid.NewGuid(), AccountId = account.Id, Type = OutboxActionType.MarkAnswered, MessageId = original.Id,
            CreatedAt = DateTimeOffset.UtcNow,
        }, default);

        await processor.ProcessAsync(account.Id, default);
        Assert.Equal((0, 1), (smtp.Attempts, calls.Count));
        await WaitForAsync(() => smtp.Attempts > 0);
        await WaitForAsync(() => outbox.GetPendingAsync(account.Id, default).Result.Count == 0);
        Assert.Equal(1, smtp.Attempts);
    }

    [Fact]
    public async Task AScheduledMessage_WaitsForItsTime_EvenIfTheAppIsClosedMeanwhile()
    {
        var smtp = new Sender(_ => null);
        var (processor, outbox, _, account, _) = await CreateAsync(smtp, () => true, []);
        var first = Assert.Single(await outbox.GetUnsentAsync(default));
        async Task ScheduleAsync(DateTimeOffset time)
        {
            await outbox.MarkSucceededAsync(first.Id, default);
            (first.NotBefore, first.IsScheduled) = (time, true);
            await outbox.EnqueueAsync(first, default);
        }

        await ScheduleAsync(DateTimeOffset.UtcNow.AddDays(3));
        await processor.ProcessAsync(account.Id, default);
        var outgoing = new MailClient.ViewModels.Compose.OutgoingViewModel(
            outbox, processor, new DraftRepository(new MailDbContext(Path.Combine(_root, "test.db"))), new MailClient.Core.AppDataPaths(_root),
            MovedMessageTests.Stub.Of<IUiDispatcher>((_, _) => null));
        await outgoing.SendHeldAsync();
        await outgoing.RefreshAsync();
        Assert.Equal(0, smtp.Attempts);
        Assert.Equal((0, "今すぐ送信"), (outgoing.FailedCount, outgoing.Unsent.Single().SendText));
        Assert.Contains("に送信します", outgoing.Unsent.Single().Status);

        await ScheduleAsync(DateTimeOffset.UtcNow.AddDays(-1));
        await outgoing.ResumeAsync();
        Assert.Equal(1, smtp.Attempts);
    }

    [Fact]
    public async Task ASentMessage_IsOffTheQueue_BeforeItsCopyIsFiled()
    {
        List<string> calls = [];
        var smtp = new Sender(_ => null);
        OutboxRepository? store = null;
        Guid accountId = default;
        List<OutboxActionType> queued = [];
        var isRefused = false;
        var (processor, outbox, _, account, _) = await CreateAsync(smtp, () => true, calls, append: async () =>
        {
            queued.AddRange((await store!.GetPendingAsync(accountId, default)).Select(a => a.Type));
            throw isRefused ? new MailKit.FolderNotFoundException("Sent") : new IOException("connection lost");
        });
        (store, accountId) = (outbox, account.Id);

        await processor.ProcessAsync(account.Id, default);
        Assert.DoesNotContain(OutboxActionType.SendMessage, queued);
        Assert.Equal(OutboxActionType.Append, Assert.Single(await outbox.GetPendingAsync(account.Id, default)).Type);
        Assert.True(File.Exists(Path.Combine(_root, "a.eml"))); // for the next try

        isRefused = true;
        await processor.ProcessAsync(account.Id, default);
        Assert.Empty(await outbox.GetPendingAsync(account.Id, default));
        Assert.False(File.Exists(Path.Combine(_root, "a.eml")));
        Assert.Equal(1, smtp.Attempts);
    }

    [Fact]
    public async Task GoogleAndMicrosoft_KeepTheirOwnCopyOfWhatIsSent()
    {
        List<string> calls = [];
        var (processor, _, _, account, _) = await CreateAsync(new Sender(_ => null), () => true, calls, SignInMethod.Google);
        await processor.ProcessAsync(account.Id, default);
        Assert.Equal(["MarkAnsweredAsync INBOX"], calls);
        Assert.False(File.Exists(Path.Combine(_root, "a.eml")));
    }

    [Fact]
    public async Task AHeldBackMessage_CanBeTakenBack_OrSentAtOnce()
    {
        foreach (var takeBack in new[] { true, false })
        {
            var smtp = new Sender(_ => null);
            var (processor, outbox, _, account, _) = await CreateAsync(smtp, () => true, []);
            var first = Assert.Single(await outbox.GetUnsentAsync(default));
            await outbox.MarkSucceededAsync(first.Id, default);
            first.NotBefore = DateTimeOffset.UtcNow.AddMinutes(1);
            await outbox.EnqueueAsync(first, default);
            await processor.ProcessAsync(account.Id, default);
            Assert.Equal(0, smtp.Attempts);

            if (takeBack)
                Assert.True(await processor.CancelSendAsync(first, default));
            else
                await outbox.UnblockAsync(first.Id, default);
            await processor.ProcessAsync(account.Id, default);
            Assert.Equal(takeBack ? 0 : 1, smtp.Attempts);
            Assert.Empty(await outbox.GetUnsentAsync(default));
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(Path.Combine(_root, "test.db"));
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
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
        public void SaveSignInToken(Guid accountId, string token) { }
        public string? GetSignInToken(Guid accountId) => null;
        public string? GetImapPassword(Guid accountId) => "p";
        public string? GetSmtpPassword(Guid accountId) => "p";
        public void Remove(Guid accountId) { }
    }
}
