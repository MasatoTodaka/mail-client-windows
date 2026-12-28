using MailClient.Core.Models;
using MailClient.Data.Repositories;
using MailClient.Data.Search;
using Xunit;

namespace MailClient.Data.Tests;

// Regression test for a real M4 bug: the messages_fts_au/messages_fts_ad triggers used FTS5's
// external-content-only 'delete' special command against a standalone FTS5 table, which threw
// "SQLite Error 1: 'SQL logic error'" on every message UPDATE or DELETE (see migration 0003).
public sealed class MessageRepositoryFtsTriggerTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mailclient-test-{Guid.NewGuid():N}.db");
    private MailDbContext _db = null!;
    private Guid _accountId;
    private Guid _folderId;

    public async Task InitializeAsync()
    {
        _db = new MailDbContext(_dbPath);
        await _db.MigrateAsync();

        _accountId = Guid.NewGuid();
        _folderId = Guid.NewGuid();

        await using var connection = _db.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO accounts (id, display_name, email_address, imap_host, imap_port, imap_security, imap_username, smtp_host, smtp_port, smtp_security, smtp_username)
            VALUES ($accountId, 'Test', 'test@example.com', 'imap.example.com', 993, 0, 'test', 'smtp.example.com', 465, 0, 'test');

            INSERT INTO folders (id, account_id, display_name, special_use)
            VALUES ($folderId, $accountId, 'Inbox', 1);
            """;
        command.Parameters.AddWithValue("$accountId", _accountId.ToString());
        command.Parameters.AddWithValue("$folderId", _folderId.ToString());
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task TheIndexedBody_SurvivesAMessageUpdate_AndIsAskedForOnce()
    {
        var messages = new MessageRepository(_db);
        var index = new FtsSearchIndex(_db);
        var message = NewMessage(Guid.NewGuid(), uid: 1, subject: "first");
        await messages.SaveAsync(message, default);
        Assert.Empty(await index.GetUnindexedBodiesAsync(default));

        message.IsBodyDownloaded = true;
        await messages.SaveAsync(message, default);
        Assert.Equal([message.Id], await index.GetUnindexedBodiesAsync(default));
        await index.IndexBodyAsync(message.Id, "本文の中の言葉", default);
        Assert.Empty(await index.GetUnindexedBodiesAsync(default));

        await using (var connection = _db.CreateConnection())
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE messages SET subject = 'second';";
            await command.ExecuteNonQueryAsync();
        }
        Assert.Single(await index.SearchAsync("中の言葉", null, 10, default));
        Assert.Single(await index.SearchAsync("second", null, 10, default));
        Assert.Empty(await index.SearchAsync("first", null, 10, default));

        await messages.DeleteAsync(message.Id, default);
        Assert.Empty(await index.SearchAsync("言葉", null, 10, default));
    }

    [Fact]
    public async Task AKnownReplyAddress_IsNotForgotten()
    {
        var messages = new MessageRepository(_db);
        var message = NewMessage(Guid.NewGuid(), uid: 1, subject: "list");
        await messages.SaveAsync(message, default);
        Assert.Null((await messages.GetByIdAsync(message.Id, default))!.ReplyTo);
        message.ReplyTo = "list@x";
        await messages.SaveAsync(message, default);
        message.ReplyTo = null; // an instance loaded earlier
        await messages.SaveAsync(message, default);
        Assert.Equal("list@x", (await messages.GetByIdAsync(message.Id, default))!.ReplyTo);
        Assert.Equal("list@x", (await new FtsSearchIndex(_db).SearchAsync("list", null, 1, default)).Single().Message.ReplyTo);
    }

    [Fact]
    public async Task Attachments_AreUnknownUntilSaved_AndSurviveAMessageUpdate()
    {
        var messages = new MessageRepository(_db);
        var attachments = new AttachmentRepository(_db);
        var message = NewMessage(Guid.NewGuid(), uid: 1, subject: "With a file");
        await messages.SaveAsync(message, default);
        Assert.Null(await attachments.GetAsync(message.Id, default));

        await attachments.SaveAsync(message.Id, [], default);
        Assert.Empty((await attachments.GetAsync(message.Id, default))!);

        MailAttachment File(string name) => new()
        {
            Id = Guid.NewGuid(), MessageId = message.Id, FileName = name,
            ContentType = "application/pdf", Size = 123, PartSpecifier = "2",
        };
        await attachments.SaveAsync(message.Id, [File("old.pdf")], default);
        await attachments.SaveAsync(message.Id, [File("b.pdf"), File("a.pdf")], default);
        await messages.SaveAsync(message, default); // what a re-sync does

        var saved = (await attachments.GetAsync(message.Id, default))!;
        Assert.Equal(["b.pdf", "a.pdf"], saved.Select(a => a.FileName));
        Assert.Equal((123, "2"), (saved[0].Size, saved[0].PartSpecifier));

        await messages.DeleteAsync(message.Id, default);
        Assert.Null(await attachments.GetAsync(message.Id, default));
    }

    [Fact]
    public async Task UpdatingAMessage_DoesNotThrow_AndFtsReflectsTheNewSubject()
    {
        var messageStore = new MessageRepository(_db);
        var messageId = Guid.NewGuid();

        await messageStore.SaveAsync(NewMessage(messageId, uid: 1, subject: "Original subject"), default);

        await messageStore.SaveAsync(NewMessage(messageId, uid: 1, subject: "Updated subject"), default);

        var index = new FtsSearchIndex(_db);
        var oldResults = await index.SearchAsync("Original", accountId: null, limit: 10, default);
        var newResults = await index.SearchAsync("Updated", accountId: null, limit: 10, default);
        Assert.Empty(oldResults);
        Assert.Single(newResults);
    }

    [Fact]
    public async Task DeletingAMessage_DoesNotThrow_AndRemovesItFromFts()
    {
        var messageStore = new MessageRepository(_db);
        var messageId = Guid.NewGuid();
        await messageStore.SaveAsync(NewMessage(messageId, uid: 1, subject: "Disappearing message"), default);

        await messageStore.DeleteAsync(messageId, default);

        var index = new FtsSearchIndex(_db);
        var results = await index.SearchAsync("Disappearing", accountId: null, limit: 10, default);
        Assert.Empty(results);
    }

    private MailMessage NewMessage(Guid id, uint uid, string subject) => new()
    {
        Id = id,
        AccountId = _accountId,
        FolderId = _folderId,
        Uid = uid,
        Subject = subject,
        FromDisplay = "Sender",
        FromAddress = "sender@example.com",
        ToRecipients = "me@example.com",
        Date = DateTimeOffset.UtcNow,
    };
}
