using MailClient.App.Views.Shell;
using MailClient.ViewModels.Compose;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MailClient.App.Views.Compose;

public sealed partial class ComposeWindow : Window
{
    public ComposeViewModel ViewModel { get; }

    public ComposeWindow(ComposeViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        App.Services.GetRequiredService<ThemeService>().Register(this);

        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ComposeViewModel.IsQueued) && ViewModel.IsQueued)
                Close();
        };
    }

    private async void OnAttachClick(object sender, RoutedEventArgs e)
    {
        try
        {
            ViewModel.AddFiles(await AttachmentFiles.PickAsync(AppWindow.Id));
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"ファイルを添付できませんでした: {ex.Message}";
        }
    }

    private void OnRemoveAttachmentClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ComposeAttachment attachment })
            ViewModel.RemoveAttachmentCommand.Execute(attachment);
    }

    private string TotalText(long bytes) =>
        $"合計 {AttachmentFiles.FormatSize(bytes)}（{ComposeViewModel.MaxAttachmentBytes / 1_000_000} MB まで）";

    private Visibility AttachmentsVisibility(int count) => count == 0 ? Visibility.Collapsed : Visibility.Visible;

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private Visibility ErrorMessageVisibility(string? errorMessage) =>
        string.IsNullOrEmpty(errorMessage) ? Visibility.Collapsed : Visibility.Visible;
}
