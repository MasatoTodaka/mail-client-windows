using System.Net;
using System.Text.Json;
using MailClient.Core.Abstractions;

namespace MailClient.Infrastructure;

public sealed class GitHubReleaseFeed : IReleaseFeed
{
    private static readonly Uri Latest = new("https://api.github.com/repos/MasatoTodaka/mail-client-windows/releases/latest");
    private const string ReleasePages = "https://github.com/MasatoTodaka/mail-client-windows/releases/";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MailClient"); // GitHub turns down requests without one
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public async Task<AppRelease?> GetLatestAsync(CancellationToken ct)
    {
        using var response = await Http.GetAsync(Latest, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(ct));
    }

    public static AppRelease? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var tag = document.RootElement.GetProperty("tag_name").GetString() ?? string.Empty;
        var page = document.RootElement.GetProperty("html_url").GetString() ?? string.Empty;
        return Version.TryParse(tag.TrimStart('v'), out var version) && page.StartsWith(ReleasePages, StringComparison.OrdinalIgnoreCase)
            ? new AppRelease(version, new Uri(page))
            : null;
    }
}
