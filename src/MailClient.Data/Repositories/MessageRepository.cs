using System.Globalization;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Core.Text;
using Microsoft.Data.Sqlite;

namespace MailClient.Data.Repositories;

public sealed class MessageRepository(MailDbContext db) : IMessageStore
{
    public async Task<IReadOnlyList<MailMessage>> GetPageAsync(Guid folderId, int skip, int take, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // uid as a tiebreaker keeps ordering deterministic when two messages share the same
        // date down to the second (uid is server-assigned in arrival order within a folder).
        command.CommandText = "SELECT * FROM messages WHERE folder_id = $folderId AND is_deleted = 0 ORDER BY date DESC, uid DESC LIMIT $take OFFSET $skip;";
        command.Parameters.AddWithValue("$folderId", folderId.ToString());
        command.Parameters.AddWithValue("$take", take);
        command.Parameters.AddWithValue("$skip", skip);

        var messages = new List<MailMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            messages.Add(Map(reader));
        return messages;
    }

    public async Task<MailMessage?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM messages WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async Task<MailMessage?> GetByUidAsync(Guid folderId, uint uid, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM messages WHERE COALESCE(server_folder_id, folder_id) = $folderId AND uid = $uid;";
        command.Parameters.AddWithValue("$folderId", folderId.ToString());
        command.Parameters.AddWithValue("$uid", uid);

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async Task<uint?> GetMinUidAsync(Guid folderId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT MIN(uid) FROM messages WHERE COALESCE(server_folder_id, folder_id) = $folderId;";
        command.Parameters.AddWithValue("$folderId", folderId.ToString());
        var result = await command.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : (uint)Convert.ToInt64(result);
    }

    public async Task<IReadOnlyList<MailMessage>> GetFlaggedPageAsync(Guid accountId, int skip, int take, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM messages WHERE account_id = $accountId AND is_flagged = 1 AND is_deleted = 0
            ORDER BY date DESC, uid DESC LIMIT $take OFFSET $skip;
            """;
        command.Parameters.AddWithValue("$accountId", accountId.ToString());
        command.Parameters.AddWithValue("$take", take);
        command.Parameters.AddWithValue("$skip", skip);

        var messages = new List<MailMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            messages.Add(Map(reader));
        return messages;
    }

    public async Task<int> GetFlaggedCountAsync(Guid accountId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM messages WHERE account_id = $accountId AND is_flagged = 1 AND is_deleted = 0;";
        command.Parameters.AddWithValue("$accountId", accountId.ToString());
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }

    public async Task<IReadOnlyList<MailMessage>> GetInboxesPageAsync(int skip, int take, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM messages
            WHERE is_deleted = 0 AND folder_id IN (SELECT id FROM folders WHERE special_use = $inbox)
            ORDER BY date DESC, uid DESC LIMIT $take OFFSET $skip;
            """;
        command.Parameters.AddWithValue("$inbox", (int)MailFolderSpecialUse.Inbox);
        command.Parameters.AddWithValue("$take", take);
        command.Parameters.AddWithValue("$skip", skip);

        var messages = new List<MailMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            messages.Add(Map(reader));
        return messages;
    }

    public async Task<IReadOnlyList<MailMessage>> GetTodayPageAsync(Guid accountId, int skip, int take, CancellationToken ct)
    {
        var (start, end) = TodayRangeUtc();
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT * FROM messages WHERE account_id = $accountId AND date >= $start AND date < $end AND is_deleted = 0
            ORDER BY date DESC, uid DESC LIMIT $take OFFSET $skip;
            """;
        command.Parameters.AddWithValue("$accountId", accountId.ToString());
        command.Parameters.AddWithValue("$start", start);
        command.Parameters.AddWithValue("$end", end);
        command.Parameters.AddWithValue("$take", take);
        command.Parameters.AddWithValue("$skip", skip);

        var messages = new List<MailMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            messages.Add(Map(reader));
        return messages;
    }

    public async Task<int> GetTodayCountAsync(Guid accountId, CancellationToken ct)
    {
        var (start, end) = TodayRangeUtc();
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM messages WHERE account_id = $accountId AND date >= $start AND date < $end AND is_deleted = 0;";
        command.Parameters.AddWithValue("$accountId", accountId.ToString());
        command.Parameters.AddWithValue("$start", start);
        command.Parameters.AddWithValue("$end", end);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }

    // "Today" means the local (machine timezone) calendar day, converted to the same UTC-offset
    // ISO 8601 string format the date column is stored in, so the range comparison is a valid
    // chronological (not just lexicographic-by-coincidence) comparison.
    private static (string Start, string End) TodayRangeUtc()
    {
        var now = DateTimeOffset.Now;
        var startLocal = new DateTimeOffset(now.Date, now.Offset);
        var startUtc = startLocal.ToUniversalTime();
        var endUtc = startUtc.AddDays(1);
        return (startUtc.ToString("o"), endUtc.ToString("o"));
    }

    public async Task<(int Total, int Unread)> GetFolderCountsAsync(Guid folderId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), SUM(CASE WHEN is_read = 0 THEN 1 ELSE 0 END)
            FROM messages WHERE folder_id = $folderId AND is_deleted = 0;
            """;
        command.Parameters.AddWithValue("$folderId", folderId.ToString());
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return (0, 0);

        var total = (int)reader.GetInt64(0);
        var unread = reader.IsDBNull(1) ? 0 : (int)reader.GetInt64(1);
        return (total, unread);
    }

    public async Task<IReadOnlyList<MailMessage>> GetByAccountAsync(Guid accountId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM messages WHERE account_id = $accountId AND is_deleted = 0;";
        command.Parameters.AddWithValue("$accountId", accountId.ToString());

        var messages = new List<MailMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            messages.Add(Map(reader));
        return messages;
    }

    public async Task<int> FixMojibakeSubjectsAsync(CancellationToken ct)
    {
        var toFix = new List<(string Id, string Subject)>();

        await using (var connection = db.CreateConnection())
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, subject FROM messages;";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetString(0);
                var subject = reader.GetString(1);
                var fixedSubject = MojibakeFixer.Fix(subject);
                if (fixedSubject != subject)
                    toFix.Add((id, fixedSubject));
            }
        }

        if (toFix.Count == 0)
            return 0;

        await using var updateConnection = db.CreateConnection();
        await updateConnection.OpenAsync(ct);
        foreach (var (id, fixedSubject) in toFix)
        {
            await using var command = updateConnection.CreateCommand();
            command.CommandText = "UPDATE messages SET subject = $subject WHERE id = $id;";
            command.Parameters.AddWithValue("$subject", fixedSubject);
            command.Parameters.AddWithValue("$id", id);
            await command.ExecuteNonQueryAsync(ct);
        }

        return toFix.Count;
    }

    public async Task<IReadOnlyList<MailMessage>> GetDownloadedBodyMessagesAsync(CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM messages WHERE is_body_downloaded = 1;";

        var messages = new List<MailMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            messages.Add(Map(reader));
        return messages;
    }

    public async Task SaveAsync(MailMessage message, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO messages (
                id, account_id, folder_id, uid, message_id, in_reply_to, references_header,
                subject, from_display, from_address, to_recipients, cc_recipients, reply_to, unsubscribe, date, snippet,
                is_read, is_flagged, is_answered, is_draft, has_attachments, size,
                is_body_downloaded, body_text_path, body_html_path)
            VALUES (
                $id, $accountId, $folderId, $uid, $messageId, $inReplyTo, $references,
                $subject, $fromDisplay, $fromAddress, $toRecipients, $ccRecipients, $replyTo, $unsubscribe, $date, $snippet,
                $isRead, $isFlagged, $isAnswered, $isDraft, $hasAttachments, $size,
                $isBodyDownloaded, $bodyTextPath, $bodyHtmlPath)
            ON CONFLICT(id) DO UPDATE SET
                account_id = excluded.account_id,
                message_id = excluded.message_id,
                in_reply_to = excluded.in_reply_to,
                references_header = excluded.references_header,
                subject = excluded.subject,
                from_display = excluded.from_display,
                from_address = excluded.from_address,
                to_recipients = excluded.to_recipients,
                cc_recipients = excluded.cc_recipients,
                reply_to = COALESCE(excluded.reply_to, reply_to),
                unsubscribe = COALESCE(excluded.unsubscribe, unsubscribe),
                date = excluded.date,
                -- The instance may have been loaded before the body was.
                snippet = CASE WHEN excluded.snippet = '' THEN snippet ELSE excluded.snippet END,
                is_read = excluded.is_read,
                is_flagged = excluded.is_flagged,
                is_answered = excluded.is_answered,
                is_draft = excluded.is_draft,
                has_attachments = excluded.has_attachments,
                size = excluded.size,
                is_body_downloaded = MAX(excluded.is_body_downloaded, is_body_downloaded),
                body_text_path = COALESCE(excluded.body_text_path, body_text_path),
                body_html_path = COALESCE(excluded.body_html_path, body_html_path);
            """;
        command.Parameters.AddWithValue("$id", message.Id.ToString());
        command.Parameters.AddWithValue("$accountId", message.AccountId.ToString());
        command.Parameters.AddWithValue("$folderId", message.FolderId.ToString());
        command.Parameters.AddWithValue("$uid", message.Uid);
        command.Parameters.AddWithValue("$messageId", (object?)message.MessageId ?? DBNull.Value);
        command.Parameters.AddWithValue("$inReplyTo", (object?)message.InReplyTo ?? DBNull.Value);
        command.Parameters.AddWithValue("$references", (object?)message.References ?? DBNull.Value);
        command.Parameters.AddWithValue("$subject", message.Subject);
        command.Parameters.AddWithValue("$fromDisplay", message.FromDisplay);
        command.Parameters.AddWithValue("$fromAddress", message.FromAddress);
        command.Parameters.AddWithValue("$toRecipients", message.ToRecipients);
        command.Parameters.AddWithValue("$ccRecipients", (object?)message.CcRecipients ?? DBNull.Value);
        command.Parameters.AddWithValue("$replyTo", (object?)message.ReplyTo ?? DBNull.Value);
        command.Parameters.AddWithValue("$unsubscribe", (object?)message.Unsubscribe ?? DBNull.Value);
        command.Parameters.AddWithValue("$date", message.Date.ToUniversalTime().ToString("o"));
        command.Parameters.AddWithValue("$snippet", message.Snippet);
        command.Parameters.AddWithValue("$isRead", message.IsRead);
        command.Parameters.AddWithValue("$isFlagged", message.IsFlagged);
        command.Parameters.AddWithValue("$isAnswered", message.IsAnswered);
        command.Parameters.AddWithValue("$isDraft", message.IsDraft);
        command.Parameters.AddWithValue("$hasAttachments", message.HasAttachments);
        command.Parameters.AddWithValue("$size", message.Size);
        command.Parameters.AddWithValue("$isBodyDownloaded", message.IsBodyDownloaded);
        command.Parameters.AddWithValue("$bodyTextPath", (object?)message.BodyTextPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$bodyHtmlPath", (object?)message.BodyHtmlPath ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetReplyHeadersAsync(Guid id, string replyTo, string unsubscribe, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET reply_to = $replyTo, unsubscribe = $unsubscribe WHERE id = $id;";
        command.Parameters.AddWithValue("$replyTo", replyTo);
        command.Parameters.AddWithValue("$unsubscribe", unsubscribe);
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task MoveAsync(Guid id, Guid folderId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE messages
            SET server_folder_id = NULLIF(COALESCE(server_folder_id, folder_id), $folderId), folder_id = $folderId
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$folderId", folderId.ToString());
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetServerLocationAsync(Guid id, Guid serverFolderId, uint uid, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM messages
            WHERE COALESCE(server_folder_id, folder_id) = $serverFolderId AND uid = $uid AND id <> $id
              AND EXISTS (SELECT 1 FROM messages WHERE id = $id);
            UPDATE messages SET server_folder_id = NULLIF($serverFolderId, folder_id), uid = $uid WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$serverFolderId", serverFolderId.ToString());
        command.Parameters.AddWithValue("$uid", uid);
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
        transaction.Commit();
    }

    public async Task MarkDeletedAsync(Guid id, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET is_deleted = 1 WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM messages WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    private static readonly string FlagsPendingSql = $"""
        EXISTS (SELECT 1 FROM outbox_actions o WHERE o.message_id = messages.id AND o.type IN (
            {(int)OutboxActionType.MarkRead}, {(int)OutboxActionType.MarkUnread},
            {(int)OutboxActionType.MarkFlagged}, {(int)OutboxActionType.MarkUnflagged}))
        """;

    public async Task<IReadOnlyList<LocalMessageRef>> GetRefsByServerFolderAsync(Guid folderId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, uid, message_id, server_folder_id IS NOT NULL, is_read, is_flagged,
                {FlagsPendingSql}
            FROM messages
            WHERE COALESCE(server_folder_id, folder_id) = $folderId;
            """;
        command.Parameters.AddWithValue("$folderId", folderId.ToString());

        var refs = new List<LocalMessageRef>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            refs.Add(new LocalMessageRef(
                Guid.Parse(reader.GetString(0)), (uint)reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3) != 0,
                reader.GetInt64(4) != 0, reader.GetInt64(5) != 0, reader.GetInt64(6) != 0));
        }
        return refs;
    }

    public async Task<bool> DeleteVanishedAsync(LocalMessageRef message, Guid folderId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM messages
            WHERE id = $id AND uid = $uid AND folder_id = $folderId AND server_folder_id IS NULL;
            """;
        command.Parameters.AddWithValue("$id", message.Id.ToString());
        command.Parameters.AddWithValue("$uid", message.Uid);
        command.Parameters.AddWithValue("$folderId", folderId.ToString());
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task UpdateDateAsync(Guid messageId, DateTimeOffset date, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET date = $date WHERE id = $id;";
        command.Parameters.AddWithValue("$date", date.ToUniversalTime().ToString("o"));
        command.Parameters.AddWithValue("$id", messageId.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task CorrectUidsAsync(
        Guid serverFolderId, IReadOnlyCollection<(LocalMessageRef Message, uint Uid)> corrections, bool forgetContent, CancellationToken ct)
    {
        if (corrections.Count == 0)
            return;

        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$folderId", serverFolderId.ToString());
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var uid = command.Parameters.Add("$uid", SqliteType.Integer);

        // Out of the way first (real UIDs are positive), as (folder, uid) is unique.
        command.CommandText = """
            UPDATE messages SET uid = -$uid
            WHERE id = $id AND uid = $uid AND COALESCE(server_folder_id, folder_id) = $folderId;
            """;
        foreach (var (message, _) in corrections)
        {
            (id.Value, uid.Value) = (message.Id.ToString(), (long)message.Uid);
            await command.ExecuteNonQueryAsync(ct);
        }

        var forget = forgetContent
            ? """
                DELETE FROM attachments WHERE message_id IN (SELECT id FROM messages WHERE id = $id AND uid < 0);
                UPDATE messages SET is_body_downloaded = 0, body_text_path = NULL, body_html_path = NULL, attachments_listed = 0
                WHERE id = $id AND uid < 0;
                """
            : "";
        command.CommandText = forget + "UPDATE OR IGNORE messages SET uid = $uid WHERE id = $id AND uid < 0;";
        foreach (var (message, newUid) in corrections)
        {
            (id.Value, uid.Value) = (message.Id.ToString(), (long)newUid);
            await command.ExecuteNonQueryAsync(ct);
        }

        // The place is taken: the same message has been stored a second time meanwhile.
        command.CommandText = "DELETE FROM messages WHERE uid < 0 AND COALESCE(server_folder_id, folder_id) = $folderId;";
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task ApplyServerStatesAsync(
        IReadOnlyCollection<(LocalMessageRef Message, ServerMessageState State)> changes, CancellationToken ct)
    {
        if (changes.Count == 0)
            return;

        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        // One transaction: the first sync after a long time can bring thousands of changes.
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE messages SET is_read = $isRead, is_flagged = $isFlagged
            WHERE id = $id AND uid = $uid AND server_folder_id IS NULL
                AND is_read = $wasRead AND is_flagged = $wasFlagged AND NOT {FlagsPendingSql};
            """;
        foreach (var (message, state) in changes)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", message.Id.ToString());
            command.Parameters.AddWithValue("$uid", message.Uid);
            command.Parameters.AddWithValue("$isRead", state.IsRead);
            command.Parameters.AddWithValue("$isFlagged", state.IsFlagged);
            command.Parameters.AddWithValue("$wasRead", message.IsRead);
            command.Parameters.AddWithValue("$wasFlagged", message.IsFlagged);
            await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> GetIdsWithoutBodyAsync(Guid accountId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT m.id FROM messages m JOIN folders f ON f.id = m.folder_id
            WHERE m.account_id = $accountId AND m.is_body_downloaded = 0 AND m.is_deleted = 0
                AND f.special_use NOT IN ({(int)MailFolderSpecialUse.Trash}, {(int)MailFolderSpecialUse.Junk})
            ORDER BY m.date DESC;
            """;
        command.Parameters.AddWithValue("$accountId", accountId.ToString());

        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            ids.Add(Guid.Parse(reader.GetString(0)));
        return ids;
    }

    public async Task<bool> SetBodyAsync(Guid id, string? textPath, string? htmlPath, string snippet, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE messages SET is_body_downloaded = 1, body_text_path = $textPath, body_html_path = $htmlPath,
                snippet = CASE WHEN snippet = '' THEN $snippet ELSE snippet END
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$textPath", (object?)textPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$htmlPath", (object?)htmlPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$snippet", snippet);
        command.Parameters.AddWithValue("$id", id.ToString());
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task SetReadAsync(Guid id, bool isRead, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET is_read = $isRead WHERE id = $id;";
        command.Parameters.AddWithValue("$isRead", isRead);
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetAnsweredAsync(Guid id, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET is_answered = 1 WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetFlaggedAsync(Guid id, bool isFlagged, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET is_flagged = $isFlagged WHERE id = $id;";
        command.Parameters.AddWithValue("$isFlagged", isFlagged);
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    internal static MailMessage Map(SqliteDataReader reader)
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
            ReplyTo = GetNullableString("reply_to"),
            Unsubscribe = GetNullableString("unsubscribe"),
            Date = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("date")), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime(),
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
