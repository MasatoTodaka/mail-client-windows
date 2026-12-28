using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.AccountSetup;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class EditAccountTests
{
    private readonly List<string> _passwords = [];
    private Account? _saved;
    private Account _stored = new()
    {
        Id = Guid.NewGuid(), DisplayName = "d", EmailAddress = "e@x", SortOrder = 3, Signature = "sig",
        ImapHost = "i", ImapPort = 143, ImapSecurity = SecurityMode.StartTls, ImapUsername = "iu",
        SmtpHost = "s", SmtpPort = 25, SmtpSecurity = SecurityMode.None, SmtpUsername = "su",
    };

    private AddAccountViewModel New() => new(
        Stub.Of<IAccountStore>((method, args) =>
        {
            if (method == "GetByIdAsync")
                return Task.FromResult<Account?>(_stored.Id == (Guid)args[0]! ? _stored : null);
            _saved = (Account)args[0]!;
            return Task.CompletedTask;
        }),
        Stub.Of<ICredentialStore>((method, args) =>
        {
            _passwords.Add($"{method} {args[1]}");
            return null;
        }),
        Stub.Of<IProviderSignIn>((_, args) => Task.FromResult(_signedIn!)));

    private SignInResult? _signedIn;

    [Theory]
    [InlineData("")]
    [InlineData("new")]
    public async Task Editing_KeepsWhatIsNotInTheForm(string password)
    {
        var viewModel = New();
        viewModel.Edit(_stored);
        viewModel.ImapHost = "i2";
        viewModel.Password = password;
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Equal(_stored.Id, viewModel.SavedAccountId);
        Assert.Equal((_stored.Id, 3, "sig", "i2", 143, SecurityMode.StartTls, "iu"),
            (_saved!.Id, _saved.SortOrder, _saved.Signature, _saved.ImapHost, _saved.ImapPort, _saved.ImapSecurity, _saved.ImapUsername));
        Assert.Equal(("s", 25, SecurityMode.None, "su", "e@x"),
            (_saved.SmtpHost, _saved.SmtpPort, _saved.SmtpSecurity, _saved.SmtpUsername, _saved.EmailAddress));
        Assert.Equal(password == "" ? [] : ["SaveImapPassword new", "SaveSmtpPassword new"], _passwords);
    }

    [Fact]
    public async Task AnAccountDeletedMeanwhile_IsNotBroughtBack()
    {
        var viewModel = New();
        viewModel.Edit(_stored);
        _stored = New2();
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Null(_saved);
        Assert.NotNull(viewModel.ErrorMessage);
    }

    [Fact]
    public async Task ANewAccount_StillNeedsAPassword()
    {
        var viewModel = New();
        (viewModel.DisplayName, viewModel.EmailAddress, viewModel.ImapHost, viewModel.ImapUsername, viewModel.SmtpHost, viewModel.SmtpUsername) =
            ("d", "e@x", "i", "u", "s", "u");
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Null(_saved);
        viewModel.Password = "p";
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(_saved);
    }

    [Theory]
    [InlineData(false, "smtp-mail.outlook.com")]
    [InlineData(true, "smtp.office365.com")]
    public async Task SigningInAtTheProvider_FillsInTheForm(bool isWork, string smtpHost)
    {
        var viewModel = New();
        viewModel.OpenBrowser = _ => Task.CompletedTask;
        _signedIn = new SignInResult("me@x", "token", isWork);
        await viewModel.SignInWithMicrosoftCommand.ExecuteAsync(null);
        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.Equal((SignInMethod.Microsoft, "me@x", "me@x", "outlook.office365.com", smtpHost, 587),
            (_saved!.SignIn, _saved.EmailAddress, _saved.ImapUsername, _saved.ImapHost, _saved.SmtpHost, _saved.SmtpPort));
        Assert.Equal(["SaveSignInToken token"], _passwords);
    }

    [Fact]
    public async Task SigningInAgain_HasToBeTheSameAddress()
    {
        var viewModel = New();
        viewModel.OpenBrowser = _ => Task.CompletedTask;
        viewModel.Edit(_stored);
        _signedIn = new SignInResult("other@x", "token", false);
        await viewModel.SignInWithGoogleCommand.ExecuteAsync(null);
        Assert.NotNull(viewModel.ErrorMessage);
        Assert.Equal((SignInMethod.Password, "i"), (viewModel.SignIn, viewModel.ImapHost));

        _signedIn = new SignInResult("E@x", "token", false);
        await viewModel.SignInWithGoogleCommand.ExecuteAsync(null);
        viewModel.Password = "typed"; // the user prefers this after all
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Equal(SignInMethod.Password, _saved!.SignIn);
        Assert.Equal(["SaveImapPassword typed", "SaveSmtpPassword typed"], _passwords);
    }

    private static Account New2() => new()
    {
        Id = Guid.NewGuid(), DisplayName = "", EmailAddress = "", ImapHost = "", ImapPort = 1, ImapSecurity = SecurityMode.None,
        ImapUsername = "", SmtpHost = "", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "",
    };
}
