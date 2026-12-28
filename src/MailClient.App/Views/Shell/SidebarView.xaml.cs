using MailClient.App.Views.Compose;
using MailClient.App.Views.Settings;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Compose;
using MailClient.ViewModels.Settings;
using MailClient.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace MailClient.App.Views.Shell;

public sealed partial class SidebarView : UserControl
{
    public SidebarViewModel ViewModel { get; }
    public OutgoingViewModel Outgoing { get; }
    public UpdateViewModel Update { get; }

    public SidebarView()
    {
        ViewModel = App.Services.GetRequiredService<SidebarViewModel>();
        Outgoing = App.Services.GetRequiredService<OutgoingViewModel>();
        Update = App.Services.GetRequiredService<UpdateViewModel>();
        InitializeComponent();

        Loaded += async (_, _) =>
        {
            _ = Outgoing.RefreshAsync();
            await ViewModel.LoadCommand.ExecuteAsync(null);
        };
    }

    private async void OnNewMessageClick(object sender, RoutedEventArgs e) => await OpenNewMessageAsync();

    // From the account whose folder is open.
    public Task OpenNewMessageAsync() => ComposeWindow.OpenNewAsync((_selectedList?.SelectedItem as MailFolder)?.AccountId);

    private void OnOutgoingClick(object sender, RoutedEventArgs e) => OutgoingWindow.ShowSingle();

    private Visibility AnyVisibility(object? value) => value is null ? Visibility.Collapsed : Visibility.Visible;

    private async void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        if (Update.Available is { } release)
            await Windows.System.Launcher.LaunchUriAsync(release.Page);
    }

    private string FailedText(int count) => $"送信できていないメールが{count}通あります";

    // Each account has its own ListView. Only one may hold the selection, or the folder left behind
    // in the other account would stay highlighted and couldn't be opened again by clicking it.
    private ListView? _selectedList;

    private void OnFolderSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.FirstOrDefault() is not MailFolder folder)
            return;

        var list = (ListView)sender;
        if (_selectedList is not null && _selectedList != list)
            _selectedList.SelectedItem = null;
        _selectedList = list;

        ViewModel.SelectFolderCommand.Execute(folder);
    }

    private async void OnNewFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AccountNode node } && await AskForNameAsync("新しいフォルダ", "作成", string.Empty) is { } name)
            await ViewModel.CreateFolderAsync(node, name);
    }

    private void OnFolderContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        // The others have a fixed purpose.
        if (sender is not FrameworkElement { DataContext: MailFolder { SpecialUse: MailFolderSpecialUse.None, ImapFullName: not null } folder } element)
            return;

        var renameItem = new MenuFlyoutItem { Text = "名前を変更" };
        renameItem.Click += async (_, _) =>
        {
            if (await AskForNameAsync("フォルダの名前を変更", "変更", folder.DisplayName) is { } name && name != folder.DisplayName)
                await ViewModel.RenameFolderAsync(folder, name);
        };
        var deleteItem = new MenuFlyoutItem { Text = "削除" };
        deleteItem.Click += async (_, _) =>
        {
            var answer = await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"「{folder.DisplayName}」を削除しますか？",
                Content = new TextBlock
                {
                    Text = "フォルダの中のメールはゴミ箱へ移動します。このフォルダへ移動する仕分けルールも削除します。",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "削除",
                CloseButtonText = "キャンセル",
                DefaultButton = ContentDialogButton.Close,
            }.ShowAsync();
            if (answer == ContentDialogResult.Primary)
                await ViewModel.DeleteFolderAsync(folder);
        };

        var menu = new MenuFlyout { Items = { renameItem, deleteItem } };
        if (e.TryGetPosition(element, out var point))
            menu.ShowAt(element, point);
        else
            menu.ShowAt(element);
    }

    private async Task<string?> AskForNameAsync(string title, string yes, string current)
    {
        var box = new TextBox { Text = current, PlaceholderText = "フォルダ名", MaxLength = 100 };
        box.SelectAll();
        var answer = await new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = box,
            PrimaryButtonText = yes,
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Primary,
        }.ShowAsync();
        return answer == ContentDialogResult.Primary && box.Text.Trim() is { Length: > 0 } name ? name : null;
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AccountNode node })
            ViewModel.RetryCommand.Execute(node);
    }

    // The ListView (bound to an ObservableCollection<MailFolder>) already reorders its own
    // ItemsSource in place when a drag completes — this just persists that new order.
    private void OnFolderDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        if (sender.DataContext is AccountNode node)
            ViewModel.ReorderFoldersCommand.Execute(node);
    }

    private async void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var settingsViewModel = App.Services.GetRequiredService<SettingsViewModel>();
        var settingsWindow = new SettingsWindow(settingsViewModel);
        settingsViewModel.AccountDeleted += async (_, _) => await ViewModel.LoadCommand.ExecuteAsync(null);
        settingsViewModel.AccountAdded += async (_, _) => await ViewModel.LoadCommand.ExecuteAsync(null);
        settingsWindow.Activate();
    }

    private async void OnThemeToggleClick(object sender, RoutedEventArgs e) =>
        await App.Services.GetRequiredService<ThemeService>().ToggleAsync();

    private Visibility EmptyStateVisibility(int accountCount) =>
        accountCount == 0 ? Visibility.Visible : Visibility.Collapsed;

    private Visibility AccountListVisibility(int accountCount) =>
        accountCount == 0 ? Visibility.Collapsed : Visibility.Visible;
}
