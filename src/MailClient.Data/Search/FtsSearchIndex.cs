using System.Globalization;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using Microsoft.Data.Sqlite;

namespace MailClient.Data.Search;

public sealed class FtsSearchIndex(MailDbContext db) : ISearchIndex
{
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, Guid? accountId, int limit, CancellationToken ct)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0)
            return [];

        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);

        await using var command = connection.CreateCommand();
        var conditions = new List<string>();

        // Quoting avoids FTS5 query-syntax errors on user input containing '-', '"', etc.
        var indexed = terms.Where(IsIndexable).Select(t => $"\"{t.Replace("\"", "\"\"")}\"").ToList();
        if (indexed.Count > 0)
        {
            conditions.Add("messages_fts MATCH $match");
            command.Parameters.AddWithValue("$match", string.Join(" AND ", indexed));
        }

        // The rest, very common in Japanese ("会議"), is looked for in the text itself: slower, but
        // still a fraction of a second for a mailbox of this app's size.
        foreach (var (term, n) in terms.Where(t => !IsIndexable(t)).Select((t, n) => (t, n)))
        {
            conditions.Add($"""
                (messages_fts.subject LIKE $like{n} ESCAPE '\' OR messages_fts.from_display LIKE $like{n} ESCAPE '\'
                 OR messages_fts.from_address LIKE $like{n} ESCAPE '\' OR messages_fts.body LIKE $like{n} ESCAPE '\')
                """);
            command.Parameters.AddWithValue($"$like{n}", $"%{term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%");
        }

        command.CommandText = $"""
            SELECT m.*, messages_fts.body AS fts_body
            FROM messages_fts
            JOIN messages m ON m.rowid = messages_fts.rowid
            WHERE {string.Join(" AND ", conditions)}
              AND ($accountId IS NULL OR m.account_id = $accountId)
            ORDER BY m.date DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$accountId", accountId is null ? DBNull.Value : accountId.Value.ToString());
        command.Parameters.AddWithValue("$limit", limit);

        var results = new List<SearchResult>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var message = MapMessage(reader);
            results.Add(new SearchResult(message, Excerpt(message, reader["fts_body"] as string ?? string.Empty, terms)));
        }
        return results;
    }

    // trigram = three characters at least.
    private static bool IsIndexable(string term) => term.EnumerateRunes().Count() >= 3;

    // The place where the first term is found, marked with brackets.
    private static string Excerpt(MailMessage message, string body, string[] terms)
    {
        const int before = 15, after = 60;
        foreach (var text in new[] { body, message.Subject, message.FromDisplay, message.FromAddress })
        {
            foreach (var term in terms)
            {
                var at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                    continue;

                int start = Math.Max(0, at - before), end = Math.Min(text.Length, at + term.Length + after);
                if (start > 0 && char.IsLowSurrogate(text[start]))
                    start--;
                if (end < text.Length && char.IsLowSurrogate(text[end]))
                    end++;
                return string.Concat(
                    start > 0 ? "..." : "", text[start..at], "[", text[at..(at + term.Length)], "]",
                    text[(at + term.Length)..end], end < text.Length ? "..." : "");
            }
        }
        return message.Snippet;
    }

    public async Task IndexBodyAsync(Guid messageId, string body, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages_fts SET body = $body WHERE rowid = (SELECT rowid FROM messages WHERE id = $id);";
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$id", messageId.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> GetUnindexedBodiesAsync(CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.id FROM messages m JOIN messages_fts f ON f.rowid = m.rowid
            WHERE m.is_body_downloaded = 1 AND f.body IS NULL;
            """;

        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            ids.Add(Guid.Parse(reader.GetString(0)));
        return ids;
    }

    private static MailMessage MapMessage(SqliteDataReader reader)
    {
        string? GetNullableString(string column)
        {
            var ordinal = reader.GetOrdinal(column);
            return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        }

        bool GetBool(string column) => reader.GetInt64(reader.GetOrdinal(column)) != 0;

        return new MailMessage
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("id"))),
            AccountId = Guid.Parse(reader.GetString(reader.GetOrdinal("account_id"))),
            FolderId = Guid.Parse(reader.GetString(reader.GetOrdinal("folder_id"))),
            PendingServerFolderId = GetNullableString("server_folder_id") is { } serverFolderId ? Guid.Parse(serverFolderId) : null,
            Uid = (uint)reader.GetInt64(reader.GetOrdinal("uid")),
            MessageId = GetNullableString("message_id"),
            InReplyTo = GetNullableString("in_reply_to"),
            References = GetNullableString("references_header"),
            Subject = reader.GetString(reader.GetOrdinal("subject")),
            FromDisplay = reader.GetString(reader.GetOrdinal("from_display")),
            FromAddress = reader.GetString(reader.GetOrdinal("from_address")),
            ToRecipients = reader.GetString(reader.GetOrdinal("to_recipients")),
            CcRecipients = GetNullableString("cc_recipients"),
            Date = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("date")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            Snippet = reader.GetString(reader.GetOrdinal("snippet")),
            IsRead = GetBool("is_read"),
            IsFlagged = GetBool("is_flagged"),
            IsAnswered = GetBool("is_answered"),
            IsDraft = GetBool("is_draft"),
            HasAttachments = GetBool("has_attachments"),
            Size = (int)reader.GetInt64(reader.GetOrdinal("size")),
            IsBodyDownloaded = GetBool("is_body_downloaded"),
            BodyTextPath = GetNullableString("body_text_path"),
            BodyHtmlPath = GetNullableString("body_html_path"),
        };
    }
}
