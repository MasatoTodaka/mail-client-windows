using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using Microsoft.Data.Sqlite;

namespace MailClient.Data.Repositories;

public sealed class MailRuleRepository(MailDbContext db) : IMailRuleStore
{
    public async Task<IReadOnlyList<MailRule>> GetByAccountAsync(Guid accountId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM mail_rules WHERE account_id = $accountId ORDER BY sort_order;";
        command.Parameters.AddWithValue("$accountId", accountId.ToString());

        var rules = new List<MailRule>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rules.Add(Map(reader));
        return rules;
    }

    public async Task SaveAsync(MailRule rule, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO mail_rules (
                id, account_id, sender_contains, recipient_contains, subject_contains, body_contains,
                target_folder_id, mark_read, mark_flagged, sort_order)
            VALUES (
                $id, $accountId, $senderContains, $recipientContains, $subjectContains, $bodyContains,
                $targetFolderId, $markRead, $markFlagged, $sortOrder)
            ON CONFLICT(id) DO UPDATE SET
                sender_contains = excluded.sender_contains,
                recipient_contains = excluded.recipient_contains,
                subject_contains = excluded.subject_contains,
                body_contains = excluded.body_contains,
                target_folder_id = excluded.target_folder_id,
                mark_read = excluded.mark_read,
                mark_flagged = excluded.mark_flagged,
                sort_order = excluded.sort_order;
            """;
        command.Parameters.AddWithValue("$id", rule.Id.ToString());
        command.Parameters.AddWithValue("$accountId", rule.AccountId.ToString());
        command.Parameters.AddWithValue("$senderContains", (object?)rule.SenderContains ?? DBNull.Value);
        command.Parameters.AddWithValue("$subjectContains", (object?)rule.SubjectContains ?? DBNull.Value);
        command.Parameters.AddWithValue("$targetFolderId", (object?)rule.TargetFolderId?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$recipientContains", (object?)rule.RecipientContains ?? DBNull.Value);
        command.Parameters.AddWithValue("$bodyContains", (object?)rule.BodyContains ?? DBNull.Value);
        command.Parameters.AddWithValue("$markRead", rule.MarkRead);
        command.Parameters.AddWithValue("$markFlagged", rule.MarkFlagged);
        command.Parameters.AddWithValue("$sortOrder", rule.SortOrder);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM mail_rules WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    private static MailRule Map(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(reader.GetOrdinal("id"))),
        AccountId = Guid.Parse(reader.GetString(reader.GetOrdinal("account_id"))),
        SenderContains = reader["sender_contains"] as string,
        RecipientContains = reader["recipient_contains"] as string,
        SubjectContains = reader["subject_contains"] as string,
        BodyContains = reader["body_contains"] as string,
        TargetFolderId = reader["target_folder_id"] is string targetFolderId ? Guid.Parse(targetFolderId) : null,
        MarkRead = reader.GetInt64(reader.GetOrdinal("mark_read")) != 0,
        MarkFlagged = reader.GetInt64(reader.GetOrdinal("mark_flagged")) != 0,
        SortOrder = (int)reader.GetInt64(reader.GetOrdinal("sort_order")),
    };
}
