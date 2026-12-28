using MailClient.Core.Abstractions;
using MailClient.Data;
using MailClient.Data.Search;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MailClient.Data.Tests;

// M1 spike: prove FTS5 is available in this build (Microsoft.Data.Sqlite's bundled
// e_sqlite3 native lib) and that the migrations + triggers produce searchable rows.
public sealed class FtsSearchSpikeTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mailclient-test-{Guid.NewGuid():N}.db");
    private MailDbContext _db = null!;

    public async Task InitializeAsync()
    {
        _db = new MailDbContext(_dbPath);
        await _db.MigrateAsync();
    }

    public Task DisposeAsync()
    {
        // Microsoft.Data.Sqlite pools connections per connection string, so the native
        // file handle can outlive a disposed SqliteConnection until the pool is cleared.
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Migration_CreatesFts5VirtualTable_WithoutNoSuchModuleError()
    {
        await using var connection = _db.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM messages_fts;";

        var count = await command.ExecuteScalarAsync();

        Assert.Equal(0L, count);
    }

    [Fact]
    public async Task MatchSearch_FindsDummyMessage_ByPrefixOfSubjectWord()
    {
        var accountId = Guid.NewGuid();
        var folderId = Guid.NewGuid();
        await SeedAccountAndFolderAsync(accountId, folderId);
        await SeedMessageAsync(accountId, folderId, uid: 1, subject: "Quarterly budget review", from: "finance@example.com");
        await SeedMessageAsync(accountId, folderId, uid: 2, subject: "Team lunch on Friday", from: "hr@example.com");

        var index = new FtsSearchIndex(_db);
        var results = await index.SearchAsync("budg", filter: null, limit: 10, CancellationToken.None);

        var result = Assert.Single(results);
        Assert.Equal("Quarterly budget review", result.Message.Subject);
        Assert.Equal("Quarterly [budg]et review", result.Snippet);
    }

    [Fact]
    public async Task MatchSearch_ScopesToAccount_WhenAccountIdProvided()
    {
        var accountA = Guid.NewGuid();
        var accountB = Guid.NewGuid();
        var folderA = Guid.NewGuid();
        var folderB = Guid.NewGuid();
        await SeedAccountAndFolderAsync(accountA, folderA);
        await SeedAccountAndFolderAsync(accountB, folderB);
        await SeedMessageAsync(accountA, folderA, uid: 1, subject: "Invoice attached", from: "billing@example.com");
        await SeedMessageAsync(accountB, folderB, uid: 1, subject: "Invoice attached", from: "billing@example.com");

        var index = new FtsSearchIndex(_db);
        var results = await index.SearchAsync("invoice", filter: new SearchFilter { AccountId = accountA }, limit: 10, CancellationToken.None);

        var result = Assert.Single(results);
        Assert.Equal(accountA, result.Message.AccountId);
    }

    [Theory]
    [InlineData("会議")]
    [InlineData("会議資料")]
    [InlineData("資料を送付")]
    [InlineData("明")]
    [InlineData("明日 送付")]
    [InlineData("明日\u3000送付しま")]
    [InlineData("100%")]
    [InlineData("0%")]
    [InlineData("経理部")]
    [InlineData("田中太郎")]
    [InlineData("KEIRI")]
    public async Task Search_FindsAnyPartOfTheText(string query)
    {
        var (accountId, folderId) = (Guid.NewGuid(), Guid.NewGuid());
        await SeedAccountAndFolderAsync(accountId, folderId);
        await SeedMessageAsync(accountId, folderId, uid: 1, subject: "明日の会議資料を送付します", from: "keiri@example.com");
        await SeedMessageAsync(accountId, folderId, uid: 2, subject: "x_y 10", from: "other@example.com");
        var index = new FtsSearchIndex(_db);
        var id = (await index.SearchAsync("keiri", null, 10, default)).Single().Message.Id;
        await index.IndexBodyAsync(id, "経理部の田中太郎です。100%完了しました。", default);

        var result = Assert.Single(await index.SearchAsync(query, filter: null, limit: 10, CancellationToken.None));
        Assert.Equal(id, result.Message.Id);
        Assert.Contains("[", result.Snippet);
    }

    [Theory]
    [InlineData("議会")]
    [InlineData("明日 欠席")]
    [InlineData("_会")]
    [InlineData("\"")]
    [InlineData("\" OR \"")]
    [InlineData("\\")]
    public async Task Search_FindsNothingElse(string query)
    {
        var (accountId, folderId) = (Guid.NewGuid(), Guid.NewGuid());
        await SeedAccountAndFolderAsync(accountId, folderId);
        await SeedMessageAsync(accountId, folderId, uid: 1, subject: "明日の会議資料を送付します", from: "keiri@example.com");
        Assert.Empty(await new FtsSearchIndex(_db).SearchAsync(query, null, 10, default));
    }

    private async Task SeedAccountAndFolderAsync(Guid accountId, Guid folderId)
    {
        await using var connection = _db.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO accounts (id, display_name, email_address, imap_host, imap_port, imap_security, imap_username, smtp_host, smtp_port, smtp_security, smtp_username)
            VALUES ($accountId, 'Test Account', 'test@example.com', 'imap.example.com', 993, 0, 'test', 'smtp.example.com', 465, 0, 'test');

            INSERT INTO folders (id, account_id, display_name, special_use)
            VALUES ($folderId, $accountId, 'Inbox', 1);
            """;
        command.Parameters.AddWithValue("$accountId", accountId.ToString());
        command.Parameters.AddWithValue("$folderId", folderId.ToString());
        await command.ExecuteNonQueryAsync();
    }

    private async Task SeedMessageAsync(Guid accountId, Guid folderId, uint uid, string subject, string from)
    {
        await using var connection = _db.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO messages (id, account_id, folder_id, uid, subject, from_display, from_address, to_recipients, date)
            VALUES ($id, $accountId, $folderId, $uid, $subject, $from, $from, 'me@example.com', $date);
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("$accountId", accountId.ToString());
        command.Parameters.AddWithValue("$folderId", folderId.ToString());
        command.Parameters.AddWithValue("$uid", (long)uid);
        command.Parameters.AddWithValue("$subject", subject);
        command.Parameters.AddWithValue("$from", from);
        command.Parameters.AddWithValue("$date", DateTimeOffset.UtcNow.ToString("o"));
        await command.ExecuteNonQueryAsync();
    }
}
