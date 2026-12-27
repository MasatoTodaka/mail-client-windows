using MailClient.Core.Abstractions;
using MailClient.Core.Models;

namespace MailClient.Data.Repositories;

public sealed class AttachmentRepository(MailDbContext db) : IAttachmentStore
{
    public async Task<IReadOnlyList<MailAttachment>?> GetAsync(Guid messageId, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);

        await using (var listedCommand = connection.CreateCommand())
        {
            listedCommand.CommandText = "SELECT attachments_listed FROM messages WHERE id = $id;";
            listedCommand.Parameters.AddWithValue("$id", messageId.ToString());
            if (await listedCommand.ExecuteScalarAsync(ct) is not long listed || listed == 0)
                return null;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, file_name, content_type, size, part_specifier
            FROM attachments WHERE message_id = $id ORDER BY rowid;
            """;
        command.Parameters.AddWithValue("$id", messageId.ToString());

        var attachments = new List<MailAttachment>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            attachments.Add(new MailAttachment
            {
                Id = Guid.Parse(reader.GetString(0)),
                MessageId = messageId,
                FileName = reader.GetString(1),
                ContentType = reader.GetString(2),
                Size = (int)reader.GetInt64(3),
                PartSpecifier = reader.GetString(4),
            });
        }
        return attachments;
    }

    public async Task SaveAsync(Guid messageId, IReadOnlyList<MailAttachment> attachments, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction();

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM attachments WHERE message_id = $id;
                UPDATE messages SET attachments_listed = 1 WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$id", messageId.ToString());
            await command.ExecuteNonQueryAsync(ct);
        }

        foreach (var attachment in attachments)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO attachments (id, message_id, file_name, content_type, size, part_specifier)
                VALUES ($id, $messageId, $fileName, $contentType, $size, $partSpecifier);
                """;
            command.Parameters.AddWithValue("$id", attachment.Id.ToString());
            command.Parameters.AddWithValue("$messageId", messageId.ToString());
            command.Parameters.AddWithValue("$fileName", attachment.FileName);
            command.Parameters.AddWithValue("$contentType", attachment.ContentType);
            command.Parameters.AddWithValue("$size", attachment.Size);
            command.Parameters.AddWithValue("$partSpecifier", attachment.PartSpecifier);
            await command.ExecuteNonQueryAsync(ct);
        }

        transaction.Commit();
    }
}
