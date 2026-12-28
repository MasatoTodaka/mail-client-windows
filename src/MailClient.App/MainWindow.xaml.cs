using MailClient.App.Views;
using MailClient.Core.Abstractions;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Compose;
using MailClient.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace MailClient.App;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    public UndoViewModel Undo { get; }

    // Tracked so App can decide whether a new-mail event should become a toast (window in the
    // background) or is already visible to the user (window focused).
    public bool IsWindowActive { get; private set; } = true;

    public MainWindow()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        Undo = App.Services.GetRequiredService<UndoViewModel>();

        InitializeComponent();

        // The warm palette is opaque, so no Mica; the custom title bar blends into the background.
        // Sidebar + list + reading pane stop being usable below roughly this width.
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 1040;
            presenter.PreferredMinimumHeight = 560;
        }

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        App.Services.GetRequiredService<ThemeService>().Register(this);

        // Packaged MSIX tile assets don't reliably drive a running window's own taskbar/title
        // bar icon (that comes from the window's own icon resource), so set it explicitly.
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        Activated += async (_, e) =>
        {
            IsWindowActive = e.WindowActivationState != WindowActivationState.Deactivated;

            // Coming back (notably from the tray after hours hidden) is when a dead or blanked
            // message body would be noticed -- verify it and repair it if needed.
            if (IsWindowActive)
            {
                _ = MessageList.ViewModel.CatchUpIfOlderThanAsync(TimeSpan.FromMinutes(1));
                await ReadingPane.EnsureBodyRenderedAsync();
            }
        };

        // Sender-logo sizing needs the display scale; keep it current across monitor/DPI changes.
        if (Content is FrameworkElement root)
        {
            root.Loaded += (_, _) =>
            {
                SenderLogoRender.Scale = root.XamlRoot.RasterizationScale;
                root.XamlRoot.Changed += (xamlRoot, _) => SenderLogoRender.Scale = xamlRoot.RasterizationScale;
            };
        }

        Sidebar.ViewModel.FolderSelected += async (_, folder) =>
        {
            MessageList.SearchViewModel.Close();
            await MessageList.ViewModel.LoadAsync(folder);
        };
        MessageList.ViewModel.MovesUndone += async (_, _) => await MessageList.SearchViewModel.RefreshAsync();
        MessageList.ViewModel.MessageSelected += async (_, message) => await ReadingPane.ViewModel.LoadAsync(message);
        // A reply that went out marks the original as answered.
        App.Services.GetRequiredService<IOutboxProcessor>().MessageSent += (_, _) =>
            DispatcherQueue.TryEnqueue(async () => await MessageList.ViewModel.RefreshCurrentAsync());
        MessageList.ViewModel.MessagesMoved += (_, ids) =>
        {
            MessageList.SearchViewModel.Remove(ids);
            if (ReadingPane.ViewModel.SelectedMessage is { } open && ids.Contains(open.Id))
                ReadingPane.ViewModel.Close();
        };
        ReadingPane.DeleteRequested += async (_, message) => await MessageList.DeleteAsync([message], goOn: true);
        ReadingPane.ArchiveRequested += async (_, message) =>
            await MessageList.RemoveAndGoOnAsync([message], MessageList.ViewModel.ArchiveAsync);
        RootGrid.KeyDown += OnKeyDown;
        ReadingPane.ViewModel.MessageStateChanged += async (_, _) => await MessageList.ViewModel.RefreshCurrentAsync();
    }

    // Reaches here from anything in this window that didn't use the key itself, except the HTML
    // message body, which keeps the keyboard to itself while it has the focus.
    private async void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        static bool IsDown(VirtualKey key) =>
            InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

        bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);
        var isTyping = e.OriginalSource is TextBox or PasswordBox;
        if (IsDown(VirtualKey.Menu) || (isTyping && !ctrl))
            return;

        var list = MessageList.ViewModel;
        var targets = MessageList.TargetsFor(ReadingPane.ViewModel.SelectedMessage);
        Func<Task>? action = (e.Key, ctrl, shift) switch
        {
            (VirtualKey.N, true, false) => Sidebar.OpenNewMessageAsync,
            (VirtualKey.F, true, false) => () => { MessageList.FocusSearch(); return Task.CompletedTask; },
            (VirtualKey.J, false, false) => () => { MessageList.SelectAdjacent(1); return Task.CompletedTask; },
            (VirtualKey.K, false, false) => () => { MessageList.SelectAdjacent(-1); return Task.CompletedTask; },
            (VirtualKey.Z, true, false) when !isTyping && Undo.IsVisible => () => Undo.UndoCommand.ExecuteAsync(null),
            // While typing a search, nothing may happen to the open message.
            _ when isTyping || targets.Count == 0 => null,
            (VirtualKey.Delete, false, false) => () => MessageList.DeleteAsync(targets, goOn: true),
            (VirtualKey.E, true, false) => () => MessageList.RemoveAndGoOnAsync(targets, list.ArchiveAsync),
            (VirtualKey.U, true, false) => () => list.ToggleReadAsync(targets),
            (VirtualKey.G, true, false) => () => list.ToggleFlagAsync(targets),
            _ when targets.Count > 1 => null,
            (VirtualKey.P, true, false) => ReadingPane.PrintAsync,
            (VirtualKey.R, true, false) => () => ReadingPane.OpenComposeAsync(ComposeMode.Reply),
            (VirtualKey.R, true, true) => () => ReadingPane.OpenComposeAsync(ComposeMode.ReplyAll),
            (VirtualKey.F, true, true) => () => ReadingPane.OpenComposeAsync(ComposeMode.Forward),
            _ => null,
        };
        if (action is null)
            return;

        e.Handled = true;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            list.ErrorMessage = $"操作に失敗しました: {ex.Message}";
        }
    }

    private Visibility BoolVisibility(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    // Entry point for toast activation: open the given message in the reading pane.
    public async Task OpenMessageAsync(Guid messageId)
    {
        var messageStore = App.Services.GetRequiredService<IMessageStore>();
        var message = await messageStore.GetByIdAsync(messageId, CancellationToken.None);
        if (message is not null)
            await ReadingPane.ViewModel.LoadAsync(message);
    }
}
