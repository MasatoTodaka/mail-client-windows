using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;

namespace MailClient.ViewModels.AccountSetup;

// Adds an account, or edits one after Edit. Form only, no network round-trip: connecting afterwards
// shows whether the settings are right.
public sealed partial class AddAccountViewModel(IAccountStore accountStore, ICredentialStore credentialStore, IProviderSignIn providerSignIn) : ViewModelBase
{
    public SecurityMode[] SecurityModeOptions { get; } = Enum.GetValues<SecurityMode>();

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private string _emailAddress = string.Empty;

    [ObservableProperty]
    private string _imapHost = string.Empty;

    [ObservableProperty]
    private string _imapPortText = "993";

    [ObservableProperty]
    private SecurityMode _imapSecurity = SecurityMode.SslOnConnect;

    [ObservableProperty]
    private string _imapUsername = string.Empty;

    [ObservableProperty]
    private string _smtpHost = string.Empty;

    [ObservableProperty]
    private string _smtpPortText = "465";

    [ObservableProperty]
    private SecurityMode _smtpSecurity = SecurityMode.SslOnConnect;

    [ObservableProperty]
    private string _smtpUsername = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    // Password unless signed in below.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SignInText))]
    private SignInMethod _signIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignIn))]
    private bool _isSigningIn;

    private string? _signInToken; // to be stored
    private CancellationTokenSource? _signInCts;

    public Func<Uri, Task>? OpenBrowser { get; set; }

    public bool CanSignIn => !IsSigningIn;

    public string SignInText => SignIn switch
    {
        SignInMethod.Password => string.Empty,
        _ when _signInToken is null => $"{SignIn} でサインイン済みです。",
        _ => $"{SignIn}（{EmailAddress}）でサインインしました。「{SaveText}」を押すと完了します。",
    };

    [RelayCommand]
    private Task SignInWithGoogleAsync() => SignInAsync(SignInMethod.Google);

    [RelayCommand]
    private Task SignInWithMicrosoftAsync() => SignInAsync(SignInMethod.Microsoft);

    [RelayCommand]
    private void CancelSignIn() => _signInCts?.Cancel();

    private async Task SignInAsync(SignInMethod provider)
    {
        if (IsSigningIn || OpenBrowser is not { } openBrowser)
            return;

        ErrorMessage = null;
        IsSigningIn = true;
        using var cts = _signInCts = new CancellationTokenSource();
        try
        {
            var result = await providerSignIn.SignInAsync(provider, EmailAddress.Trim(), openBrowser, cts.Token);
            // The mail stored here belongs to the address it had until now.
            if (_editedId is not null && !string.Equals(result.Email, EmailAddress.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                ErrorMessage = $"別のアドレス（{result.Email}）でサインインしています。{EmailAddress} でサインインしてください。";
                return;
            }

            _signInToken = result.Token;
            if (string.IsNullOrWhiteSpace(DisplayName))
                DisplayName = result.Email;
            EmailAddress = ImapUsername = SmtpUsername = result.Email;
            Password = string.Empty;
            (ImapHost, ImapPortText, ImapSecurity) =
                (provider == SignInMethod.Google ? "imap.gmail.com" : "outlook.office365.com", "993", SecurityMode.SslOnConnect);
            (SmtpHost, SmtpPortText, SmtpSecurity) = provider == SignInMethod.Google
                ? ("smtp.gmail.com", "465", SecurityMode.SslOnConnect)
                : (result.IsWork ? "smtp.office365.com" : "smtp-mail.outlook.com", "587", SecurityMode.StartTls);
            SignIn = provider;
            OnPropertyChanged(nameof(SignInText)); // also when signed in again
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = ex is SignInRequiredException ? ex.Message : $"サインインできませんでした: {ex.Message}";
        }
        finally
        {
            _signInCts = null;
            IsSigningIn = false;
        }
    }

    public Guid? SavedAccountId { get; private set; }

    private Guid? _editedId;

    public string Title => _editedId is null ? "アカウントを追加" : "アカウントを編集";
    public string SaveText => _editedId is null ? "追加" : "保存";
    public string PasswordHint => _editedId is null ? string.Empty : "変更しない場合は空のまま";

    public void Edit(Account account)
    {
        _editedId = account.Id;
        SignIn = account.SignIn;
        (DisplayName, EmailAddress) = (account.DisplayName, account.EmailAddress);
        (ImapHost, ImapPortText, ImapSecurity, ImapUsername) =
            (account.ImapHost, account.ImapPort.ToString(), account.ImapSecurity, account.ImapUsername);
        (SmtpHost, SmtpPortText, SmtpSecurity, SmtpUsername) =
            (account.SmtpHost, account.SmtpPort.ToString(), account.SmtpSecurity, account.SmtpUsername);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;

        if (IsSigningIn)
        {
            ErrorMessage = "ブラウザーでのサインインを終えるか、キャンセルしてください。";
            return;
        }

        if (!TryValidate(out var imapPort, out var smtpPort))
            return;

        IsBusy = true;
        try
        {
            // The stored state, as the signature may have been changed since the form was opened.
            var existing = _editedId is { } id ? await accountStore.GetByIdAsync(id, CancellationToken.None) : null;
            if (_editedId is not null && existing is null)
                throw new InvalidOperationException("アカウントが見つかりません。");

            var account = new Account
            {
                Id = existing?.Id ?? Guid.NewGuid(),
                DisplayName = DisplayName.Trim(),
                EmailAddress = EmailAddress.Trim(),
                ImapHost = ImapHost.Trim(),
                ImapPort = imapPort,
                ImapSecurity = ImapSecurity,
                ImapUsername = ImapUsername.Trim(),
                SmtpHost = SmtpHost.Trim(),
                SmtpPort = smtpPort,
                SmtpSecurity = SmtpSecurity,
                SmtpUsername = SmtpUsername.Trim(),
                SignIn = Password.Length > 0 ? SignInMethod.Password : SignIn,
                Signature = existing?.Signature,
                IsEnabled = existing?.IsEnabled ?? true,
                SortOrder = existing?.SortOrder ?? 0,
            };

            await accountStore.SaveAsync(account, CancellationToken.None);
            if (Password.Length > 0)
            {
                credentialStore.SaveImapPassword(account.Id, Password);
                credentialStore.SaveSmtpPassword(account.Id, Password);
            }
            else if (_signInToken is not null)
            {
                credentialStore.SaveSignInToken(account.Id, _signInToken);
            }

            SavedAccountId = account.Id;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"保存に失敗しました: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool TryValidate(out int imapPort, out int smtpPort)
    {
        imapPort = 0;
        smtpPort = 0;

        if (string.IsNullOrWhiteSpace(DisplayName) ||
            string.IsNullOrWhiteSpace(EmailAddress) ||
            string.IsNullOrWhiteSpace(ImapHost) ||
            string.IsNullOrWhiteSpace(ImapUsername) ||
            string.IsNullOrWhiteSpace(SmtpHost) ||
            string.IsNullOrWhiteSpace(SmtpUsername) ||
            (_editedId is null && _signInToken is null && string.IsNullOrWhiteSpace(Password)))
        {
            ErrorMessage = "すべての必須項目を入力してください。";
            return false;
        }

        if (!int.TryParse(ImapPortText, out imapPort) || imapPort is <= 0 or > 65535)
        {
            ErrorMessage = "IMAPポート番号が不正です。";
            return false;
        }

        if (!int.TryParse(SmtpPortText, out smtpPort) || smtpPort is <= 0 or > 65535)
        {
            ErrorMessage = "SMTPポート番号が不正です。";
            return false;
        }

        return true;
    }
}
