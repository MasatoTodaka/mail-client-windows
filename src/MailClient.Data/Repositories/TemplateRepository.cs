using MailClient.Core.Abstractions;
using MailClient.Core.Models;

namespace MailClient.Data.Repositories;

public sealed class TemplateRepository(MailDbContext db) : ITemplateStore
{
    public async Task<IReadOnlyList<MessageTemplate>> GetAllAsync(CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, text FROM templates ORDER BY name, id;";
        var templates = new List<MessageTemplate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            templates.Add(new MessageTemplate(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2)));
        return templates;
    }

    public async Task SaveAsync(MessageTemplate template, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO templates (id, name, text) VALUES ($id, $name, $text)
            ON CONFLICT(id) DO UPDATE SET name = excluded.name, text = excluded.text;
            """;
        command.Parameters.AddWithValue("$id", template.Id.ToString());
        command.Parameters.AddWithValue("$name", template.Name);
        command.Parameters.AddWithValue("$text", template.Text);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM templates WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(ct);
    }
}
