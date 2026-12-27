using MailClient.Data.Repositories;
using Xunit;

namespace MailClient.Data.Tests;

public sealed class ServerLocationMigrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mailclient-test-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    // Before migration 9, only the queued action knew where a moved message really was.
    [Fact]
    public async Task AMoveQueuedBeforeTheUpgrade_KeepsItsServerLocation()
    {
        var db = new MailDbContext(_dbPath);
        string account = Guid.NewGuid().ToString(), inbox = Guid.NewGuid().ToString(), archive = Guid.NewGuid().ToString();
        Guid moved = Guid.NewGuid(), resynced = Guid.NewGuid(), movedAgain = Guid.NewGuid(), plain = Guid.NewGuid();

        await using (var connection = db.CreateConnection())
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();

            var assembly = typeof(MailDbContext).Assembly;
            foreach (var name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).Order(StringComparer.Ordinal).Take(8))
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
                command.CommandText = await reader.ReadToEndAsync();
                await command.ExecuteNonQueryAsync();
            }

            string Message(Guid id, string folder, int uid) => $"""
                INSERT INTO messages (id, account_id, folder_id, uid, subject, from_display, from_address, to_recipients, date)
                VALUES ('{id}', '{account}', '{folder}', {uid}, '', '', '', '', '2026-01-01T00:00:00Z');
                """;
            string Move(Guid id, string from, int uid) => $$"""
                INSERT INTO outbox_actions (id, account_id, type, message_id, payload_json, created_at)
                VALUES ('{{Guid.NewGuid()}}', '{{account}}', 4, '{{id}}', '{"FolderId":"{{from}}","Uid":{{uid}}}', '2026-01-01');
                """;
            command.CommandText = $"""
                PRAGMA user_version = 8;
                INSERT INTO accounts (id, display_name, email_address, imap_host, imap_port, imap_security, imap_username, smtp_host, smtp_port, smtp_security, smtp_username)
                VALUES ('{account}', '', '', '', 1, 0, '', '', 1, 0, '');
                INSERT INTO folders (id, account_id, display_name) VALUES ('{inbox}', '{account}', ''), ('{archive}', '{account}', '');
                """
                + Message(moved, archive, 5) + Move(moved, inbox, 5)
                + Message(movedAgain, archive, 6) + Move(movedAgain, inbox, 6) + Message(resynced, inbox, 6) // place taken
                + Message(plain, inbox, 7);
            await command.ExecuteNonQueryAsync();
        }

        await db.MigrateAsync();

        var messages = new MessageRepository(db);
        var after = (await messages.GetByIdAsync(moved, default))!;
        Assert.Equal((archive, inbox), (after.FolderId.ToString(), after.ServerFolderId.ToString()));
        Assert.Equal(archive, (await messages.GetByIdAsync(movedAgain, default))!.ServerFolderId.ToString());
        Assert.Equal(inbox, (await messages.GetByIdAsync(plain, default))!.ServerFolderId.ToString());
        Assert.Equal(moved, (await messages.GetByUidAsync(Guid.Parse(inbox), 5, default))!.Id);
    }
}
