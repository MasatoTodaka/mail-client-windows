using MailClient.App.Views.AccountSetup;
using MailClient.App.Views.Rules;
using MailClient.Core.Models;
using MailClient.ViewModels.AccountSetup;
using MailClient.ViewModels.Rules;
using MailClient.ViewModels.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MailClient.App.Views.Settings;

public sealed partial class SettingsWindow : Window
{
    public SettingsViewModel ViewModel { get; }

    public SettingsWindow(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        App.Services.GetRequiredService<ThemeService>().Register(this);

        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();

        _ = ViewModel.LoadCommand.ExecuteAsync(null);
    }

    private async void OnAddAccountClick(object sender, RoutedEventArgs e)
    {
        var dialogViewModel = App.Services.GetRequiredService<AddAccountViewModel>();
        var dialog = new AddAccountDialog(dialogViewModel)
        {
            XamlRoot = Content.XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            await ViewModel.LoadCommand.ExecuteAsync(null);
            ViewModel.NotifyAccountAdded();
        }
    }

    private Visibility AnyVisibility(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnRemoveImageSenderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string address })
            ViewModel.RemoveImageSenderCommand.Execute(address);
    }

    private async void OnEditAccountClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Account account })
            return;

        await ViewModel.SignatureSaved;
        var dialogViewModel = App.Services.GetRequiredService<AddAccountViewModel>();
        dialogViewModel.Edit(account);
        if (await new AddAccountDialog(dialogViewModel) { XamlRoot = Content.XamlRoot }.ShowAsync() != ContentDialogResult.Primary)
            return;

        await ViewModel.LoadCommand.ExecuteAsync(null);
        await ViewModel.NotifyAccountEditedAsync(account.Id);
    }

    private async void OnDeleteAccountClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Account account })
            return;

        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "アカウントを削除しますか？",
            Content = $"{account.DisplayName} ({account.EmailAddress}) をこのアプリから削除します。ローカルに保存されたメールも削除されます。",
            PrimaryButtonText = "完全に削除",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await confirm.ShowAsync() == ContentDialogResult.Primary)
            await ViewModel.DeleteAccountCommand.ExecuteAsync(account);
    }

    private async void OnSignatureTextChanged(object sender, TextChangedEventArgs e)
    {
        // The TextBox separates lines with a bare CR.
        if (sender is TextBox { Tag: Account account } box)
            await ViewModel.SetSignatureAsync(account, box.Text.ReplaceLineEndings("\n"));
    }

    private void OnManageTemplatesClick(object sender, RoutedEventArgs e) =>
        new Compose.TemplatesWindow(App.Services.GetRequiredService<ViewModels.Compose.TemplatesViewModel>()).Activate();

    private void OnManageRulesClick(object sender, RoutedEventArgs e)
    {
        var rulesViewModel = App.Services.GetRequiredService<RulesViewModel>();
        var rulesWindow = new RulesWindow(rulesViewModel);
        rulesWindow.Activate();
    }
}
