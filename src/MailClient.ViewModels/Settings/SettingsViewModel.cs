using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Search;

namespace MailClient.ViewModels.Settings;

// M11: account management (delete) and app-level preferences, reached from the sidebar's gear button.
public sealed partial class SettingsViewModel(
    IAccountStore accountStore,
    ICredentialStore credentialStore,
    IMailSyncService mailSyncService,
    ISettingsStore settingsStore,
    IThemeService themeService,
    BodyDownloader bodyDownloader,
    IProviderSignIn providerSignIn) : ViewModelBase
{
    private bool _isLoadingThemeIndex;
    private bool _isLoadingNotificationsEnabled;
    private bool _isLoadingOtpAutoCopyEnabled;
    private bool _isLoadingShowSenderLogosEnabled;
    private bool _isLoadingDownloadBodiesEnabled;
    private bool _isLoadingQuoteFormattingEnabled;
    private bool _isLoadingUpdateCheckEnabled;

    public ObservableCollection<Account> Accounts { get; } = [];
    public ObservableCollection<string> ImageSenders { get; } = []; // whose images are always loaded

    // Position in the theme picker: 0 = follow system, 1 = light, 2 = dark (the ThemeMode order).
    [ObservableProperty]
    private int _themeIndex;

    [ObservableProperty]
    private bool _notificationsEnabled = true;

    [ObservableProperty]
    private bool _otpAutoCopyEnabled = true;

    [ObservableProperty]
    private bool _showSenderLogosEnabled;

    [ObservableProperty]
    private bool _quoteFormattingEnabled = true;

    [ObservableProperty]
    private bool _downloadBodiesEnabled = true;

    [ObservableProperty]
    private bool _updateCheckEnabled = true;

    [ObservableProperty]
    private string _googleClientId = string.Empty;

    [ObservableProperty]
    private string _googleClientSecret = string.Empty; // only what is typed in; never shown again

    [ObservableProperty]
    private string _googleClientSecretHint = string.Empty;

    [ObservableProperty]
    private string _microsoftClientId = string.Empty;

    [ObservableProperty]
    private string _signInSettingsStatus = string.Empty;

    private async Task LoadSignInSettingsAsync()
    {
        GoogleClientId = await settingsStore.GetSignInClientIdAsync(SignInMethod.Google, CancellationToken.None) ?? string.Empty;
        MicrosoftClientId = await settingsStore.GetSignInClientIdAsync(SignInMethod.Microsoft, CancellationToken.None) ?? string.Empty;
        GoogleClientSecretHint = providerSignIn.HasGoogleClientSecret ? "登録済み（変更する場合だけ入力）" : string.Empty;
    }

    [RelayCommand]
    private async Task SaveSignInSettingsAsync()
    {
        try
        {
            await settingsStore.SetSignInClientIdAsync(SignInMethod.Google, GoogleClientId.Trim(), CancellationToken.None);
            await settingsStore.SetSignInClientIdAsync(SignInMethod.Microsoft, MicrosoftClientId.Trim(), CancellationToken.None);
            if (GoogleClientSecret.Trim() is { Length: > 0 } secret)
                providerSignIn.SaveGoogleClientSecret(secret);
            else if (GoogleClientId.Trim().Length == 0)
                providerSignIn.SaveGoogleClientSecret(string.Empty);
            GoogleClientSecret = string.Empty;
            await LoadSignInSettingsAsync();
            SignInSettingsStatus = "保存しました。";
        }
        catch (Exception ex)
        {
            SignInSettingsStatus = $"保存できませんでした: {ex.Message}";
        }
    }

    // Raised after an account is deleted, so the sidebar can drop it without a full window reopen.
    public event EventHandler<Guid>? AccountDeleted;

    // Raised after an account is added or edited via the dialog, so the sidebar can pick it up without a full window reopen.
    public event EventHandler? AccountAdded;

    // The watcher for new mail still uses the old settings; reconnecting starts a new one.
    public async Task NotifyAccountEditedAsync(Guid accountId)
    {
        await mailSyncService.StopLiveUpdatesAsync(accountId);
        AccountAdded?.Invoke(this, EventArgs.Empty);
    }

    // For the form: signature changes still being written must not be overtaken by it.
    public Task SignatureSaved => _savingSignature;

    public void NotifyAccountAdded() => AccountAdded?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public async Task LoadAsync()
    {
        var accounts = await accountStore.GetAllAsync(CancellationToken.None);
        Accounts.Clear();
        foreach (var account in accounts)
            Accounts.Add(account);

        await LoadSignInSettingsAsync();

        _isLoadingThemeIndex = true;
        ThemeIndex = (int)themeService.Mode;
        _isLoadingThemeIndex = false;

        _isLoadingNotificationsEnabled = true;
        NotificationsEnabled = await settingsStore.GetNotificationsEnabledAsync(CancellationToken.None);
        _isLoadingNotificationsEnabled = false;

        _isLoadingOtpAutoCopyEnabled = true;
        OtpAutoCopyEnabled = await settingsStore.GetOtpAutoCopyEnabledAsync(CancellationToken.None);
        _isLoadingOtpAutoCopyEnabled = false;

        _isLoadingShowSenderLogosEnabled = true;
        ShowSenderLogosEnabled = await settingsStore.GetShowSenderLogosEnabledAsync(CancellationToken.None);
        _isLoadingShowSenderLogosEnabled = false;

        _isLoadingQuoteFormattingEnabled = true;
        QuoteFormattingEnabled = await settingsStore.GetQuoteFormattingEnabledAsync(CancellationToken.None);
        _isLoadingQuoteFormattingEnabled = false;

        _isLoadingDownloadBodiesEnabled = true;
        DownloadBodiesEnabled = await settingsStore.GetDownloadBodiesEnabledAsync(CancellationToken.None);
        _isLoadingDownloadBodiesEnabled = false;

        _isLoadingUpdateCheckEnabled = true;
        UpdateCheckEnabled = await settingsStore.GetUpdateCheckEnabledAsync(CancellationToken.None);
        _isLoadingUpdateCheckEnabled = false;

        ImageSenders.Clear();
        foreach (var address in await settingsStore.GetImageSendersAsync(CancellationToken.None))
            ImageSenders.Add(address);
    }

    private Task _savingSignature = Task.CompletedTask;

    // Called for every keystroke; one after the other, so that the last one wins.
    public Task SetSignatureAsync(Account account, string signature)
    {
        if ((account.Signature ?? string.Empty) == signature)
            return Task.CompletedTask;

        account.Signature = signature.Length == 0 ? null : signature;
        return _savingSignature = SaveAsync(_savingSignature);

        async Task SaveAsync(Task previous)
        {
            await previous;
            try
            {
                await accountStore.SaveAsync(account, CancellationToken.None);
                ErrorMessage = null;
            }
            catch (Exception ex)
            {
                ErrorMessage = $"署名を保存できませんでした: {ex.Message}";
            }
        }
    }

    partial void OnUpdateCheckEnabledChanged(bool value)
    {
        if (!_isLoadingUpdateCheckEnabled)
            _ = settingsStore.SetUpdateCheckEnabledAsync(value, CancellationToken.None);
    }

    [RelayCommand]
    private async Task RemoveImageSenderAsync(string address)
    {
        await settingsStore.SetImageSenderAsync(address, false, CancellationToken.None);
        ImageSenders.Remove(address);
    }

    [RelayCommand]
    private async Task DeleteAccountAsync(Account account)
    {
        await mailSyncService.StopLiveUpdatesAsync(account.Id);
        await accountStore.DeleteAsync(account.Id, CancellationToken.None);
        credentialStore.Remove(account.Id);
        Accounts.Remove(account);
        AccountDeleted?.Invoke(this, account.Id);
    }

    partial void OnThemeIndexChanged(int value)
    {
        // RadioButtons reports -1 while its selection is being rebuilt.
        if (_isLoadingThemeIndex || value is < 0 or > 2)
            return;

        _ = themeService.SetModeAsync((ThemeMode)value, CancellationToken.None);
    }

    partial void OnNotificationsEnabledChanged(bool value)
    {
        if (_isLoadingNotificationsEnabled)
            return; // don't write back the value we just loaded

        _ = settingsStore.SetNotificationsEnabledAsync(value, CancellationToken.None);
    }

    partial void OnOtpAutoCopyEnabledChanged(bool value)
    {
        if (_isLoadingOtpAutoCopyEnabled)
            return;

        _ = settingsStore.SetOtpAutoCopyEnabledAsync(value, CancellationToken.None);
    }

    partial void OnQuoteFormattingEnabledChanged(bool value)
    {
        if (!_isLoadingQuoteFormattingEnabled)
            _ = settingsStore.SetQuoteFormattingEnabledAsync(value, CancellationToken.None);
    }

    partial void OnDownloadBodiesEnabledChanged(bool value)
    {
        if (!_isLoadingDownloadBodiesEnabled)
            _ = ApplyAsync();

        async Task ApplyAsync()
        {
            await settingsStore.SetDownloadBodiesEnabledAsync(value, CancellationToken.None);
            foreach (var account in value ? Accounts.ToList() : [])
                _ = Task.Run(() => bodyDownloader.RunAsync(account.Id, CancellationToken.None));
        }
    }

    partial void OnShowSenderLogosEnabledChanged(bool value)
    {
        if (_isLoadingShowSenderLogosEnabled)
            return;

        _ = settingsStore.SetShowSenderLogosEnabledAsync(value, CancellationToken.None);
    }
}
