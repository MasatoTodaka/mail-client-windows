using MailClient.ViewModels.Rules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MailClient.App.Views.Rules;

public sealed partial class RulesWindow : Window
{
    public RulesViewModel ViewModel { get; }

    public RulesWindow(RulesViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        App.Services.GetRequiredService<ThemeService>().Register(this);

        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();

        _ = ViewModel.LoadCommand.ExecuteAsync(null);
    }

    private void OnDeleteRuleClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RuleDisplayItem item })
            ViewModel.DeleteRuleCommand.Execute(item);
    }

    private bool? IsChecked(bool value) => value;

    private void SetMarkRead(bool? value) => ViewModel.MarkRead = value == true;

    private void SetMarkFlagged(bool? value) => ViewModel.MarkFlagged = value == true;

    private Visibility EmptyRulesVisibility(int ruleCount) =>
        ruleCount == 0 ? Visibility.Visible : Visibility.Collapsed;

    private Visibility TextVisibility(string? text) =>
        string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
}
