using MailClient.Core.Abstractions;
using MailClient.Core.Models;

namespace MailClient.Data.Repositories;

public sealed class SettingsRepository(MailDbContext db) : ISettingsStore
{
    private const string NotificationsEnabledKey = "notifications_enabled";
    private const string OtpAutoCopyEnabledKey = "otp_autocopy_enabled";
    private const string ShowSenderLogosEnabledKey = "show_sender_logos_enabled";

    public async Task<bool> GetNotificationsEnabledAsync(CancellationToken ct)
    {
        var value = await GetAsync(NotificationsEnabledKey, ct);
        return value is null || value == "1"; // default: enabled
    }

    public Task SetNotificationsEnabledAsync(bool enabled, CancellationToken ct) =>
        SetAsync(NotificationsEnabledKey, enabled ? "1" : "0", ct);

    public async Task<bool> GetOtpAutoCopyEnabledAsync(CancellationToken ct)
    {
        var value = await GetAsync(OtpAutoCopyEnabledKey, ct);
        return value is null || value == "1"; // default: enabled
    }

    public Task SetOtpAutoCopyEnabledAsync(bool enabled, CancellationToken ct) =>
        SetAsync(OtpAutoCopyEnabledKey, enabled ? "1" : "0", ct);

    public async Task<bool> GetShowSenderLogosEnabledAsync(CancellationToken ct)
    {
        var value = await GetAsync(ShowSenderLogosEnabledKey, ct);
        return value == "1"; // default: disabled
    }

    public Task SetShowSenderLogosEnabledAsync(bool enabled, CancellationToken ct) =>
        SetAsync(ShowSenderLogosEnabledKey, enabled ? "1" : "0", ct);

    public async Task<bool> GetDownloadBodiesEnabledAsync(CancellationToken ct) => await GetAsync("download_bodies_enabled", ct) != "0";

    public Task SetDownloadBodiesEnabledAsync(bool enabled, CancellationToken ct) =>
        SetAsync("download_bodies_enabled", enabled ? "1" : "0", ct);

    public async Task<bool> GetQuoteFormattingEnabledAsync(CancellationToken ct) => await GetAsync("quote_formatting_enabled", ct) != "0";

    public Task SetQuoteFormattingEnabledAsync(bool enabled, CancellationToken ct) =>
        SetAsync("quote_formatting_enabled", enabled ? "1" : "0", ct);

    public async Task<bool> GetConversationViewAsync(CancellationToken ct) => await GetAsync("conversation_view", ct) == "1";

    public Task SetConversationViewAsync(bool enabled, CancellationToken ct) =>
        SetAsync("conversation_view", enabled ? "1" : "0", ct);

    public async Task<bool> GetUpdateCheckEnabledAsync(CancellationToken ct) => await GetAsync("update_check_enabled", ct) != "0";

    public Task SetUpdateCheckEnabledAsync(bool enabled, CancellationToken ct) => SetAsync("update_check_enabled", enabled ? "1" : "0", ct);

    public Task<string?> GetSkippedVersionAsync(CancellationToken ct) => GetAsync("skipped_version", ct);

    public Task SetSkippedVersionAsync(string version, CancellationToken ct) => SetAsync("skipped_version", version, ct);

    public Task<string?> GetSignInClientIdAsync(SignInMethod provider, CancellationToken ct) => GetAsync($"sign_in_client_id:{provider}", ct);

    public Task SetSignInClientIdAsync(SignInMethod provider, string clientId, CancellationToken ct) =>
        SetAsync($"sign_in_client_id:{provider}", clientId, ct);

    private const string ImageSenderPrefix = "images_from:";

    public async Task<IReadOnlyList<string>> GetImageSendersAsync(CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT substr(key, length($prefix) + 1) FROM app_settings WHERE substr(key, 1, length($prefix)) = $prefix ORDER BY key;";
        command.Parameters.AddWithValue("$prefix", ImageSenderPrefix);
        var addresses = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            addresses.Add(reader.GetString(0));
        return addresses;
    }

    public async Task SetImageSenderAsync(string address, bool isAllowed, CancellationToken ct)
    {
        var key = ImageSenderPrefix + address.Trim().ToLowerInvariant();
        if (isAllowed)
        {
            await SetAsync(key, "1", ct);
            return;
        }

        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM app_settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> GetReceivedDateBackfillCompleteAsync(Guid accountId, CancellationToken ct) =>
        await GetAsync(ReceivedDateBackfillCompleteKey(accountId), ct) == "1";

    public Task SetReceivedDateBackfillCompleteAsync(Guid accountId, CancellationToken ct) =>
        SetAsync(ReceivedDateBackfillCompleteKey(accountId), "1", ct);

    public async Task<ThemeMode> GetThemeModeAsync(CancellationToken ct) =>
        ThemeModeExtensions.ParseThemeMode(await GetAsync(ThemeModeKey, ct));

    public Task SetThemeModeAsync(ThemeMode mode, CancellationToken ct) =>
        SetAsync(ThemeModeKey, mode.ToStorageValue(), ct);

    private const string ThemeModeKey = "theme_mode";

    public async Task<bool> GetMojibakeBackfillCompleteAsync(CancellationToken ct) =>
        await GetAsync(MojibakeBackfillCompleteKey, ct) == "1";

    public Task SetMojibakeBackfillCompleteAsync(CancellationToken ct) =>
        SetAsync(MojibakeBackfillCompleteKey, "1", ct);

    private const string MojibakeBackfillCompleteKey = "mojibake_backfill_complete";

    private static string ReceivedDateBackfillCompleteKey(Guid accountId) =>
        $"received_date_backfill_complete:{accountId}";

    private async Task<string?> GetAsync(string key, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM app_settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        var result = await command.ExecuteScalarAsync(ct);
        return result as string;
    }

    private async Task SetAsync(string key, string value, CancellationToken ct)
    {
        await using var connection = db.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO app_settings (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(ct);
    }
}
