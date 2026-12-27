using MailClient.App.Views;
using MailClient.Core.Abstractions;
using MailClient.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MailClient.App;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    // Tracked so App can decide whether a new-mail event should become a toast (window in the
    // background) or is already visible to the user (window focused).
    public bool IsWindowActive { get; private set; } = true;

    public MainWindow()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();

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

        Sidebar.ViewModel.FolderSelected += async (_, folder) => await MessageList.ViewModel.LoadAsync(folder);
        MessageList.ViewModel.MessageSelected += async (_, message) => await ReadingPane.ViewModel.LoadAsync(message);
        // A reply that went out marks the original as answered.
        App.Services.GetRequiredService<IOutboxProcessor>().MessageSent += (_, _) =>
            DispatcherQueue.TryEnqueue(async () => await MessageList.ViewModel.RefreshCurrentAsync());
        ReadingPane.ViewModel.MessageStateChanged += async (_, _) => await MessageList.ViewModel.RefreshCurrentAsync();
    }

    // Entry point for toast activation: open the given message in the reading pane.
    public async Task OpenMessageAsync(Guid messageId)
    {
        var messageStore = App.Services.GetRequiredService<IMessageStore>();
        var message = await messageStore.GetByIdAsync(messageId, CancellationToken.None);
        if (message is not null)
            await ReadingPane.ViewModel.LoadAsync(message);
    }
}
