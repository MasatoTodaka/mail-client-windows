using MailClient.Core.Abstractions;
using MailClient.Core.Models;

namespace MailClient.Data.Repositories;

// Derived from the messages on this PC; there is no address book of its own.
public sealed class ContactRepository(MailDbContext db) : IContactStore
{
    private static readonly string[] AutomaticSenders = ["noreply", "no-reply", "no_reply", "donotreply", "do-not-reply", "mailer-daemon"];

    public async Task<IReadOnlyList<Contact>> GetAllAsync(CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);

        var writtenTo = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT m.to_recipients, m.cc_recipients FROM messages m JOIN folders f ON f.id = m.folder_id
                WHERE f.special_use = $sent;
                """;
            command.Parameters.AddWithValue("$sent", (int)MailFolderSpecialUse.Sent);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                foreach (var address in $"{reader.GetString(0)};{reader[1] as string}".Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    writtenTo[address] = writtenTo.GetValueOrDefault(address) + 1;
            }
        }

        var receivedFrom = new Dictionary<string, (string Name, int Count)>(StringComparer.OrdinalIgnoreCase);
        await using (var command = connection.CreateCommand())
        {
            // With MAX, SQLite takes the other columns from the same row: the latest name used.
            command.CommandText = """
                SELECT from_address, from_display, COUNT(*), MAX(date) FROM messages
                WHERE from_address <> '' GROUP BY from_address COLLATE NOCASE;
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                receivedFrom[reader.GetString(0)] = (reader.GetString(1).Trim(), (int)reader.GetInt64(2));
        }

        return writtenTo.Keys
            .Concat(receivedFrom.Keys.Where(a => !AutomaticSenders.Any(s => a.Contains(s, StringComparison.OrdinalIgnoreCase))))
            .Where(a => a.Contains('@'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(a => writtenTo.GetValueOrDefault(a))
            .ThenByDescending(a => receivedFrom.GetValueOrDefault(a).Count)
            .Select(a => new Contact(a, receivedFrom.GetValueOrDefault(a).Name ?? string.Empty))
            .ToList();
    }
}
