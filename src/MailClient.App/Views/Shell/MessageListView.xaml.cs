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
        SearchViewModel.IsSearchActive ? [] : MessagesList.SelectedItems.OfType<MailMessage>().ToList();

    // What a shortcut is about: the selection if there are several, otherwise the open message,
    // which needn't be selected (or even listed) here.
    public IReadOnlyList<MailMessage> TargetsFor(MailMessage? openMessage) =>
        SelectedMessages is { Count: > 1 } several ? several : openMessage is null ? [] : [openMessage];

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
        if (e.AddedItems.FirstOrDefault() is SearchResult result)
            ViewModel.SelectMessageCommand.Execute(result.Message);
    }

    private Visibility FolderHeaderVisibility(bool isSearchActive) =>
        isSearchActive ? Visibility.Collapsed : Visibility.Visible;

    // ContextRequested (not RightTapped) so this also responds to keyboard invocation
    // (Shift+F10 / the Menu key) and screen readers, not just pointer right-click.
    private void OnMessageContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MailMessage message } element)
            return;

        IReadOnlyList<MailMessage> messages = SelectedMessages;
        if (messages.Count < 2 || !messages.Contains(message))
        {
            MessagesList.SelectedItem = message;
            messages = [message];
        }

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

        menu.Items.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem { Text = "削除" + count };
        deleteItem.Click += async (_, _) => await ViewModel.DeleteAsync(messages);
        menu.Items.Add(deleteItem);

        if (e.TryGetPosition(element, out var point))
            menu.ShowAt(element, point);
        else
            menu.ShowAt(element);

        _ = PopulateMoveSubmenuAsync(moveSubItem, messages);
    }

    private async Task PopulateMoveSubmenuAsync(MenuFlyoutSubItem moveSubItem, IReadOnlyList<MailMessage> messages)
    {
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
