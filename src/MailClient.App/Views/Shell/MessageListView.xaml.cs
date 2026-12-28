using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Search;
using MailClient.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace MailClient.App.Views.Shell;

public sealed partial class MessageListView : UserControl
{
    public MessageListViewModel ViewModel { get; }
    public SearchViewModel SearchViewModel { get; }

    public MessageListView()
    {
        ViewModel = App.Services.GetRequiredService<MessageListViewModel>();
        SearchViewModel = App.Services.GetRequiredService<SearchViewModel>();
        InitializeComponent();
    }

    // Several selected messages (Ctrl/Shift+click) are only there to act on; one is opened.
    private void OnMessageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MessagesList.SelectedItems.Count != 1 || MessagesList.SelectedItems[0] is not MailMessage message)
            return;

        // Down to one because the others were deselected, not because they have left the list.
        var isUsersChoice = e.AddedItems.Count > 0 || e.RemovedItems.OfType<MailMessage>().All(ViewModel.Messages.Contains);
        if (isUsersChoice)
            ViewModel.SelectMessageCommand.Execute(message);
    }

    private IReadOnlyList<MailMessage> SelectedMessages =>
        SearchViewModel.IsSearchActive
            ? ResultsList.SelectedItems.OfType<SearchResult>().Select(r => r.Message).ToList()
            : MessagesList.SelectedItems.OfType<MailMessage>().ToList();

    // Together with what is folded up behind them. A search result stands only for itself.
    private IReadOnlyList<MailMessage> WithConversations(IReadOnlyList<MailMessage> messages) =>
        SearchViewModel.IsSearchActive ? messages : ViewModel.WithConversations(messages);

    private async void OnFilterOpening(object sender, object e) => await SearchViewModel.LoadPlacesAsync();

    // What a shortcut is about: the selection if there are several, otherwise the open message,
    // which needn't be selected (or even listed) here.
    public IReadOnlyList<MailMessage> TargetsFor(MailMessage? openMessage) =>
        SelectedMessages is { Count: > 1 } several ? WithConversations(several) : openMessage is null ? [] : [openMessage];

    public void FocusSearch() => SearchBox.Focus(FocusState.Keyboard);

    public void SelectAdjacent(int step)
    {
        ListView list = SearchViewModel.IsSearchActive ? ResultsList : MessagesList;
        var index = list.SelectedIndex + step;
        if (index >= 0 && index < list.Items.Count)
            Select(list, list.Items[index]);
    }

    private static void Select(ListView list, object item)
    {
        list.SelectedItem = item;
        list.ScrollIntoView(item);
        list.UpdateLayout(); // the row may not exist until it is scrolled to
        (list.ContainerFromItem(item) as Control)?.Focus(FocusState.Programmatic);
    }

    // With the keyboard, one goes on with the next message.
    public async Task RemoveAndGoOnAsync(IReadOnlyList<MailMessage> messages, Func<IReadOnlyList<MailMessage>, Task<bool>> remove)
    {
        var ids = messages.Select(m => m.Id).ToHashSet();
        if (SearchViewModel.IsSearchActive)
        {
            var next = MessageListViewModel.Neighbor(SearchViewModel.Results, r => ids.Contains(r.Message.Id));
            if (await remove(messages) && next is not null && SearchViewModel.Results.Contains(next))
                Select(ResultsList, next);
        }
        else
        {
            // By id: the refresh may have replaced the instance.
            var next = MessageListViewModel.Neighbor(ViewModel.Messages, m => ids.Contains(m.Id))?.Id;
            if (await remove(messages) && ViewModel.Messages.FirstOrDefault(m => m.Id == next) is { } item)
                Select(MessagesList, item);
        }
    }

    // A search hit opens in the reading pane through the same MessageSelected path a normal
    // folder-list click uses.
    private void OnSearchResultSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItems.Count != 1 || ResultsList.SelectedItems[0] is not SearchResult result)
            return;

        var isUsersChoice = e.AddedItems.Count > 0 || e.RemovedItems.OfType<SearchResult>().All(SearchViewModel.Results.Contains);
        if (isUsersChoice)
            ViewModel.SelectMessageCommand.Execute(result.Message);
    }

    public static Thickness RowMargin(bool isConversationChild) => new(isConversationChild ? 28 : 0, 0, 0, 0);

    private async void OnToggleConversationClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MailMessage message })
            await ViewModel.ToggleConversationAsync(message);
    }

    private Visibility EmptyTrashVisibility(bool isTrash, bool isSearchActive) =>
        isTrash && !isSearchActive ? Visibility.Visible : Visibility.Collapsed;

    private Visibility FolderHeaderVisibility(bool isSearchActive) =>
        isSearchActive ? Visibility.Collapsed : Visibility.Visible;

    // ContextRequested (not RightTapped) so this also responds to keyboard invocation
    // (Shift+F10 / the Menu key) and screen readers, not just pointer right-click.
    private void OnMessageContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not FrameworkElement element
            || (element.DataContext as MailMessage ?? (element.DataContext as SearchResult)?.Message) is not { } message)
            return;

        IReadOnlyList<MailMessage> messages = SelectedMessages;
        if (messages.Count < 2 || !messages.Contains(message))
        {
            if (element.DataContext is SearchResult)
                ResultsList.SelectedItem = element.DataContext;
            else
                MessagesList.SelectedItem = message;
            messages = [message];
        }

        messages = WithConversations(messages);
        var menu = new MenuFlyout();
        var count = messages.Count > 1 ? $" ({messages.Count}件)" : string.Empty;

        var flagItem = new MenuFlyoutItem { Text = MessageListViewModel.WouldFlag(messages) ? "フラグを付ける" : "フラグを外す" };
        flagItem.Click += async (_, _) => await ViewModel.ToggleFlagAsync(messages);
        menu.Items.Add(flagItem);

        var readItem = new MenuFlyoutItem { Text = MessageListViewModel.WouldMarkRead(messages) ? "既読にする" : "未読にする" };
        readItem.Click += async (_, _) => await ViewModel.ToggleReadAsync(messages);
        menu.Items.Add(readItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        // Starts disabled/empty and is populated once the (async, DB-backed) folder list comes
        // back — shows synchronously below so it isn't racing the ListView's virtualized
        // containers being recycled out from under a stale element reference while it awaits.
        var moveSubItem = new MenuFlyoutSubItem { Text = "移動" + count, IsEnabled = false };
        menu.Items.Add(moveSubItem);

        var archiveItem = new MenuFlyoutItem { Text = "アーカイブ" + count };
        archiveItem.Click += async (_, _) => await ViewModel.ArchiveAsync(messages);
        menu.Items.Add(archiveItem);

        var junkItem = new MenuFlyoutItem { Text = "迷惑メールにする" + count, IsEnabled = false };
        menu.Items.Add(junkItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem { Text = "削除" + count };
        deleteItem.Click += async (_, _) => await DeleteAsync(messages, goOn: false);
        menu.Items.Add(deleteItem);

        if (e.TryGetPosition(element, out var point))
            menu.ShowAt(element, point);
        else
            menu.ShowAt(element);

        _ = PopulateMenuAsync(moveSubItem, junkItem, deleteItem, messages, count);
    }

    private bool _isAsking;

    // To the trash, or for good if they are in there already. goOn: open the next message then.
    public async Task DeleteAsync(IReadOnlyList<MailMessage> messages, bool goOn)
    {
        if (messages.Count == 0 || _isAsking)
            return;

        Func<IReadOnlyList<MailMessage>, Task<bool>> delete = ViewModel.DeleteAsync;
        if (await ViewModel.GetCommonUseAsync(messages) == MailFolderSpecialUse.Trash)
        {
            var what = messages.Count == 1 ? $"「{messages[0].Subject}」" : $"{messages.Count}件のメール";
            if (!await ConfirmAsync("完全に削除しますか？", $"{what}をサーバーからも削除します。元に戻せません。", "完全に削除"))
                return;
            delete = ViewModel.DeletePermanentlyAsync;
        }

        if (goOn)
            await RemoveAndGoOnAsync(messages, delete);
        else
            await delete(messages);
    }

    private async void OnEmptyTrashClick(object sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync("ゴミ箱を空にしますか？", "ゴミ箱のメールを、ここに表示されていない古いものも含めて、サーバーからすべて削除します。元に戻せません。", "空にする"))
            await ViewModel.EmptyTrashCommand.ExecuteAsync(null);
    }

    private async Task<bool> ConfirmAsync(string title, string text, string yes)
    {
        if (_isAsking)
            return false; // only one dialog can be open

        _isAsking = true;
        try
        {
            return await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = yes,
                CloseButtonText = "キャンセル",
                DefaultButton = ContentDialogButton.Close,
            }.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _isAsking = false;
        }
    }

    // What depends on the folder the messages are in, which has to be looked up first.
    private async Task PopulateMenuAsync(
        MenuFlyoutSubItem moveSubItem, MenuFlyoutItem junkItem, MenuFlyoutItem deleteItem, IReadOnlyList<MailMessage> messages, string count)
    {
        var use = await ViewModel.GetCommonUseAsync(messages);
        if (use == MailFolderSpecialUse.Trash)
            deleteItem.Text = "完全に削除" + count;
        var isJunk = use == MailFolderSpecialUse.Junk;
        if (isJunk)
            junkItem.Text = "迷惑メールではない" + count;
        junkItem.Click += async (_, _) => await ViewModel.SetJunkAsync(messages, !isJunk);
        junkItem.IsEnabled = true;

        var targets = await ViewModel.GetMoveTargetFoldersAsync(messages);
        foreach (var target in targets)
        {
            var targetItem = new MenuFlyoutItem { Text = target.DisplayName };
            targetItem.Click += async (_, _) => await ViewModel.MoveAsync(messages, target);
            moveSubItem.Items.Add(targetItem);
        }
        moveSubItem.IsEnabled = targets.Count > 0;
    }
}
