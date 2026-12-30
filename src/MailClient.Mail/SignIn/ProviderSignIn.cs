using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;

namespace MailClient.Mail.SignIn;

// OAuth 2.0 as meant for desktop apps (RFC 8252): the user signs in with their own browser, which
// then calls back on a local port. This app never gets to see the password.
public sealed class ProviderSignIn(ICredentialStore credentialStore, ISettingsStore settingsStore, HttpMessageHandler? handler = null)
    : IAccessTokenSource, IProviderSignIn
{
    private sealed record Provider(string Name, string AuthorizeUrl, string TokenUrl, string RedirectHost, string Scopes, string RequiredScope, string ExtraParameters);

    private sealed record AccessToken(string SignInToken, string Value, DateTimeOffset ExpiresAt);

    private static readonly Provider Google = new(
        "Google", "https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token", "127.0.0.1",
        "https://mail.google.com/ openid email", "https://mail.google.com/", "&access_type=offline&prompt=consent");

    private static readonly Provider Microsoft = new(
        "Microsoft", "https://login.microsoftonline.com/common/oauth2/v2.0/authorize", "https://login.microsoftonline.com/common/oauth2/v2.0/token",
        "localhost", "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access openid email profile",
        "IMAP.AccessAsUser.All", "&prompt=select_account");

    private const string PersonalMicrosoftTenant = "9188040d-6c67-4c5b-b112-36a304b66dad";
    private static readonly Guid GoogleSecretId = new("6b9a8f1e-52c7-4c56-9d0c-4f2f0c3f7a11"); // in place of an account's
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(5);

    private const string SignInAgain = "サインインの有効期限が切れました。設定のアカウントの「編集」から、もう一度サインインしてください。";

    private readonly HttpClient _http = new(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly ConcurrentDictionary<Guid, AccessToken> _accessTokens = new();
    private readonly ConcurrentDictionary<Guid, string> _refused = new(); // tokens that are of no use any more
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    private static Provider For(SignInMethod method) => method switch
    {
        SignInMethod.Google => Google,
        SignInMethod.Microsoft => Microsoft,
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    public bool HasGoogleClientSecret => credentialStore.GetSignInToken(GoogleSecretId) is not null;

    public void SaveGoogleClientSecret(string secret)
    {
        if (secret.Length == 0)
            credentialStore.Remove(GoogleSecretId);
        else
            credentialStore.SaveSignInToken(GoogleSecretId, secret);
    }

    public void ForgetAccessToken(Guid accountId) => _accessTokens.TryRemove(accountId, out _);

    public async Task<string> GetAccessTokenAsync(Account account, CancellationToken ct)
    {
        // Several connections of an account start at the same time.
        var gate = _gates.GetOrAdd(account.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var signInToken = credentialStore.GetSignInToken(account.Id) ?? throw new SignInRequiredException(SignInAgain);
            if (_accessTokens.TryGetValue(account.Id, out var known)
                && known.SignInToken == signInToken && known.ExpiresAt > DateTimeOffset.UtcNow + ExpiryMargin)
                return known.Value;
            if (_refused.TryGetValue(account.Id, out var refused) && refused == signInToken)
                throw new SignInRequiredException(SignInAgain);

            // Checked first: not having one says nothing about the token.
            await GetClientIdAsync(account.SignIn, ct);
            JsonElement answer;
            try
            {
                answer = await RequestTokenAsync(account.SignIn, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = signInToken }, ct);
            }
            catch (SignInRequiredException)
            {
                _refused[account.Id] = signInToken;
                throw;
            }

            // Microsoft hands out a new one each time.
            if (Text(answer, "refresh_token") is { Length: > 0 } renewed && renewed != signInToken)
            {
                // Unless the user has signed in again, or removed the account, meanwhile.
                if (credentialStore.GetSignInToken(account.Id) == signInToken)
                    credentialStore.SaveSignInToken(account.Id, renewed);
                signInToken = renewed;
            }
            var seconds = answer.TryGetProperty("expires_in", out var expiry) && expiry.TryGetInt32(out var value) ? value : 0;
            var token = new AccessToken(signInToken, Text(answer, "access_token")!, DateTimeOffset.UtcNow.AddSeconds(seconds));
            _accessTokens[account.Id] = token;
            return token.Value;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<SignInResult> SignInAsync(SignInMethod method, string? address, Func<Uri, Task> openBrowser, CancellationToken ct)
    {
        var provider = For(method);
        var clientId = await GetClientIdAsync(method, ct);
        string verifier = RandomText(), state = RandomText();
        var (listener, redirectUri) = Listen(provider.RedirectHost);
        using var _ = listener;

        await openBrowser(new Uri(provider.AuthorizeUrl
            + $"?response_type=code&client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(redirectUri)}"
            + $"&scope={Uri.EscapeDataString(provider.Scopes)}&state={state}"
            + $"&code_challenge={Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))}&code_challenge_method=S256"
            + (string.IsNullOrWhiteSpace(address) ? string.Empty : $"&login_hint={Uri.EscapeDataString(address)}")
            + provider.ExtraParameters));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SignInTimeout);
        string code;
        try
        {
            code = await WaitForCodeAsync(listener, state, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("時間内にサインインが終わりませんでした。もう一度お試しください。");
        }

        var answer = await RequestTokenAsync(method, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri, ["code_verifier"] = verifier,
        }, ct);
        // Google lets the user leave out what was asked for.
        if (Text(answer, "scope")?.Contains(provider.RequiredScope, StringComparison.OrdinalIgnoreCase) == false)
            throw new InvalidOperationException("メールの読み取りと送信が許可されませんでした。サインインの画面で、メールへのアクセスにチェックを入れてください。");
        if (Text(answer, "refresh_token") is not { Length: > 0 } token)
            throw new InvalidOperationException($"{provider.Name} からサインインの情報を受け取れませんでした。");

        // Straight from the provider, so there's no need to check who signed it.
        var claims = ReadClaims(Text(answer, "id_token"));
        var email = new[] { Text(claims, "email"), Text(claims, "preferred_username"), address }.FirstOrDefault(e => e?.Contains('@') == true)
            ?? throw new InvalidOperationException("サインインしたメールアドレスを確認できませんでした。");
        return new SignInResult(email, token, method == SignInMethod.Microsoft && Text(claims, "tid") is { } tenant && tenant != PersonalMicrosoftTenant);
    }

    private async Task<string> GetClientIdAsync(SignInMethod method, CancellationToken ct) =>
        await settingsStore.GetSignInClientIdAsync(method, ct) is { Length: > 0 } clientId
            ? clientId
            : throw new SignInRequiredException($"{For(method).Name} のクライアント ID が登録されていません。設定の「Google・Microsoft のサインイン」で登録してください。");

    private async Task<JsonElement> RequestTokenAsync(SignInMethod method, Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = await GetClientIdAsync(method, ct);
        if (method == SignInMethod.Google && credentialStore.GetSignInToken(GoogleSecretId) is { } secret)
            form["client_secret"] = secret;

        using var response = await PostAsync(For(method).TokenUrl, form, ct);
        JsonElement answer = default;
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            answer = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Not from the provider itself, e.g. the login page of a public Wi-Fi.
        }

        if (response.IsSuccessStatusCode && Text(answer, "access_token") is { Length: > 0 })
            return answer;
        if (Text(answer, "error") is "invalid_grant" or "interaction_required")
            throw new SignInRequiredException(SignInAgain);
        throw new HttpRequestException(
            $"{For(method).Name} のサインインでエラーが返されました（{Text(answer, "error_description") ?? Text(answer, "error") ?? $"{(int)response.StatusCode}"}）",
            null, response.StatusCode);
    }

    private async Task<HttpResponseMessage> PostAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        try
        {
            return await _http.PostAsync(url, new FormUrlEncodedContent(form), ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("時間内に応答がありませんでした。", ex); // or it would look as if the user had cancelled
        }
    }

    private static (HttpListener Listener, string RedirectUri) Listen(string host)
    {
        for (var attempt = 0; ; attempt++)
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://{host}:{port}/");
            try
            {
                listener.Start();
                return (listener, $"http://{host}:{port}");
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                listener.Close(); // taken meanwhile
            }
        }
    }

    private static async Task<string> WaitForCodeAsync(HttpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            var context = await listener.GetContextAsync().WaitAsync(ct);
            var query = context.Request.QueryString;

            // Anything else isn't the answer to what was asked here: other programs and web pages
            // can call this, too.
            var isAnswer = query["state"] == state && (query["code"] is not null || query["error"] is not null);
            var code = isAnswer ? query["code"] : null;
            await RespondAsync(context.Response, isAnswer ? 200 : 404,
                code is not null ? "サインインしました。このページを閉じて、メールアプリに戻ってください。" : "サインインできませんでした。メールアプリに戻ってください。");
            if (code is not null)
                return code;
            if (isAnswer)
                throw new InvalidOperationException(query["error"] == "access_denied"
                    ? "サインインがキャンセルされました。"
                    : $"サインインできませんでした: {query["error_description"] ?? query["error"]}");
        }
    }

    private static async Task RespondAsync(HttpListenerResponse response, int status, string text)
    {
        try
        {
            var page = Encoding.UTF8.GetBytes(
                $"<!DOCTYPE html><html lang=\"ja\"><meta charset=\"utf-8\"><title>サインイン</title><body style=\"font-family:sans-serif;margin:3em\">{text}</body></html>");
            response.StatusCode = status;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = page.Length;
            await response.OutputStream.WriteAsync(page);
            response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException)
        {
            // The browser has gone; only the answer matters.
        }
    }

    private static JsonElement ReadClaims(string? idToken)
    {
        if (idToken?.Split('.') is not [_, var payload, _])
            return default;
        try
        {
            payload = payload.Replace('-', '+').Replace('_', '/');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '=')));
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return default;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string RandomText() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
