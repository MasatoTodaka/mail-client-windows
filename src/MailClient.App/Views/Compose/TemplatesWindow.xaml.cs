using MailClient.Core.Models;
using MailClient.ViewModels.Compose;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MailClient.App.Views.Compose;

public sealed partial class TemplatesWindow : Window
{
    public TemplatesViewModel ViewModel { get; }

    public TemplatesWindow(TemplatesViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        App.Services.GetRequiredService<ThemeService>().Register(this);
        _ = ViewModel.LoadAsync();
    }

    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MessageTemplate template })
            ViewModel.Edit(template);
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MessageTemplate template } button)
            return;

        button.IsEnabled = false; // a second dialog can't be shown
        try
        {
            var answer = await new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "定型文を削除しますか？",
                Content = template.Name,
                PrimaryButtonText = "削除",
                CloseButtonText = "キャンセル",
                DefaultButton = ContentDialogButton.Close,
            }.ShowAsync();
            if (answer == ContentDialogResult.Primary)
                await ViewModel.DeleteAsync(template);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private string EditorTitle(bool isEditing) => isEditing ? "定型文を編集" : "新しい定型文を追加";

    private Visibility EmptyVisibility(int count) => count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private Visibility TextVisibility(string? text) => string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
}
