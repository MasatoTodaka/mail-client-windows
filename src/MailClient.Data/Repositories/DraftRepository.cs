using System.Globalization;
using System.Text.Json;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;

namespace MailClient.Data.Repositories;

public sealed class DraftRepository(MailDbContext db) : IDraftStore
{
    public async Task<IReadOnlyList<Draft>> GetAllAsync(CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, account_id, to_text, cc_text, subject, body, attachments_json,
                answers_message_id, in_reply_to, references_header, updated_at, bcc_text, html_body
            FROM drafts ORDER BY updated_at DESC;
            """;

        var drafts = new List<Draft>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string? answers = reader["answers_message_id"] as string, inReplyTo = reader["in_reply_to"] as string;
            drafts.Add(new Draft
            {
                Id = Guid.Parse(reader.GetString(0)),
                AccountId = Guid.Parse(reader.GetString(1)),
                To = reader.GetString(2),
                Cc = reader.GetString(3),
                Bcc = reader.GetString(11),
                Subject = reader.GetString(4),
                Body = reader.GetString(5),
                HtmlBody = reader["html_body"] as string,
                Attachments = JsonSerializer.Deserialize<List<DraftAttachment>>(reader.GetString(6)) ?? [],
                Reply = answers is null && inReplyTo is null
                    ? null
                    : new ReplyContext(answers is null ? null : Guid.Parse(answers), inReplyTo, reader["references_header"] as string),
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            });
        }
        return drafts;
    }

    public async Task SaveAsync(Draft draft, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR REPLACE INTO drafts (
                id, account_id, to_text, cc_text, subject, body, attachments_json,
                answers_message_id, in_reply_to, references_header, updated_at, bcc_text, html_body)
            VALUES (
                $id, $accountId, $to, $cc, $subject, $body, $attachments,
                $answers, $inReplyTo, $references, $updatedAt, $bcc, $htmlBody);
            """;
        command.Parameters.AddWithValue("$id", draft.Id.ToString());
        command.Parameters.AddWithValue("$accountId", draft.AccountId.ToString());
        command.Parameters.AddWithValue("$to", draft.To);
        command.Parameters.AddWithValue("$cc", draft.Cc);
        command.Parameters.AddWithValue("$bcc", draft.Bcc);
        command.Parameters.AddWithValue("$subject", draft.Subject);
        command.Parameters.AddWithValue("$body", draft.Body);
        command.Parameters.AddWithValue("$htmlBody", (object?)draft.HtmlBody ?? DBNull.Value);
        command.Parameters.AddWithValue("$attachments", JsonSerializer.Serialize(draft.Attachments));
        command.Parameters.AddWithValue("$answers", (object?)draft.Reply?.AnswersMessageId?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$inReplyTo", (object?)draft.Reply?.InReplyTo ?? DBNull.Value);
        command.Parameters.AddWithValue("$references", (object?)draft.Reply?.References ?? DBNull.Value);
        command.Parameters.AddWithValue("$updatedAt", draft.UpdatedAt.ToUniversalTime().ToString("o"));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM drafts WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }
}
