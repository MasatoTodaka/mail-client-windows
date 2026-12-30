using System.Reflection;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Data;
using MailClient.Data.Repositories;
using MailClient.Mail.Sync;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Shell;
using Xunit;

namespace MailClient.Infrastructure.Tests;

// A message gets a new UID when the server moves it, and its old UID can belong to a different
// message in the new folder. Everything is real here except the IMAP server, which is a small
// in-memory one that numbers messages per folder the way a real server does.
public sealed class MovedMessageTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("mailclient-test-").FullName;
    private readonly FakeServer _server = new();
    private readonly Account _account = new()
    {
        Id = Guid.NewGuid(), DisplayName = "t", EmailAddress = "t@x",
        ImapHost = "x", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "t",
        SmtpHost = "x", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "t",
    };
    private MailDbContext _db = null!;
    private MailFolder _inbox = null!, _archive = null!, _trash = null!;
    private FolderRepository _folders = null!;
    private MessageRepository _messages = null!;
    private OutboxRepository _outbox = null!;
    private OutboxProcessor _processor = null!;
    private MailSyncService _sync = null!;
    private MessageActionService _actions = null!;
    private ReadingPaneViewModel _readingPane = null!;

    public async Task InitializeAsync()
    {
        _db = new MailDbContext(Path.Combine(_root, "test.db"));
        await _db.MigrateAsync();
        var accounts = new AccountRepository(_db);
        await accounts.SaveAsync(_account, default);
        _folders = new FolderRepository(_db);
        _inbox = await AddFolderAsync("INBOX", MailFolderSpecialUse.Inbox);
        _archive = await AddFolderAsync("Archive", MailFolderSpecialUse.Archive);
        _trash = await AddFolderAsync("Trash", MailFolderSpecialUse.Trash);

        _server.AccountId = _account.Id;
        // "target" is INBOX's UID 1, and so is the unrelated "other" in Archive and Trash.
        _server.Add("INBOX", "target");
        _server.Add("Archive", "other-archive");
        _server.Add("Trash", "other-trash");

        _messages = new MessageRepository(_db);
        _outbox = new OutboxRepository(_db);
        var passwords = Stub.Of<ICredentialStore>((_, _) => "p");
        _processor = new OutboxProcessor(
            accounts, _folders, _messages, _outbox, passwords, Stub.Of<ISmtpSender>((_, _) => Task.CompletedTask), _server.CreateClient);
        _sync = new MailSyncService(accounts, _folders, _messages, passwords, new SettingsRepository(_db), _server.CreateClient);
        _actions = new MessageActionService(_messages, _folders, _outbox, _processor, _sync);
        _readingPane = new ReadingPaneViewModel(
            _messages, new AttachmentRepository(_db), _folders, accounts, passwords, _server.CreateClient,
            new AppDataPaths(_root), _actions, Stub.Of<ISenderLogoService>((_, _) => null),
            new MailClient.ViewModels.Search.BodyIndexer(_messages, new MailClient.Data.Search.FtsSearchIndex(_db)), new SettingsRepository(_db),
            Stub.Of<IUnsubscriber>((_, _) => Task.CompletedTask));

        foreach (var folder in new[] { _inbox, _archive, _trash })
            await _sync.SyncFolderAsync(folder.Id, SyncDepth.RecentOnly, default);
    }

    private FolderManager NewFolderManager() => new(
        new AccountRepository(_db), _folders, _messages, new MailRuleRepository(_db), Stub.Of<ICredentialStore>((_, _) => "p"), _processor,
        _server.CreateClient);

    [Fact]
    public async Task ARenamedFolder_KeepsItsMessages_AndTakesThoseInsideAlong()
    {
        var project = await AddFolderAsync("Project", MailFolderSpecialUse.None);
        var inner = await AddFolderAsync("Project/Old", MailFolderSpecialUse.None);
        var similar = await AddFolderAsync("Project2", MailFolderSpecialUse.None);
        _server.Add("Project", "p");
        await _sync.SyncFolderAsync(project.Id, SyncDepth.RecentOnly, default);

        await NewFolderManager().RenameAsync(project, " Work ", default);

        var renamed = await _folders.GetByIdAsync(project.Id, default);
        Assert.Equal(("Work", "Work"), (renamed!.ImapFullName, renamed.DisplayName));
        Assert.Equal("Work/Old", (await _folders.GetByIdAsync(inner.Id, default))!.ImapFullName);
        Assert.Equal("Project2", (await _folders.GetByIdAsync(similar.Id, default))!.ImapFullName);
        await _sync.SyncFolderAsync(project.Id, SyncDepth.RecentOnly, default);
        Assert.Equal("p", Assert.Single(await _messages.GetPageAsync(project.Id, 0, 10, default)).MessageId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NewFolderManager().RenameAsync(_inbox, "x", default));
    }

    [Fact]
    public async Task ADeletedFolder_LeavesItsMessagesInTheTrash()
    {
        var project = await AddFolderAsync("Project", MailFolderSpecialUse.None);
        _server.Add("Project", "p");
        await _sync.SyncFolderAsync(project.Id, SyncDepth.RecentOnly, default);
        // Taken out just before, which the server is yet to hear about.
        await _messages.MoveAsync((await _messages.GetPageAsync(_inbox.Id, 0, 1, default))[0].Id, project.Id, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => NewFolderManager().DeleteAsync(_trash, default));
        await NewFolderManager().DeleteAsync(project, default);
        await _sync.SyncFolderAsync(_trash.Id, SyncDepth.RecentOnly, default);

        Assert.Null(await _folders.GetByIdAsync(project.Id, default));
        Assert.Contains("p", (await _messages.GetPageAsync(_trash.Id, 0, 10, default)).Select(m => m.MessageId));
    }

    [Fact]
    public async Task FoldersGoneFromTheServer_AreForgotten_ButNoMessageWithThem()
    {
        var gone = await AddFolderAsync("Gone", MailFolderSpecialUse.None);
        _server.Add("Unlisted", "u");
        var unlisted = await AddFolderAsync("Unlisted", MailFolderSpecialUse.None);
        var today = new MailFolder { Id = Guid.NewGuid(), AccountId = _account.Id, DisplayName = "t", SpecialUse = MailFolderSpecialUse.Today };
        await _folders.SaveAsync(today, default);
        var rules = new MailRuleRepository(_db);
        foreach (var target in new[] { gone, _archive })
            await rules.SaveAsync(new MailRule { Id = Guid.NewGuid(), AccountId = _account.Id, SubjectContains = "x", TargetFolderId = target.Id }, default);
        var moved = await LocalAsync("target");
        await _messages.MoveAsync(moved.Id, gone.Id, default); // the server doesn't know yet

        var forgotten = await NewFolderManager().ForgetMissingAsync(_server.CreateClient(), _account.Id, [_inbox, _archive, _trash], default);

        Assert.Equal(gone.Id, Assert.Single(forgotten).Id);
        Assert.Null(await _folders.GetByIdAsync(gone.Id, default));
        Assert.NotNull(await _folders.GetByIdAsync(unlisted.Id, default));
        Assert.NotNull(await _folders.GetByIdAsync(today.Id, default));
        Assert.Equal(_archive.Id, Assert.Single(await rules.GetByAccountAsync(_account.Id, default)).TargetFolderId);
        var message = await LocalAsync("target");
        Assert.Equal((moved.Id, _inbox.Id, _inbox.Id), (message.Id, message.FolderId, message.ServerFolderId));
    }

    [Fact]
    public async Task Rules_LookAtTheText_AndMarkMessages()
    {
        var rules = new MailRuleRepository(_db);
        var settings = new SettingsRepository(_db);
        var search = new MailClient.Data.Search.FtsSearchIndex(_db);
        var engine = new MailClient.Mail.Rules.MailRuleEngine(rules, _messages, _folders, _sync, _outbox, _processor,
            new MailClient.ViewModels.Search.BodyDownloader(
                _messages, _folders, new AccountRepository(_db), Stub.Of<ICredentialStore>((_, _) => "p"), settings,
                Stub.Of<IMailSyncService>((_, _) => null), _server.CreateClient, new AppDataPaths(_root),
                new MailClient.ViewModels.Search.BodyIndexer(_messages, search)));
        async Task AddAsync(int order, Action<MailRule> set)
        {
            var rule = new MailRule { Id = Guid.NewGuid(), AccountId = _account.Id, SortOrder = order };
            set(rule);
            await rules.SaveAsync(rule, default);
        }
        await AddAsync(2, r => (r.SubjectContains, r.TargetFolderId) = ("target", _trash.Id));
        await AddAsync(0, r => (r.BodyContains, r.TargetFolderId) = ("something else", _trash.Id));
        await AddAsync(1, r => (r.BodyContains, r.TargetFolderId, r.MarkRead, r.MarkFlagged) = ("BODY OF tar", _archive.Id, true, true));

        // Its text isn't here yet, so only the last rule would know it.
        var message = (await _messages.GetPageAsync(_inbox.Id, 0, 10, default)).Single();
        Assert.True(await engine.TryApplyAsync(message, default));
        await _processor.ProcessAsync(_account.Id, default);

        var stored = (await _messages.GetByIdAsync(message.Id, default))!;
        Assert.Equal((_archive.Id, true, true), (stored.FolderId, stored.IsRead, stored.IsFlagged));
        Assert.True(_server.Find("Archive", "target") is { Seen: true, Flagged: true });
        Assert.False(await engine.TryApplyAsync(stored, default)); // nothing left to do
        Assert.Equal(0, await engine.RunNowAsync(_account.Id, default));
    }

    private sealed class TextSource(Func<Task> beforeAnswer) : IMessageTextSource
    {
        public async Task<string?> GetTextAsync(MailMessage message, bool download, CancellationToken ct)
        {
            await beforeAnswer();
            return "text";
        }
    }

    [Fact]
    public async Task ARule_LeavesAloneWhatTheUserHasDealtWithMeanwhile_AndWhatIsNotIncoming()
    {
        var rules = new MailRuleRepository(_db);
        await rules.SaveAsync(new MailRule { Id = Guid.NewGuid(), AccountId = _account.Id, BodyContains = "text", TargetFolderId = _archive.Id }, default);
        var message = await LocalAsync("target");
        var engine = new MailClient.Mail.Rules.MailRuleEngine(rules, _messages, _folders, _sync, _outbox, _processor,
            new TextSource(() => _messages.MoveAsync(message.Id, _trash.Id, default)));

        Assert.False(await engine.TryApplyAsync(message, default));
        Assert.Equal(_trash.Id, (await _messages.GetByIdAsync(message.Id, default))!.FolderId);
        Assert.Equal(0, await engine.RunNowAsync(_account.Id, default)); // it is all in the trash and the archive
        Assert.Equal(2, (await _messages.GetPageAsync(_trash.Id, 0, 10, default)).Count);
    }

    [Fact]
    public async Task AMoveToAFolderThatIsGone_IsUndone()
    {
        var gone = await AddFolderAsync("Gone", MailFolderSpecialUse.None);
        await MoveAsync("target", gone);
        await SettleAsync();

        var message = await LocalAsync("target");
        Assert.Equal((_inbox.Id, _inbox.Id), (message.FolderId, message.ServerFolderId));
        Assert.Empty(await _outbox.GetPendingAsync(_account.Id, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderChangedDuringItsSync_StaysThatWay(bool isDeleted)
    {
        var project = await AddFolderAsync("Project", MailFolderSpecialUse.None);
        _server.Add("Project", "p");
        await AddFolderAsync("Work", MailFolderSpecialUse.None); // left over from one deleted elsewhere
        _server.HeadersFetched = () => isDeleted ? _folders.DeleteAsync(project.Id, default) : _folders.RenameAsync(project, "Work", '/', "Work", default);
        try
        {
            await _sync.SyncFolderAsync(project.Id, SyncDepth.RecentOnly, default);
        }
        catch when (isDeleted)
        {
            // There is nowhere to put the messages.
        }

        var known = (await _folders.GetByAccountAsync(_account.Id, default)).Where(f => f.ImapFullName is "Project" or "Work");
        Assert.Equal(isDeleted ? [] : [project.Id], known.Where(f => isDeleted ? f.Id == project.Id : true).Select(f => f.Id));
    }

    [Fact]
    public async Task HeadersLoadedLater_ChangeNothingElse()
    {
        var message = await LocalAsync("target");
        await _messages.SetFlaggedAsync(message.Id, true, default);
        await _messages.SetReplyHeadersAsync(message.Id, "r@x", "u", default);
        var stored = (await _messages.GetByIdAsync(message.Id, default))!;
        Assert.Equal((true, "r@x", "u"), (stored.IsFlagged, stored.ReplyTo, stored.Unsubscribe));

        await _messages.DeleteAsync(message.Id, default);
        await _messages.SetReplyHeadersAsync(message.Id, "r@x", "u", default);
        Assert.Null(await _messages.GetByIdAsync(message.Id, default));
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActionsAfterAMove_ReachTheMovedMessage(bool serverReportsNewUid)
    {
        _server.ReportsNewUid = serverReportsNewUid;

        await MoveAsync("target", _archive);
        await SettleAsync();
        await _actions.ToggleFlagAsync(await LocalAsync("target"), default);
        await SettleAsync();
        Assert.True(_server.Find("Archive", "target").Flagged);

        await MoveAsync("target", _trash);
        await SettleAsync();
        Assert.Equal(["other-archive"], _server.Ids("Archive"));
        Assert.Equal(["other-trash", "target"], _server.Ids("Trash"));
        Assert.False(_server.Find("Archive", "other-archive").Flagged);
    }

    [Fact]
    public async Task ActionsQueuedOffline_ReachTheMovedMessage()
    {
        _server.Online = false;
        await MoveAsync("target", _archive);
        await _actions.ToggleFlagAsync(await LocalAsync("target"), default);
        await MoveAsync("target", _trash);
        await SettleAsync();
        Assert.Equal(["target"], _server.Ids("INBOX"));

        _server.Online = true;
        await SettleAsync();
        Assert.Empty(_server.Ids("INBOX"));
        Assert.Equal(["other-archive"], _server.Ids("Archive"));
        Assert.True(_server.Find("Trash", "target").Flagged);
        Assert.False(_server.Find("Trash", "other-trash").Flagged);
    }

    [Fact]
    public async Task UndoingAMove_WorksBeforeAndAfterItReachedTheServer()
    {
        foreach (var isOnline in new[] { true, false })
        {
            _server.Online = isOnline;
            await MoveAsync("target", _trash);
            await SettleAsync();
            Assert.Null(await _actions.MoveBackAsync((await LocalAsync("target")).Id, _inbox.Id, default));
            _server.Online = true;
            await SettleAsync();
            Assert.Equal(["target"], _server.Ids("INBOX"));
            Assert.Equal(["other-trash"], _server.Ids("Trash"));
            Assert.Equal(["target"], await LocalIdsAsync(_inbox));
        }
    }

    private MailClient.ViewModels.Search.BodyDownloader NewDownloader() => new(
        _messages, _folders, new AccountRepository(_db), Stub.Of<ICredentialStore>((_, _) => "p"), new SettingsRepository(_db), _sync,
        _server.CreateClient, new AppDataPaths(_root), new MailClient.ViewModels.Search.BodyIndexer(_messages, _search))
        { Pause = TimeSpan.Zero };

    private MailClient.Data.Search.FtsSearchIndex _search => new(_db);

    private async Task<IEnumerable<string?>> FindAsync(string term) =>
        (await _search.SearchAsync(term, null, 50, default)).Select(r => r.Message.MessageId).Order();

    [Fact]
    public async Task UnopenedMessages_BecomeSearchable_ExceptTrash_AndStayUnread()
    {
        var opened = await LocalAsync("target"); // on screen since before
        await NewDownloader().RunAsync(_account.Id, default);
        Assert.Equal(["other-archive", "target"], await FindAsync("body"));
        Assert.False((await LocalAsync("target")).IsRead);
        Assert.Equal("body of target", (await LocalAsync("target")).Snippet);
        Assert.False((await LocalAsync("other-trash")).IsBodyDownloaded);

        // Saving what was loaded earlier doesn't lose it, and opening it doesn't fetch it again.
        await _messages.SaveAsync(opened, default);
        Assert.True((await LocalAsync("target")).IsBodyDownloaded);
        _server.Online = false;
        await _readingPane.LoadAsync(opened);
        Assert.Equal("body of target", _readingPane.PlainTextBody);
    }

    [Fact]
    public async Task TheBackgroundDownload_CanBeTurnedOff_AndPausesOnMeteredConnections()
    {
        var downloader = NewDownloader();
        downloader.IsMetered = () => true;
        await downloader.RunAsync(_account.Id, default);
        downloader.IsMetered = () => false;
        await new SettingsRepository(_db).SetDownloadBodiesEnabledAsync(false, default);
        await downloader.RunAsync(_account.Id, default);
        Assert.Empty(await FindAsync("body"));

        await new SettingsRepository(_db).SetDownloadBodiesEnabledAsync(true, default);
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default); // starts it by itself
        await WaitUntilAsync(() => FindAsync("body").Result.Count() == 2);
    }

    [Fact]
    public async Task OneUnreadableMessage_DoesNotKeepTheOthersFromBeingLoaded_ButABadConnectionEndsTheRun()
    {
        for (var i = 0; i < 6; i++)
            _server.Add("INBOX", $"m{i}");
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        var tried = 0;
        _server.TextFetched = _ => { tried++; return new IOException(); };
        var downloader = NewDownloader();
        await downloader.RunAsync(_account.Id, default);
        Assert.Equal(3, tried);

        _server.TextFetched = uid => uid == 3 ? new IOException() : null; // m1
        await downloader.RunAsync(_account.Id, default);
        Assert.Equal(["m0", "m2", "m3", "m4", "m5", "other-archive", "target"], await FindAsync("body"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletingForGood_HidesAtOnce_AndTakesOnlyThatMessage(bool isMoveKnown)
    {
        _server.Online = isMoveKnown;
        await MoveAsync("target", _trash);
        await SettleAsync();
        _server.Online = false;
        await _actions.DeletePermanentlyAsync(await LocalAsync("target"), default);
        await SettleAsync();
        Assert.Equal(["other-trash"], await LocalIdsAsync(_trash));
        Assert.Equal((1, 1), await _messages.GetFolderCountsAsync(_trash.Id, default));

        // A sync in between must not bring it back.
        _server.Online = true;
        await _sync.SyncFolderAsync(_trash.Id, SyncDepth.RecentOnly, default);
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        Assert.Equal(["other-trash"], await LocalIdsAsync(_trash));
        Assert.Empty(await LocalIdsAsync(_inbox));

        await SettleAsync();
        Assert.Equal(["other-trash"], _server.Ids("Trash"));
        Assert.Empty(_server.Ids("INBOX"));
        Assert.Equal(["other-archive"], _server.Ids("Archive"));
        Assert.Empty(await _outbox.GetPendingAsync(_account.Id, default));
    }

    [Fact]
    public async Task EmptyingTheTrash_TakesWhatWasNeverLoaded_ButNotWhatWasTakenOut()
    {
        await MoveAsync("target", _trash);
        await SettleAsync();
        _server.Add("Trash", "never-loaded");
        _server.Online = false;
        await MoveAsync("target", _inbox); // rescued, which the server doesn't know yet
        await SettleAsync();
        _server.Online = true;

        await _sync.EmptyFolderAsync(_trash.Id, default);
        Assert.Equal(["target"], _server.Ids("Trash"));
        await SettleAsync();
        Assert.Empty(_server.Ids("Trash"));
        Assert.Equal(["target"], _server.Ids("INBOX"));
        Assert.Equal(["target"], await LocalIdsAsync(_inbox));
        Assert.Empty(await LocalIdsAsync(_trash));
        Assert.Equal((0, 0), await _messages.GetFolderCountsAsync(_trash.Id, default));
    }

    [Fact]
    public async Task EmptyingTheTrash_ChangesNothing_IfTheServerCannotBeReached()
    {
        _server.Online = false;
        await Assert.ThrowsAnyAsync<Exception>(() => _sync.EmptyFolderAsync(_trash.Id, default));
        _server.Online = true;
        _server.ListsUids = false;
        await Assert.ThrowsAnyAsync<Exception>(() => _sync.EmptyFolderAsync(_trash.Id, default));
        Assert.Equal(["other-trash"], _server.Ids("Trash"));
        Assert.Equal(["other-trash"], await LocalIdsAsync(_trash));
    }

    [Fact]
    public async Task Syncing_NeitherDuplicatesNorMovesBackAMovedMessage()
    {
        var arrived = new List<string?>();
        _sync.MessageArrived += (_, e) => arrived.Add(e.Message.MessageId);

        _server.Online = false;
        await MoveAsync("target", _archive);
        await SettleAsync();
        _server.Online = true;
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default); // still there for the server
        Assert.Equal(_archive.Id, (await LocalAsync("target")).FolderId);

        await SettleAsync();
        await _sync.SyncFolderAsync(_archive.Id, SyncDepth.RecentOnly, default);
        Assert.Equal(_archive.Id, (await LocalAsync("target")).FolderId); // LocalAsync requires exactly one
        Assert.Equal(_archive.Id, (await LocalAsync("other-archive")).FolderId);
        Assert.Empty(arrived);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpeningAMovedMessage_ShowsItsOwnBody(bool moveReachedTheServer)
    {
        _server.Online = moveReachedTheServer;
        await MoveAsync("target", _archive);
        await SettleAsync();
        _server.Online = true;

        await _readingPane.LoadAsync(await LocalAsync("target"));

        Assert.Null(_readingPane.ErrorMessage);
        Assert.Equal("body of target", _readingPane.PlainTextBody);
    }

    // Databases written by earlier versions contain moved messages with their old UID.
    [Fact]
    public async Task AWrongUidFromAnEarlierVersion_IsCorrectedBeforeActing()
    {
        _server.Move("INBOX", "target", "Archive");
        await ExecuteAsync($"DELETE FROM messages WHERE message_id = 'other-archive'; UPDATE messages SET folder_id = '{_archive.Id}' WHERE message_id = 'target'");

        await _actions.ToggleFlagAsync(await LocalAsync("target"), default);
        await SettleAsync();

        Assert.False(_server.Find("Archive", "other-archive").Flagged);
        Assert.True(_server.Find("Archive", "target").Flagged);
    }

    [Fact]
    public async Task AWrongUidFromAnEarlierVersion_IsCorrectedBySyncing()
    {
        _server.Move("INBOX", "target", "Archive");
        await ExecuteAsync($"DELETE FROM messages WHERE message_id = 'other-archive'; UPDATE messages SET folder_id = '{_archive.Id}' WHERE message_id = 'target'");
        var before = await LocalAsync("target");

        await _sync.SyncFolderAsync(_archive.Id, SyncDepth.RecentOnly, default);

        var after = await LocalAsync("target");
        Assert.Equal((before.Id, 2u), (after.Id, after.Uid));
        Assert.NotEqual(before.Id, (await LocalAsync("other-archive")).Id); // must not inherit its body
    }

    // The reading pane saves the instance it opened, which may predate the move.
    [Fact]
    public async Task SavingAnOutdatedInstance_DoesNotUndoTheMove()
    {
        var outdated = await LocalAsync("target");
        await MoveAsync("target", _archive);
        await SettleAsync();
        var moved = await LocalAsync("target");

        outdated.Snippet = "preview";
        await _messages.SaveAsync(outdated, default);

        var saved = await LocalAsync("target");
        Assert.Equal((moved.FolderId, moved.Uid, "preview"), (saved.FolderId, saved.Uid, saved.Snippet));
    }

    // ---- Changes made on another device ----

    [Fact]
    public async Task AMessageDeletedElsewhere_Disappears_WithItsCachedBody()
    {
        await _readingPane.LoadAsync(await LocalAsync("target"));
        var bodyPath = (await LocalAsync("target")).BodyTextPath!;
        Assert.True(File.Exists(bodyPath));
        await SettleAsync();

        _server.Remove("INBOX", "target");
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);

        Assert.Empty(await LocalIdsAsync(_inbox));
        Assert.False(File.Exists(bodyPath));
        Assert.Equal(["other-archive"], await LocalIdsAsync(_archive));
        Assert.Equal(0, (await _folders.GetByIdAsync(_inbox.Id, default))!.TotalCount);
    }

    [Fact]
    public async Task OpeningAFolder_ShowsWhatChangedElsewhere_WithoutAnnouncingItAsNewMail()
    {
        var arrived = 0;
        _sync.MessageArrived += (_, _) => arrived++;
        var list = new MessageListViewModel(
            _messages, _folders, _sync, new ImmediateDispatcher(), _actions, Stub.Of<ISenderLogoService>((method, _) =>
                method.ReturnType == typeof(bool) ? true : Task.FromResult<string?>(null)), new UndoViewModel(), new SettingsRepository(_db));

        _server.Move("INBOX", "target", "Archive");
        _server.Remove("Archive", "other-archive");
        await list.LoadAsync((await _folders.GetByIdAsync(_archive.Id, default))!);

        await WaitUntilAsync(() => list.Messages.Select(m => m.MessageId).SequenceEqual(["target"]));
        Assert.Equal(0, arrived);
    }

    [Fact]
    public async Task AMoveWaitingToBeSent_IsNotMistakenForADeletion()
    {
        _server.Online = false;
        await MoveAsync("target", _archive);
        await SettleAsync();
        _server.Online = true;

        await _sync.SyncFolderAsync(_archive.Id, SyncDepth.RecentOnly, default);
        Assert.Equal(["other-archive", "target"], await LocalIdsAsync(_archive));
    }

    [Fact]
    public async Task AMoveOfAMessageDeletedElsewhere_IsDropped()
    {
        _server.Online = false;
        await MoveAsync("target", _archive);
        await SettleAsync();
        _server.Remove("INBOX", "target");
        _server.Online = true;

        await SettleAsync();
        Assert.Equal(["other-archive"], await LocalIdsAsync(_archive));
        Assert.Empty(await _outbox.GetPendingAsync(_account.Id, default));
    }

    [Fact]
    public async Task ReadOrFlaggedHereButNotYetOnTheServer_IsNotResetBySyncing()
    {
        _server.Online = false;
        await _actions.SetReadAsync(await LocalAsync("target"), true, default);
        await SettleAsync();
        _server.Online = true;
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        Assert.True((await LocalAsync("target")).IsRead);
        await SettleAsync();

        // Flagged, and even delivered, after the sync has read the old state from the server.
        _server.HeadersFetched = async () =>
        {
            await _actions.ToggleFlagAsync(await LocalAsync("target"), default);
            await SettleAsync();
        };
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        Assert.True((await LocalAsync("target")).IsFlagged);

        // Changes from elsewhere still come through.
        _server.HeadersFetched = null;
        _server.Find("INBOX", "target").Flagged = false;
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        Assert.False((await LocalAsync("target")).IsFlagged);
    }

    // "target" is the oldest message in the inbox, too far back for its header to be fetched again.
    private async Task PushTargetOutOfTheRecentHeadersAsync()
    {
        for (var i = 0; i < 60; i++)
            _server.Add("INBOX", $"newer-{i}", seen: true);
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
    }

    [Fact]
    public async Task ReadAndFlaggedElsewhere_ShowsOnOlderMessagesToo_BothWays()
    {
        await PushTargetOutOfTheRecentHeadersAsync();
        var entry = _server.Find("INBOX", "target");

        foreach (var on in new[] { true, false })
        {
            (entry.Seen, entry.Flagged) = (on, on);
            await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);

            var local = await LocalAsync("target");
            Assert.Equal((on, on), (local.IsRead, local.IsFlagged));
            Assert.Equal(on ? 0 : 1, (await _folders.GetByIdAsync(_inbox.Id, default))!.UnreadCount);
        }
    }

    [Fact]
    public async Task OlderMessageChangedHere_IsNotResetBySyncing()
    {
        await PushTargetOutOfTheRecentHeadersAsync();

        // Still queued.
        _server.Online = false;
        await _actions.SetReadAsync(await LocalAsync("target"), true, default);
        await SettleAsync();
        _server.Online = true;
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        Assert.True((await LocalAsync("target")).IsRead);
        await SettleAsync();

        // Changed and delivered after the sync has read the old state from the server.
        _server.StatesListed = async () =>
        {
            await _actions.ToggleFlagAsync(await LocalAsync("target"), default);
            await SettleAsync();
        };
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        Assert.True((await LocalAsync("target")).IsFlagged);
    }

    [Fact]
    public async Task AnIncompleteAnswer_ChangesNoStates()
    {
        await PushTargetOutOfTheRecentHeadersAsync();
        _server.ListsUids = false;
        _server.Find("INBOX", "target").Flagged = true;
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        Assert.False((await LocalAsync("target")).IsFlagged);
    }

    // Marking a message read must not undo a flag set elsewhere that this PC hasn't heard of yet.
    [Fact]
    public async Task ChangingOneState_LeavesTheOtherAloneOnTheServer()
    {
        _server.Find("INBOX", "target").Flagged = true;
        await _actions.SetReadAsync(await LocalAsync("target"), true, default);
        await SettleAsync();

        var entry = _server.Find("INBOX", "target");
        Assert.Equal((true, true), (entry.Seen, entry.Flagged));
    }

    // An outdated UID may meanwhile belong to another message, far too old to be fetched again.
    [Fact]
    public async Task OutdatedUidOfAnEarlierVersion_IsCorrected_AndTheWrongBodyForgotten()
    {
        await PushTargetOutOfTheRecentHeadersAsync();
        await _readingPane.LoadAsync(await LocalAsync("target"));
        await SettleAsync();
        var target = await LocalAsync("target");
        await ExecuteAsync("UPDATE messages SET uid = 1000 WHERE message_id = 'newer-0'");
        await ExecuteAsync("UPDATE messages SET uid = 2 WHERE message_id = 'target'");
        await ExecuteAsync("UPDATE messages SET uid = 1 WHERE message_id = 'newer-0'");
        await ExecuteAsync($"UPDATE folders SET uid_validity = 0 WHERE id = '{_inbox.Id}'"); // what the upgrade does

        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);

        var corrected = await LocalAsync("target");
        Assert.Equal((target.Id, 1u, false), (corrected.Id, corrected.Uid, corrected.IsBodyDownloaded));
        Assert.Equal(2u, (await LocalAsync("newer-0")).Uid);
        Assert.Equal(61, (await LocalIdsAsync(_inbox)).Count());
    }

    // The server has renumbered the folder: every UID known here is void.
    [Fact]
    public async Task NewUidValidity_RematchesTheMessages_WithoutAnnouncingThemAgain()
    {
        await PushTargetOutOfTheRecentHeadersAsync();
        await _readingPane.LoadAsync(await LocalAsync("target"));
        await SettleAsync();
        var target = await LocalAsync("target");
        var arrived = new List<string?>();
        _sync.MessageArrived += (_, e) => arrived.Add(e.Message.MessageId);

        _server.Remove("INBOX", "newer-5");
        _server.Renumber("INBOX");
        _server.Add("INBOX", "brand-new");
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);

        var after = await LocalAsync("target");
        Assert.Equal((target.Id, _server.Find("INBOX", "target").Uid, true), (after.Id, after.Uid, after.IsBodyDownloaded));
        Assert.Equal(_server.Ids("INBOX"), await LocalIdsAsync(_inbox));
        foreach (var id in _server.Ids("INBOX"))
            Assert.Equal(_server.Find("INBOX", id).Uid, (await LocalAsync(id)).Uid);
        Assert.Equal(["brand-new"], arrived);
    }

    [Fact]
    public async Task ReturningToTheWindow_CatchesUpWithTheFolderShown()
    {
        var list = new MessageListViewModel(
            _messages, _folders, _sync, new ImmediateDispatcher(), _actions, Stub.Of<ISenderLogoService>((method, _) =>
                method.ReturnType == typeof(bool) ? true : Task.FromResult<string?>(null)), new UndoViewModel(), new SettingsRepository(_db));
        await list.LoadAsync((await _folders.GetByIdAsync(_archive.Id, default))!);
        await WaitUntilAsync(() => list.Messages.Count == 1);
        _server.Find("Archive", "other-archive").Seen = true;

        await list.CatchUpIfOlderThanAsync(TimeSpan.FromHours(1));
        Assert.False(list.Messages[0].IsRead);
        await list.CatchUpIfOlderThanAsync(TimeSpan.Zero);
        await WaitUntilAsync(() => list.Messages[0].IsRead);
    }

    // SEARCH and EXISTS disagreeing means the list can't be trusted to be complete.
    [Fact]
    public async Task AnIncompleteAnswer_DeletesNothing()
    {
        _server.ListsUids = false;
        _server.Remove("INBOX", "target");
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        Assert.Equal(["target"], await LocalIdsAsync(_inbox));
    }

    [Fact]
    public async Task MoreNewMailThanOneSyncFetches_LeavesNoGap()
    {
        for (var i = 0; i < 120; i++)
            _server.Add("INBOX", $"new-{i}");
        await _sync.SyncFolderAsync(_inbox.Id, SyncDepth.RecentOnly, default);
        Assert.Equal(121, (await LocalIdsAsync(_inbox)).Count());
    }

    // What earlier versions left behind: the moved message under its old UID, next to the copy
    // that a later sync added, or without one if that is too far back to have been fetched.
    [Fact]
    public async Task LeftoversOfEarlierVersions_AreCleanedUp()
    {
        var target = await LocalAsync("target");
        _server.Move("INBOX", "target", "Archive");
        for (var i = 0; i < 60; i++)
            _server.Add("Archive", $"newer-{i}");
        await ExecuteAsync($"UPDATE messages SET folder_id = '{_archive.Id}', uid = 900, snippet = 'kept' WHERE message_id = 'target'");
        await ExecuteAsync($"""
            INSERT INTO messages (id, account_id, folder_id, uid, message_id, subject, from_display, from_address, to_recipients, date)
            SELECT '{Guid.NewGuid()}', account_id, folder_id, 901, message_id, '', '', '', '', date FROM messages WHERE message_id = 'other-archive'
            """);

        await _sync.SyncFolderAsync(_archive.Id, SyncDepth.RecentOnly, default);

        Assert.Equal(62, (await LocalIdsAsync(_archive)).Count());
        var found = await LocalAsync("target");
        Assert.Equal((target.Id, 2u), (found.Id, found.Uid));
        await LocalAsync("other-archive"); // exactly one
    }

    private async Task<IEnumerable<string?>> LocalIdsAsync(MailFolder folder) =>
        (await _messages.GetPageAsync(folder.Id, 0, 1000, default)).Select(m => m.MessageId).Order();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition());
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public void Post(Action action) => action();
    }

    private async Task MoveAsync(string messageId, MailFolder target) =>
        Assert.Null(await _actions.MoveToFolderAsync(await LocalAsync(messageId), target, default));

    // Waits for the run each action starts by itself, then does one more.
    private Task SettleAsync() => _processor.ProcessAsync(_account.Id, default);

    private async Task<MailMessage> LocalAsync(string messageId) =>
        Assert.Single(await _messages.GetByAccountAsync(_account.Id, default), m => m.MessageId == messageId);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = _db.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<MailFolder> AddFolderAsync(string name, MailFolderSpecialUse use)
    {
        var folder = new MailFolder { Id = Guid.NewGuid(), AccountId = _account.Id, ImapFullName = name, DisplayName = name, SpecialUse = use };
        await _folders.SaveAsync(folder, default);
        return folder;
    }

    private sealed class FakeServer
    {
        public sealed record Entry(uint Uid, string MessageId)
        {
            public bool Seen { get; set; }
            public bool Flagged { get; set; }
        }

        private readonly Dictionary<string, List<Entry>> _folders = [];
        private readonly Dictionary<string, uint> _nextUid = [];

        public Func<Task>? HeadersFetched { get; set; }
        public uint UidValidity { get; private set; } = 1;
        public Func<Task>? StatesListed { get; set; }
        public Func<uint, Exception?>? TextFetched { get; set; }
        public bool ListsUids { get; set; } = true;
        public Guid AccountId { get; set; }
        public bool Online { get; set; } = true;
        public bool ReportsNewUid { get; set; } = true; // i.e. supports UIDPLUS

        public uint Add(string folder, string messageId, bool seen = false, bool flagged = false)
        {
            var uid = _nextUid[folder] = _nextUid.GetValueOrDefault(folder) + 1;
            if (!_folders.TryGetValue(folder, out var entries))
                _folders[folder] = entries = [];
            entries.Add(new Entry(uid, messageId) { Seen = seen, Flagged = flagged });
            return uid;
        }

        public Entry Find(string folder, string messageId) => _folders[folder].Single(e => e.MessageId == messageId);
        public IEnumerable<string> Ids(string folder) => _folders[folder].Select(e => e.MessageId).Order();

        public void Remove(string folder, string messageId) => _folders[folder].Remove(Find(folder, messageId));

        // Hands out new UIDs in reverse order, so that they overlap with the old ones.
        public void Renumber(string folder)
        {
            UidValidity++;
            _folders[folder] = _folders[folder].AsEnumerable().Reverse().Select((e, i) => e with { Uid = (uint)i + 1 }).ToList();
            _nextUid[folder] = (uint)_folders[folder].Count;
        }

        public uint Move(string from, string messageId, string to)
        {
            var entry = Find(from, messageId);
            _folders[from].Remove(entry);
            return Add(to, messageId, entry.Seen, entry.Flagged);
        }

        public IImapAccountClient CreateClient() => Stub.Of<IImapAccountClient>((method, args) =>
        {
            Entry? ByUid(uint uid) => _folders[(string)args[0]!].SingleOrDefault(e => e.Uid == uid);
            switch (method.Name)
            {
                case "ConnectAsync":
                    return Online ? Task.CompletedTask : Task.FromException(new IOException("offline"));
                case "SelectFolderAsync":
                    return Task.FromResult((UidValidity, _nextUid[(string)args[0]!] + 1));
                case "FetchHeadersAsync":
                    return AfterHookAsync(
                        _folders[(string)args[0]!].Where(e => e.Uid >= (uint)args[1]! && e.Uid <= ((uint?)args[2] ?? uint.MaxValue))
                            .OrderByDescending(e => e.Uid).Take((int)args[3]!).Select(ToHeader).ToList());
                case "FetchHeadersByUidAsync":
                    var requested = (IReadOnlyCollection<uint>)args[1]!;
                    return Task.FromResult<IReadOnlyList<MailMessage>>(
                        _folders[(string)args[0]!].Where(e => requested.Contains(e.Uid)).Select(ToHeader).ToList());
                case "ListMessageIdsAsync":
                    return Task.FromResult<IReadOnlyDictionary<uint, string?>?>(
                        _folders[(string)args[0]!].ToDictionary(e => e.Uid, e => (string?)e.MessageId));
                case "ListStatesAsync":
                    return ListStatesAsync((string)args[0]!);
                case "FetchBodyAsync":
                    return ByUid((uint)args[1]!) is { } opened
                        ? Task.FromResult(new MessageBody($"body of {opened.MessageId}", null, new Dictionary<string, byte[]>()))
                        : Task.FromException<MessageBody>(new InvalidOperationException("no such message"));
                case "FetchTextAsync":
                    if (TextFetched?.Invoke((uint)args[1]!) is { } failure)
                        return Task.FromException<MessageBody>(failure);
                    goto case "FetchBodyAsync";
                case "FetchAttachmentListAsync":
                    return Task.FromResult<IReadOnlyList<MailAttachment>>([]);
                case "FindUidAsync":
                    var wanted = (MailMessage)args[1]!;
                    return Task.FromResult(
                        (ByUid(wanted.Uid) is { } same && same.MessageId == wanted.MessageId ? same
                            : _folders[(string)args[0]!].LastOrDefault(e => e.MessageId == wanted.MessageId))?.Uid);
                case "FolderExistsAsync":
                    return Task.FromResult(_folders.ContainsKey((string)args[0]!));
                case "RenameFolderAsync":
                    _folders[(string)args[1]!] = _folders[(string)args[0]!];
                    _nextUid[(string)args[1]!] = _nextUid[(string)args[0]!];
                    return Task.FromResult(((string)args[1]!, '/'));
                case "DeleteFolderAsync":
                    foreach (var entry in _folders[(string)args[0]!].ToList())
                        Move((string)args[0]!, entry.MessageId, (string)args[1]!);
                    _folders.Remove((string)args[0]!);
                    return Task.CompletedTask;
                case "SetFlagsAsync":
                    if (ByUid((uint)args[1]!) is { } changed)
                        (changed.Seen, changed.Flagged) = ((bool?)args[2] ?? changed.Seen, (bool?)args[3] ?? changed.Flagged);
                    return Task.CompletedTask;
                case "DeleteAsync":
                    _folders[(string)args[0]!].RemoveAll(e => ((IReadOnlyCollection<uint>)args[1]!).Contains(e.Uid));
                    return Task.CompletedTask;
                case "MoveAsync" when !_folders.ContainsKey((string)args[2]!):
                    return Task.FromException<uint?>(new MailKit.FolderNotFoundException((string)args[2]!));
                case "MoveAsync":
                    // Like a real server, silently does nothing for a UID that doesn't exist.
                    uint? newUid = ByUid((uint)args[1]!) is { } moved
                        ? Move((string)args[0]!, moved.MessageId, (string)args[2]!) : null;
                    return method.ReturnType == typeof(Task) ? Task.CompletedTask : Task.FromResult(ReportsNewUid ? newUid : null);
                default:
                    return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
            }
        });

        private async Task<IReadOnlyDictionary<uint, ServerMessageState>?> ListStatesAsync(string folder)
        {
            var states = ListsUids ? _folders[folder].ToDictionary(e => e.Uid, e => new ServerMessageState(e.Seen, e.Flagged)) : null;
            if (StatesListed is not null)
                await StatesListed();
            return states;
        }

        private async Task<IReadOnlyList<MailMessage>> AfterHookAsync(IReadOnlyList<MailMessage> headers)
        {
            if (HeadersFetched is not null)
                await HeadersFetched();
            return headers;
        }

        private MailMessage ToHeader(Entry entry) => new()
        {
            Id = Guid.NewGuid(), AccountId = AccountId, FolderId = Guid.Empty, Uid = entry.Uid, MessageId = entry.MessageId,
            Subject = entry.MessageId, FromDisplay = "", FromAddress = "", ToRecipients = "", Date = DateTimeOffset.UtcNow,
            IsRead = entry.Seen, IsFlagged = entry.Flagged,
        };
    }

    public class Stub : DispatchProxy
    {
        private Func<MethodInfo, object?[], object?> _handler = null!;

        public static T Of<T>(Func<MethodInfo, object?[], object?> handler) where T : class
        {
            var proxy = Create<T, Stub>();
            ((Stub)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => _handler(method!, args ?? []);
    }
}
