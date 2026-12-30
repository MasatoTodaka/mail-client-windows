using MailClient.App.Views.Shell;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Compose;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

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
            if (e.PropertyName != nameof(ComposeViewModel.IsQueued) || !ViewModel.IsQueued)
                return;

            if (ViewModel.QueuedAction is { } action)
                App.Services.GetRequiredService<UndoViewModel>().Offer(
                    action.IsScheduled ? $"{SendTimes.Describe(action.NotBefore!.Value)} に送信します" : "メールを送信します", "取り消す", ComposeViewModel.SendDelay, () => TakeBackAsync(action));
            Close();
        };

        ViewModel.ConfirmWithoutAttachment = async () => await new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "添付を忘れていませんか？",
            Content = "本文に「添付」とありますが、ファイルが添付されていません。",
            PrimaryButtonText = "このまま送信",
            CloseButtonText = "戻る",
            DefaultButton = ContentDialogButton.Close,
        }.ShowAsync() == ContentDialogResult.Primary;

        if (ViewModel.IsFormatted)
            ShowEditor();

        // Also when a text box has already turned the files down.
        RootGrid.AddHandler(UIElement.DragOverEvent, new DragEventHandler(OnDragOver), handledEventsToo: true);
        RootGrid.AddHandler(UIElement.DropEvent, new DragEventHandler(OnDrop), handledEventsToo: true);

        // Only raised for the user closing the window, not for Close().
        AppWindow.Closing += async (_, e) =>
        {
            e.Cancel = true;
            await CloseAfterAskingAsync();
        };
        Closed += (_, _) => _editor?.Close();
        Closed += async (_, _) => await App.Services.GetRequiredService<OutgoingViewModel>().RefreshAsync();
    }

    private RichTextEditor? _editor;

    private async void ShowEditor()
    {
        _editor = new RichTextEditor(ViewModel);
        EditorHost.Children.Add(_editor);
        await _editor.StartAsync();
    }

    private string FormattingText(bool isFormatted) => isFormatted ? "書式を使わない" : "書式を使う";

    private async void OnFormattingClick(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsFormatted)
        {
            ViewModel.StartFormatting();
            ShowEditor();
            return;
        }

        try
        {
            var answer = await new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "書式をなくしますか？",
                Content = "太字などの書式と、本文に入れた画像はなくなります。",
                PrimaryButtonText = "書式をなくす",
                CloseButtonText = "キャンセル",
                DefaultButton = ContentDialogButton.Close,
            }.ShowAsync();
            if (answer != ContentDialogResult.Primary)
                return;

            await ViewModel.StopFormattingAsync();
            _editor?.Close();
            _editor = null;
            EditorHost.Children.Clear();
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"書式をなくせませんでした: {ex.Message}";
        }
    }

    private async void OnTemplatesClick(object sender, RoutedEventArgs e)
    {
        var templates = App.Services.GetRequiredService<TemplatesViewModel>();
        await templates.LoadAsync();
        if (templates.ErrorMessage is { } error)
        {
            ViewModel.ErrorMessage = error;
            return;
        }

        var menu = new MenuFlyout();
        foreach (var template in templates.Templates)
        {
            var item = new MenuFlyoutItem { Text = template.Name };
            item.Click += async (_, _) => await InsertAsync(template.Text);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0)
            menu.Items.Add(new MenuFlyoutSeparator());
        var manage = new MenuFlyoutItem { Text = "定型文を管理..." };
        manage.Click += (_, _) => new TemplatesWindow(templates).Activate();
        menu.Items.Add(manage);
        menu.ShowAt((FrameworkElement)sender);
    }

    private async Task InsertAsync(string text)
    {
        try
        {
            if (_editor is { } editor)
            {
                await editor.InsertAsync(text);
                return;
            }

            var end = BodyBox.SelectionStart + text.Length;
            BodyBox.SelectedText = text;
            BodyBox.Focus(FocusState.Programmatic);
            BodyBox.Select(end, 0);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"定型文を入れられませんでした: {ex.Message}";
        }
    }

    private void OnShowBccClick(object sender, RoutedEventArgs e) => ViewModel.IsBccVisible = true;

    private Visibility HiddenWhen(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return; // e.g. text, which the text boxes deal with themselves

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "添付";
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        e.Handled = true;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<StorageFile>().Select(f => f.Path).Where(p => p.Length > 0).ToList();
            ViewModel.AddFiles(paths);
            if (paths.Count < items.Count)
                ViewModel.ErrorMessage ??= "フォルダなど、ファイルでないものは添付できません。";
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"添付できませんでした: {ex.Message}";
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnScheduleOpening(object sender, object e)
    {
        SuggestedTimes.Children.Clear();
        foreach (var suggestion in SendTimes.Suggest(DateTime.Now))
        {
            var button = new Button { Content = suggestion.Text, HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += (_, _) => Schedule(suggestion.Time);
            SuggestedTimes.Children.Add(button);
        }

        var next = DateTime.Now.AddHours(1);
        ScheduleDate.MinDate = DateTimeOffset.Now.Date;
        ScheduleDate.Date = new DateTimeOffset(next.Date);
        ScheduleTime.Time = TimeSpan.FromHours(next.Hour);
    }

    private void OnScheduleClick(object sender, RoutedEventArgs e)
    {
        if (ScheduleDate.Date is { } date)
            Schedule(new DateTimeOffset(date.LocalDateTime.Date + ScheduleTime.Time));
    }

    private void Schedule(DateTimeOffset time)
    {
        ScheduleFlyout.Hide();
        ViewModel.ScheduleCommand.Execute(time);
    }

    private static async Task TakeBackAsync(OutboxAction action)
    {
        var outgoing = App.Services.GetRequiredService<OutgoingViewModel>();
        if (await outgoing.EditUnsentAsync(new UnsentItem(action, string.Empty, string.Empty)) is { } draft)
            OpenDraft(draft);
        else
            OutgoingWindow.ShowSingle(outgoing.ErrorMessage);
    }

    // For a message that isn't based on another one.
    public static async Task OpenNewAsync(Guid? accountId, MailtoLink? link = null)
    {
        var viewModel = App.Services.GetRequiredService<ComposeViewModel>();
        await viewModel.PrepareNewAsync(accountId, link);
        new ComposeWindow(viewModel).Activate();
    }

    private static readonly Dictionary<Guid, ComposeWindow> OpenDrafts = [];

    public static void OpenDraft(Draft draft, string? notice = null)
    {
        // Two windows on the same draft would overwrite each other's changes.
        if (OpenDrafts.TryGetValue(draft.Id, out var open))
        {
            open.Activate();
            return;
        }

        var viewModel = App.Services.GetRequiredService<ComposeViewModel>();
        viewModel.Open(draft);
        viewModel.ErrorMessage ??= notice;
        var window = OpenDrafts[draft.Id] = new ComposeWindow(viewModel);
        window.Closed += (_, _) => OpenDrafts.Remove(draft.Id);
        window.Activate();
    }

    public static bool IsOpen(Draft draft) => OpenDrafts.ContainsKey(draft.Id);

    private bool _isAsking;

    private async Task CloseAfterAskingAsync()
    {
        if (_isAsking || ViewModel.IsBusy) // about to be sent
            return;

        _isAsking = true;
        try
        {
            try
            {
                if (ViewModel.UpdateFromEditor is { } update)
                    await update();
            }
            catch
            {
                // The editor doesn't answer; what it last reported will have to do.
            }
            if (!ViewModel.HasChanges)
            {
                await ViewModel.CloseUnchangedAsync();
                Close();
                return;
            }

            var answer = await new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "下書きに保存しますか？",
                Content = "保存すると、メイン画面の「下書き・未送信」から続きを書けます。",
                PrimaryButtonText = "保存",
                SecondaryButtonText = "破棄",
                CloseButtonText = "書き続ける",
                DefaultButton = ContentDialogButton.Primary,
            }.ShowAsync();

            if (answer == ContentDialogResult.Primary)
                await ViewModel.SaveAndCloseAsync();
            else if (answer == ContentDialogResult.Secondary)
                await ViewModel.DiscardAsync();
            else
                return;
            Close();
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"下書きを保存できませんでした: {ex.Message}";
        }
        finally
        {
            _isAsking = false;
        }
    }

    // "Preview", as the text box would otherwise take it for a new line.
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter ||
            !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down))
            return;

        e.Handled = true;
        if (ViewModel.SendCommand.CanExecute(null))
            ViewModel.SendCommand.Execute(null);
    }

    private async void OnRecipientTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e)
    {
        if (e.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
            return;

        var text = sender.Text;
        var suggestions = await ViewModel.SuggestRecipientsAsync(text);
        if (sender.Text == text)
            sender.ItemsSource = suggestions;
    }

    private void OnRecipientSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs e)
    {
        if (e.ChosenSuggestion is not Contact contact)
            return;

        sender.Text = RecipientText.Complete(sender.Text, contact.Address);
        sender.ItemsSource = null;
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

    private async void OnCancelClick(object sender, RoutedEventArgs e) => await CloseAfterAskingAsync();

    private Visibility ErrorMessageVisibility(string? errorMessage) =>
        string.IsNullOrEmpty(errorMessage) ? Visibility.Collapsed : Visibility.Visible;
}
