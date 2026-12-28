using System.Reflection;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Data;
using MailClient.Data.Repositories;
using MailClient.Mail.Rules;
using MailClient.Mail.Sync;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Shell;
using Xunit;

namespace MailClient.Infrastructure.Tests;

// Real database, sync service and view model; only the network and the UI thread are faked.
// The counts used to change in the database alone, so the sidebar kept the old number until the
// next sync happened to run.
public sealed class UnreadBadgeTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mailclient-test-{Guid.NewGuid():N}.db");
    private readonly Account _account = new()
    {
        Id = Guid.NewGuid(), DisplayName = "t", EmailAddress = "t@x",
        ImapHost = "x", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "t",
        SmtpHost = "x", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "t",
    };
    private MailFolder _inbox = null!, _trash = null!, _today = null!;
    private FolderRepository _folders = null!;
    private MessageRepository _messages = null!;
    private MessageActionService _actions = null!;
    private MailRuleEngine _rules = null!;
    private AccountNode _node = null!;

    public async Task InitializeAsync()
    {
        var db = new MailDbContext(_dbPath);
        await db.MigrateAsync();
        var accounts = new AccountRepository(db);
        await accounts.SaveAsync(_account, default);

        _folders = new FolderRepository(db);
        _messages = new MessageRepository(db);
        _inbox = await AddFolderAsync("INBOX", MailFolderSpecialUse.Inbox, unread: 2);
        _trash = await AddFolderAsync("Trash", MailFolderSpecialUse.Trash, unread: 0);
        _today = await AddFolderAsync(null, MailFolderSpecialUse.Today, unread: 2);

        var credentials = Fake<ICredentialStore>();
        var outbox = Fake<IOutboxStore>();
        var outboxProcessor = Fake<IOutboxProcessor>();
        var ruleStore = new MailRuleRepository(db);
        var sync = new MailSyncService(
            accounts, _folders, _messages, credentials, new SettingsRepository(db), () => throw new InvalidOperationException());
        _actions = new MessageActionService(_messages, _folders, outbox, outboxProcessor, sync);
        _rules = new MailRuleEngine(ruleStore, _messages, _folders, sync, outbox, outboxProcessor, Fake<IMessageTextSource>());
        await ruleStore.SaveAsync(new MailRule
        {
            Id = Guid.NewGuid(), AccountId = _account.Id, SubjectContains = "rule", TargetFolderId = _trash.Id,
        }, default);

        var sidebar = new SidebarViewModel(
            accounts, _folders, credentials, sync, outboxProcessor, new ImmediateDispatcher(), () => throw new InvalidOperationException(),
            Fake<IFolderManager>());
        _node = new AccountNode(_account) { Folders = { _today, _inbox, _trash } };
        _node.RecalculateUnreadTotal();
        sidebar.Accounts.Add(_node);
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ReadingAMessage_LowersTheBadgeAtOnce_WithoutReplacingTheRow()
    {
        var message = await AddMessageAsync("hello");
        Assert.Equal(2, _node.UnreadTotal); // 今日 repeats INBOX's messages and must not add to it

        var notified = 0;
        _inbox.PropertyChanged += (_, _) => notified++;
        await _actions.SetReadAsync(message, true, default);

        Assert.Same(_inbox, _node.Folders[1]);
        Assert.Equal(1, _inbox.UnreadCount);
        Assert.Equal(1, _node.UnreadTotal);
        Assert.Equal(1, notified);
        Assert.Equal(1, (await _folders.GetByIdAsync(_inbox.Id, default))!.UnreadCount);

        await _actions.SetReadAsync(message, false, default);
        Assert.Equal(2, _inbox.UnreadCount);
    }

    [Fact]
    public async Task MovingAnUnreadMessage_MovesItsCount()
    {
        await _actions.MoveToSpecialFolderAsync(await AddMessageAsync("hello"), MailFolderSpecialUse.Trash, default);

        Assert.Equal((1, 1), (_inbox.UnreadCount, _trash.UnreadCount));
        Assert.Equal((1, 1), (_inbox.TotalCount, _trash.TotalCount));
        Assert.Equal(2, _node.UnreadTotal);
    }

    [Fact]
    public async Task ARule_MovesTheCountToo()
    {
        Assert.True(await _rules.TryApplyAsync(await AddMessageAsync("rule"), default));

        Assert.Equal((1, 1), (_inbox.UnreadCount, _trash.UnreadCount));
    }

    [Fact]
    public async Task OverlappingChanges_AreAllCounted_AndNeverGoBelowZero()
    {
        await _folders.UpdateCountsAsync(_inbox.Id, 20, 20, default);
        await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => Task.Run(() => _folders.AdjustCountsAsync(_inbox.Id, -1, 0, default))));
        Assert.Equal((5, 20), await _folders.AdjustCountsAsync(_inbox.Id, 0, 0, default));

        Assert.Equal((0, 0), await _folders.AdjustCountsAsync(_inbox.Id, -99, -99, default));
        Assert.Null(await _folders.AdjustCountsAsync(Guid.NewGuid(), 1, 1, default));
    }

    private async Task<MailFolder> AddFolderAsync(string? imapName, MailFolderSpecialUse use, int unread)
    {
        var folder = new MailFolder
        {
            Id = Guid.NewGuid(), AccountId = _account.Id, ImapFullName = imapName, DisplayName = imapName ?? "今日",
            SpecialUse = use, UnreadCount = unread, TotalCount = unread,
        };
        await _folders.SaveAsync(folder, default);
        return folder;
    }

    private async Task<MailMessage> AddMessageAsync(string subject)
    {
        var message = new MailMessage
        {
            Id = Guid.NewGuid(), AccountId = _account.Id, FolderId = _inbox.Id, Uid = 1, Subject = subject,
            FromDisplay = "", FromAddress = "", ToRecipients = "", Date = DateTimeOffset.UtcNow,
        };
        await _messages.SaveAsync(message, default);
        return message;
    }

    private static T Fake<T>() where T : class => DispatchProxy.Create<T, NoOp>();

    public class NoOp : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(Task) ? Task.CompletedTask : null;
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public void Post(Action action) => action();
    }
}
