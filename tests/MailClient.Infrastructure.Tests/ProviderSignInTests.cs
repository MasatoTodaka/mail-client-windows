using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Mail.SignIn;
using Xunit;
using Stub = MailClient.Infrastructure.Tests.MovedMessageTests.Stub;

namespace MailClient.Infrastructure.Tests;

public sealed class ProviderSignInTests
{
    private readonly Dictionary<Guid, string> _tokens = [];
    private readonly List<Dictionary<string, string>> _requests = [];
    private Func<Dictionary<string, string>, (HttpStatusCode, string)> _answer = _ => (HttpStatusCode.OK, "{}");
    private readonly ProviderSignIn _signIn;
    private bool _hasClientId = true;

    private static readonly Account Account = new()
    {
        Id = Guid.NewGuid(), DisplayName = "", EmailAddress = "me@x", SignIn = SignInMethod.Microsoft,
        ImapHost = "", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "me@x",
        SmtpHost = "", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "me@x",
    };

    public ProviderSignInTests() => _signIn = new ProviderSignIn(
        Stub.Of<ICredentialStore>((method, args) =>
        {
            if (method.Name == "SaveSignInToken")
                _tokens[(Guid)args[0]!] = (string)args[1]!;
            return method.Name == "GetSignInToken" ? _tokens.GetValueOrDefault((Guid)args[0]!) : null;
        }),
        Stub.Of<ISettingsStore>((_, args) => Task.FromResult<string?>(_hasClientId ? $"client-{args[0]}" : null)),
        new Handler(this));

    private sealed class Handler(ProviderSignInTests test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            var values = form.AllKeys.ToDictionary(k => k!, k => form[k]!);
            test._requests.Add(values);
            var (status, body) = test._answer(values);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private static string IdToken(object claims) => $"h.{Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims)).TrimEnd('=')}.s";

    // What the user's browser does.
    private static async Task<HttpStatusCode> ReturnAsync(Uri authorize, Func<string, string> query)
    {
        var asked = HttpUtility.ParseQueryString(authorize.Query);
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var response = await browser.GetAsync($"{asked["redirect_uri"]}/?{query(asked["state"]!)}");
        return response.StatusCode;
    }

    [Theory]
    [InlineData(SignInMethod.Google, "127.0.0.1", null, false)]
    [InlineData(SignInMethod.Microsoft, "localhost", "9188040d-6c67-4c5b-b112-36a304b66dad", false)]
    [InlineData(SignInMethod.Microsoft, "localhost", "company", true)]
    public async Task SigningIn_AcceptsOnlyTheAnswerToItsOwnRequest(SignInMethod provider, string host, string? tenant, bool isWork)
    {
        _signIn.SaveGoogleClientSecret("secret");
        _answer = _ => (HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            access_token = "a", refresh_token = "r", expires_in = 3600,
            scope = "https://mail.google.com/ https://outlook.office.com/IMAP.AccessAsUser.All",
            id_token = IdToken(new { email = "me@x", tid = tenant }),
        }));
        Uri? opened = null;
        Task? browser = null;
        var result = await _signIn.SignInAsync(provider, "hint@x", address =>
        {
            opened = address;
            browser = Task.Run(async () =>
            {
                Assert.Equal(HttpStatusCode.NotFound, await ReturnAsync(address, _ => "code=forged&state=wrong"));
                Assert.Equal(HttpStatusCode.OK, await ReturnAsync(address, state => $"code=c&state={state}"));
            });
            return Task.CompletedTask;
        }, default).WaitAsync(TimeSpan.FromSeconds(20));
        await browser!;

        Assert.Equal(new SignInResult("me@x", "r", isWork), result);
        var asked = HttpUtility.ParseQueryString(opened!.Query);
        Assert.Equal((host, "hint@x", $"client-{provider}"), (new Uri(asked["redirect_uri"]!).Host, asked["login_hint"], asked["client_id"]));
        var request = Assert.Single(_requests);
        Assert.Equal(("c", asked["redirect_uri"]), (request["code"], request["redirect_uri"]));
        Assert.Equal(provider == SignInMethod.Google ? "secret" : null, request.GetValueOrDefault("client_secret"));
        Assert.Equal(asked["code_challenge"],
            Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(request["code_verifier"]))).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
    }

    [Fact]
    public async Task SigningIn_EndsWhenTheUserRefusesOrGivesUp()
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _signIn.SignInAsync(SignInMethod.Google, null, address =>
        {
            _ = Task.Run(() => ReturnAsync(address, state => $"error=access_denied&state={state}"));
            return Task.CompletedTask;
        }, default).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("キャンセル", refused.Message);

        using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _signIn.SignInAsync(SignInMethod.Google, null, _ => Task.CompletedTask, cts.Token).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task AccessTokens_AreReused_AndRenewed()
    {
        _tokens[Account.Id] = "r1";
        var count = 0;
        _answer = _ => (HttpStatusCode.OK, $$"""{"access_token":"a{{++count}}","refresh_token":"r{{count + 1}}","expires_in":{{(count == 1 ? 3600 : 60)}}}""");

        Assert.Equal(["a1", "a1", "a1"], await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => _signIn.GetAccessTokenAsync(Account, default))));
        Assert.Equal("r2", _tokens[Account.Id]);
        _signIn.ForgetAccessToken(Account.Id);
        Assert.Equal("a2", await _signIn.GetAccessTokenAsync(Account, default)); // about to expire
        Assert.Equal("a3", await _signIn.GetAccessTokenAsync(Account, default));
        Assert.Equal(["r1", "r2", "r3"], _requests.Select(r => r["refresh_token"]));
    }

    [Fact]
    public async Task AMissingClientId_DoesNotSpoilTheSignIn()
    {
        _tokens[Account.Id] = "t";
        _answer = _ => (HttpStatusCode.OK, """{"access_token":"a","expires_in":3600}""");
        _hasClientId = false;
        await Assert.ThrowsAsync<SignInRequiredException>(() => _signIn.GetAccessTokenAsync(Account, default));
        _hasClientId = true;
        Assert.Equal("a", await _signIn.GetAccessTokenAsync(Account, default));
    }

    [Fact]
    public async Task ASignInThatHasEnded_IsNotTriedAgainAndAgain()
    {
        _tokens[Account.Id] = "old";
        _answer = _ => (HttpStatusCode.ServiceUnavailable, "<html>");
        await Assert.ThrowsAsync<HttpRequestException>(() => _signIn.GetAccessTokenAsync(Account, default)); // worth another try

        _answer = _ => (HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAsync<SignInRequiredException>(() => _signIn.GetAccessTokenAsync(Account, default));
        Assert.Equal(2, _requests.Count);

        _tokens[Account.Id] = "new"; // signed in again
        _answer = _ => (HttpStatusCode.OK, """{"access_token":"a","expires_in":3600}""");
        Assert.Equal("a", await _signIn.GetAccessTokenAsync(Account, default));
        Assert.Equal("new", _tokens[Account.Id]);
    }
}
