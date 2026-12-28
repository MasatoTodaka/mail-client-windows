using MailClient.Core.Abstractions;

namespace MailClient.Infrastructure;

public sealed class Unsubscriber : IUnsubscriber
{
    // Redirects are not allowed for this request, and following one would silently turn it into a
    // mere visit of the page.
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    public async Task UnsubscribeAsync(Uri address, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent([new("List-Unsubscribe", "One-Click")]);
        using var response = await Http.PostAsync(address, content, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"配信元が受け付けませんでした（{(int)response.StatusCode}）。");
    }
}
