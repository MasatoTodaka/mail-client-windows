using MailClient.Core.Models;
using MailClient.ViewModels.Compose;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MailClient.App.Views.Compose;

public sealed partial class OutgoingWindow : Window
{
    private static OutgoingWindow? _open;

    public OutgoingViewModel ViewModel { get; }

    private OutgoingWindow()
    {
        ViewModel = App.Services.GetRequiredService<OutgoingViewModel>();
        InitializeComponent();
        App.Services.GetRequiredService<ThemeService>().Register(this);
        ViewModel.ErrorMessage = null;
        _ = ViewModel.RefreshAsync();
    }

    public static void ShowSingle(string? error = null)
    {
        if (_open is null)
        {
            _open = new OutgoingWindow();
            _open.Closed += (_, _) => _open = null;
        }
        _open.ViewModel.ErrorMessage = error;
        _open.Activate();
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: UnsentItem item })
            ViewModel.RetryCommand.Execute(item);
    }

    private async void OnEditUnsentClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: UnsentItem item } && await ViewModel.EditUnsentAsync(item) is { } draft)
            ComposeWindow.OpenDraft(
                draft, item.IsWaiting ? "編集のため、送信の予約を取り消しました。書き終えたら「送信」か「あとで送信」を押してください。" : null);
    }

    private async void OnDeleteUnsentClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: UnsentItem item } && await ConfirmDeleteAsync("未送信のメールを削除しますか？", item.Subject))
            await ViewModel.DeleteUnsentCommand.ExecuteAsync(item);
    }

    private void OnOpenDraftClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Draft draft })
            ComposeWindow.OpenDraft(draft);
    }

    private async void OnDeleteDraftClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Draft draft })
            return;

        if (ComposeWindow.IsOpen(draft))
            ViewModel.ErrorMessage = "この下書きは開いているため削除できません。先に作成画面を閉じてください。";
        else if (await ConfirmDeleteAsync("下書きを削除しますか？", draft.Subject))
            await ViewModel.DeleteDraftCommand.ExecuteAsync(draft);
    }

    private async Task<bool> ConfirmDeleteAsync(string title, string subject) =>
        await new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = title,
            Content = $"{OutgoingText.Subject(subject)}\n\n削除すると元に戻せません。",
            PrimaryButtonText = "削除",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Close,
        }.ShowAsync() == ContentDialogResult.Primary;

    private Visibility EmptyVisibility(int count) => count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private Visibility TextVisibility(string? text) => string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
}
