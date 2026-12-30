using System.Globalization;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using Microsoft.Data.Sqlite;

namespace MailClient.Data.Repositories;

public sealed class FolderRepository(MailDbContext db) : IFolderStore
{
    public async Task<IReadOnlyList<MailFolder>> GetAllAsync(CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM folders ORDER BY account_id, sort_order, display_name;";

        var folders = new List<MailFolder>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            folders.Add(Map(reader));
        return folders;
    }

    public async Task<IReadOnlyList<MailFolder>> GetByAccountAsync(Guid accountId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM folders WHERE account_id = $accountId ORDER BY sort_order, display_name;";
        command.Parameters.AddWithValue("$accountId", accountId.ToString());

        var folders = new List<MailFolder>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            folders.Add(Map(reader));
        return folders;
    }

    public async Task<MailFolder?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM folders WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async Task SaveAsync(MailFolder folder, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO folders (
                id, account_id, imap_full_name, display_name, special_use, parent_folder_id,
                uid_validity, uid_next, highest_mod_seq, unread_count, total_count, last_synced_at,
                sort_order)
            VALUES (
                $id, $accountId, $imapFullName, $displayName, $specialUse, $parentFolderId,
                $uidValidity, $uidNext, $highestModSeq, $unreadCount, $totalCount, $lastSyncedAt,
                $sortOrder)
            ON CONFLICT(id) DO UPDATE SET
                account_id = excluded.account_id,
                imap_full_name = excluded.imap_full_name,
                display_name = excluded.display_name,
                special_use = excluded.special_use,
                parent_folder_id = excluded.parent_folder_id,
                uid_validity = excluded.uid_validity,
                uid_next = excluded.uid_next,
                highest_mod_seq = excluded.highest_mod_seq,
                unread_count = excluded.unread_count,
                total_count = excluded.total_count,
                last_synced_at = excluded.last_synced_at,
                sort_order = excluded.sort_order;
            """;
        command.Parameters.AddWithValue("$id", folder.Id.ToString());
        command.Parameters.AddWithValue("$accountId", folder.AccountId.ToString());
        command.Parameters.AddWithValue("$imapFullName", (object?)folder.ImapFullName ?? DBNull.Value);
        command.Parameters.AddWithValue("$displayName", folder.DisplayName);
        command.Parameters.AddWithValue("$specialUse", (int)folder.SpecialUse);
        command.Parameters.AddWithValue("$parentFolderId", (object?)folder.ParentFolderId?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$uidValidity", folder.UidValidity);
        command.Parameters.AddWithValue("$uidNext", folder.UidNext);
        command.Parameters.AddWithValue("$highestModSeq", (object?)folder.HighestModSeq ?? DBNull.Value);
        command.Parameters.AddWithValue("$unreadCount", folder.UnreadCount);
        command.Parameters.AddWithValue("$totalCount", folder.TotalCount);
        command.Parameters.AddWithValue("$lastSyncedAt", (object?)folder.LastSyncedAt?.ToString("o") ?? DBNull.Value);
        command.Parameters.AddWithValue("$sortOrder", folder.SortOrder);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetSyncStateAsync(
        Guid folderId, uint uidValidity, uint uidNext, int unreadCount, int totalCount, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE folders SET uid_validity = $uidValidity, uid_next = $uidNext,
                unread_count = $unreadCount, total_count = $totalCount, last_synced_at = $lastSyncedAt
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$uidValidity", uidValidity);
        command.Parameters.AddWithValue("$uidNext", uidNext);
        command.Parameters.AddWithValue("$unreadCount", unreadCount);
        command.Parameters.AddWithValue("$totalCount", totalCount);
        command.Parameters.AddWithValue("$lastSyncedAt", DateTimeOffset.UtcNow.ToString("o"));
        command.Parameters.AddWithValue("$id", folderId.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task RenameAsync(MailFolder folder, string newFullName, char separator, string newDisplayName, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // The server has just accepted the name, so whatever was known under it is long gone there.
        await using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM folders
            WHERE account_id = $accountId AND id <> $id
              AND (imap_full_name = $new OR substr(imap_full_name, 1, length($new) + 1) = $new || $separator);
            UPDATE folders SET
                imap_full_name = $new || substr(imap_full_name, length($old) + 1),
                display_name = CASE WHEN id = $id THEN $displayName ELSE display_name END
            WHERE account_id = $accountId
              AND (id = $id OR substr(imap_full_name, 1, length($old) + 1) = $old || $separator);
            """;
        command.Parameters.AddWithValue("$new", newFullName);
        command.Parameters.AddWithValue("$old", folder.ImapFullName!);
        command.Parameters.AddWithValue("$separator", separator.ToString());
        command.Parameters.AddWithValue("$displayName", newDisplayName);
        command.Parameters.AddWithValue("$id", folder.Id.ToString());
        command.Parameters.AddWithValue("$accountId", folder.AccountId.ToString());
        await command.ExecuteNonQueryAsync(ct);
        transaction.Commit();
    }

    public async Task DeleteAsync(Guid folderId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE messages SET folder_id = server_folder_id, server_folder_id = NULL
            WHERE folder_id = $id AND server_folder_id IS NOT NULL;
            DELETE FROM folders WHERE id = $id;
            """;
        await using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", folderId.ToString());
        await command.ExecuteNonQueryAsync(ct);
        transaction.Commit();
    }

    public async Task ReorderAsync(IReadOnlyList<Guid> orderedFolderIds, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction();

        for (var i = 0; i < orderedFolderIds.Count; i++)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE folders SET sort_order = $sortOrder WHERE id = $id;";
            command.Parameters.AddWithValue("$sortOrder", i);
            command.Parameters.AddWithValue("$id", orderedFolderIds[i].ToString());
            await command.ExecuteNonQueryAsync(ct);
        }

        transaction.Commit();
    }

    public async Task UpdateCountsAsync(Guid folderId, int unreadCount, int totalCount, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE folders SET unread_count = $unreadCount, total_count = $totalCount WHERE id = $id;";
        command.Parameters.AddWithValue("$unreadCount", unreadCount);
        command.Parameters.AddWithValue("$totalCount", totalCount);
        command.Parameters.AddWithValue("$id", folderId.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<(int Unread, int Total)?> AdjustCountsAsync(Guid folderId, int unreadDelta, int totalDelta, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE folders SET
                unread_count = MAX(0, unread_count + $unreadDelta),
                total_count = MAX(0, total_count + $totalDelta)
            WHERE id = $id
            RETURNING unread_count, total_count;
            """;
        command.Parameters.AddWithValue("$unreadDelta", unreadDelta);
        command.Parameters.AddWithValue("$totalDelta", totalDelta);
        command.Parameters.AddWithValue("$id", folderId.ToString());
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (reader.GetInt32(0), reader.GetInt32(1)) : null;
    }

    private static MailFolder Map(SqliteDataReader reader)
    {
        string? GetNullableString(string column)
        {
            var ordinal = reader.GetOrdinal(column);
            return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        }

        var parentIdText = GetNullableString("parent_folder_id");
        var lastSyncedText = GetNullableString("last_synced_at");
        var highestModSeqOrdinal = reader.GetOrdinal("highest_mod_seq");

        return new MailFolder
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("id"))),
            AccountId = Guid.Parse(reader.GetString(reader.GetOrdinal("account_id"))),
            ImapFullName = GetNullableString("imap_full_name"),
            DisplayName = reader.GetString(reader.GetOrdinal("display_name")),
            SpecialUse = (MailFolderSpecialUse)reader.GetInt64(reader.GetOrdinal("special_use")),
            ParentFolderId = parentIdText is null ? null : Guid.Parse(parentIdText),
            UidValidity = (uint)reader.GetInt64(reader.GetOrdinal("uid_validity")),
            UidNext = (uint)reader.GetInt64(reader.GetOrdinal("uid_next")),
            HighestModSeq = reader.IsDBNull(highestModSeqOrdinal) ? null : (ulong)reader.GetInt64(highestModSeqOrdinal),
            UnreadCount = (int)reader.GetInt64(reader.GetOrdinal("unread_count")),
            TotalCount = (int)reader.GetInt64(reader.GetOrdinal("total_count")),
            LastSyncedAt = lastSyncedText is null ? null : DateTimeOffset.Parse(lastSyncedText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            SortOrder = (int)reader.GetInt64(reader.GetOrdinal("sort_order")),
        };
    }
}
