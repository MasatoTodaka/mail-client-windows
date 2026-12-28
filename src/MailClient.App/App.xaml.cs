using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Compose;
using MailClient.ViewModels.Search;
using MailClient.Core.Text;
using MailClient.Data;
using MailClient.Infrastructure;
using MailClient.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MailClient.App;

public partial class App : Application
{
    private readonly IHost _host;
    private MainWindow? _mainWindow;
    private TaskbarIcon? _trayIcon;

    public static IServiceProvider Services { get; private set; } = null!;

    public App()
    {
        InitializeComponent();

        _host = Host.CreateDefaultBuilder()
            .ConfigureServices((_, services) =>
            {
                services.AddMailClientServices();

                // Windows-only services are registered here, not in MailClient.Infrastructure,
                // because only this project (net8.0-windows) can see MailClient.Platform.
                services.AddSingleton<ICredentialStore, CredentialLockerStore>();
                services.AddSingleton<INotificationService, AppNotificationService>();
                services.AddSingleton<IClipboardService, ClipboardService>();
                services.AddSingleton<ThemeService>();
                services.AddSingleton<IThemeService>(sp => sp.GetRequiredService<ThemeService>());

                // Captured lazily: first resolution happens during MainWindow's construction in
                // OnLaunched, which runs on the UI thread, so GetForCurrentThread() returns the
                // app's one-and-only UI dispatcher queue.
                services.AddSingleton<IUiDispatcher>(_ =>
                    new DispatcherQueueUiDispatcher(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()));
            })
            .Build();

        Services = _host.Services;

        // A real path other apps can open files from, unlike the redirected LocalApplicationData.
        // Being temporary, Windows may clean it up; attachments are simply downloaded again.
        Services.GetRequiredService<AppDataPaths>().AttachmentsDirectory =
            Path.Combine(Windows.Storage.ApplicationData.Current.TemporaryFolder.Path, "Attachments");
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        await Services.GetRequiredService<MailDbContext>().MigrateAsync();

        // Loaded before the window exists so it opens in the right theme instead of flashing the
        // wrong one first.
        await Services.GetRequiredService<ThemeService>().InitializeAsync();

        _mainWindow = new MainWindow();
        _mainWindow.Activate();
        _mainWindow.Closed += OnMainWindowClosed;

        // Kicked off only after the window is up: this used to run (and re-read every cached
        // body file) before the window was even created, on every launch.
        _ = Task.Run(async () =>
        {
            await BackfillMojibakeOnceAsync();
            try
            {
                await Services.GetRequiredService<BodyIndexer>().IndexMissingAsync(CancellationToken.None);
            }
            catch
            {
                // Goes on where it stopped with the next launch.
            }
        });

        // From here on it runs after every sync.
        Services.GetRequiredService<BodyDownloader>().IsMetered = () =>
            Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost().NetworkCostType
                is Windows.Networking.Connectivity.NetworkCostType.Fixed or Windows.Networking.Connectivity.NetworkCostType.Variable;

        SetUpTrayIcon();

        _ = Task.Run(async () =>
        {
            try
            {
                await Services.GetRequiredService<OutgoingViewModel>().ResumeAsync();
            }
            catch
            {
                // Tried again once an account is connected.
            }
        });

        var version = Windows.ApplicationModel.Package.Current.Id.Version;
        _ = Services.GetRequiredService<UpdateViewModel>().WatchAsync(
            new Version(version.Major, version.Minor, version.Build, version.Revision), CancellationToken.None);

        // Notifications are best-effort: a failure to register must never take the app down,
        // so this whole block sits after window creation and inside its own try.
        try
        {
            var notifications = Services.GetRequiredService<INotificationService>();
            notifications.Register();

            // New mail (from M8's IDLE/polling watchers) becomes a toast while the window isn't
            // in the foreground; clicking the toast brings the window up on that message.
            var syncService = Services.GetRequiredService<IMailSyncService>();
            var accountStore = Services.GetRequiredService<IAccountStore>();
            var settingsStore = Services.GetRequiredService<ISettingsStore>();
            syncService.MessageArrived += async (_, e) =>
            {
                try
                {
                    if (_mainWindow is null || _mainWindow.IsWindowActive)
                        return;

                    if (!await settingsStore.GetNotificationsEnabledAsync(CancellationToken.None))
                        return;

                    var account = await accountStore.GetByIdAsync(e.Message.AccountId, CancellationToken.None);
                    if (account is not null)
                        notifications.ShowNewMailNotification(e.Message, account);
                }
                catch
                {
                    // A failed toast is not worth disturbing sync for.
                }
            };

            Services.GetRequiredService<IOutboxProcessor>().SendFailed += async (_, e) =>
            {
                try
                {
                    // The sidebar shows it in any case.
                    if (await settingsStore.GetNotificationsEnabledAsync(CancellationToken.None))
                        notifications.ShowSendFailedNotification(e.Error, e.WillRetry);
                }
                catch
                {
                    // Same as above.
                }
            };

            notifications.NotificationInvoked += (_, messageId) =>
            {
                // Toast activation can arrive on a non-UI thread — marshal onto the window's queue.
                _mainWindow?.DispatcherQueue.TryEnqueue(async () =>
                {
                    _mainWindow.Activate();
                    await _mainWindow.OpenMessageAsync(messageId);
                });
            };
        }
        catch
        {
            // Notifications are a nice-to-have; a registration failure must not take the app down.
        }

        // OTP auto-copy: runs regardless of whether the window is active (unlike the new-mail
        // toast above) — the user may well be sitting in the app when the code arrives and still
        // want it on the clipboard to paste elsewhere.
        try
        {
            var syncService = Services.GetRequiredService<IMailSyncService>();
            var folderStore = Services.GetRequiredService<IFolderStore>();
            var accountStore = Services.GetRequiredService<IAccountStore>();
            var credentialStore = Services.GetRequiredService<ICredentialStore>();
            var imapClientFactory = Services.GetRequiredService<Func<IImapAccountClient>>();
            var settingsStore = Services.GetRequiredService<ISettingsStore>();
            var clipboard = Services.GetRequiredService<IClipboardService>();
            var uiDispatcher = Services.GetRequiredService<IUiDispatcher>();
            var notifications = Services.GetRequiredService<INotificationService>();

            syncService.MessageArrived += async (_, e) =>
            {
                try
                {
                    if (!await settingsStore.GetOtpAutoCopyEnabledAsync(CancellationToken.None))
                        return;

                    // Cheap check first: many senders put the code in the subject too, which
                    // avoids an extra IMAP round trip for those.
                    var code = OtpCodeDetector.TryExtract(e.Message.Subject, null);

                    if (code is null)
                    {
                        var folder = await folderStore.GetByIdAsync(e.Message.FolderId, CancellationToken.None);
                        var account = await accountStore.GetByIdAsync(e.Message.AccountId, CancellationToken.None);
                        var password = account is null ? null : credentialStore.GetImapPassword(account.Id);
                        if (folder?.ImapFullName is null || account is null || password is null)
                            return;

                        using var client = imapClientFactory();
                        await client.ConnectAsync(account, password, CancellationToken.None);
                        var body = await client.FetchBodyAsync(folder.ImapFullName, e.Message.Uid, CancellationToken.None);
                        await client.DisconnectAsync();

                        var bodyText = body.Text ?? (body.Html is null ? null : StripHtmlTags(body.Html));
                        code = OtpCodeDetector.TryExtract(e.Message.Subject, bodyText);
                    }

                    if (code is null)
                        return;

                    uiDispatcher.Post(() =>
                    {
                        clipboard.SetText(code);
                        try
                        {
                            notifications.ShowOtpCopiedNotification();
                        }
                        catch
                        {
                            // A failed toast is not worth losing the clipboard copy over.
                        }
                    });
                }
                catch
                {
                    // Best-effort: OTP detection must never disturb sync.
                }
            };
        }
        catch
        {
            // Best-effort feature; must not take the app down.
        }

        // Mail rules: files new mail into a folder automatically per the sender/subject rules
        // the user configured. Runs regardless of window focus, same reasoning as OTP auto-copy.
        try
        {
            var syncService = Services.GetRequiredService<IMailSyncService>();
            var ruleEngine = Services.GetRequiredService<IMailRuleEngine>();
            syncService.MessageArrived += async (_, e) =>
            {
                try
                {
                    await ruleEngine.TryApplyAsync(e.Message, CancellationToken.None);
                }
                catch
                {
                    // Best-effort: a failed rule application must never disturb sync.
                }
            };
        }
        catch
        {
            // Best-effort feature; must not take the app down.
        }
    }

    // Re-decodes any subject or cached body file that predates MojibakeFixer. Everything fetched
    // since is fixed at fetch time, so this only needs to succeed once per database; the flag is
    // set only after a full clean pass, so an interrupted or failed run is retried next launch.
    private static async Task BackfillMojibakeOnceAsync()
    {
        try
        {
            var settingsStore = Services.GetRequiredService<ISettingsStore>();
            if (await settingsStore.GetMojibakeBackfillCompleteAsync(CancellationToken.None))
                return;

            var messageStore = Services.GetRequiredService<IMessageStore>();
            await messageStore.FixMojibakeSubjectsAsync(CancellationToken.None);

            foreach (var message in await messageStore.GetDownloadedBodyMessagesAsync(CancellationToken.None))
            {
                if (message.BodyTextPath is { } textPath && File.Exists(textPath))
                {
                    var text = await File.ReadAllTextAsync(textPath);
                    var fixedText = MojibakeFixer.Fix(text);
                    if (fixedText != text)
                        await File.WriteAllTextAsync(textPath, fixedText);
                }

                if (message.BodyHtmlPath is { } htmlPath && File.Exists(htmlPath))
                {
                    var html = await File.ReadAllTextAsync(htmlPath);
                    var fixedHtml = MojibakeFixer.Fix(html);
                    if (fixedHtml != html)
                        await File.WriteAllTextAsync(htmlPath, fixedHtml);
                }
            }

            await settingsStore.SetMojibakeBackfillCompleteAsync(CancellationToken.None);
        }
        catch
        {
            // Best-effort cleanup; must never disturb the running app.
        }
    }

    // Closing the window (X button) hides it instead of exiting, so background sync (IMAP IDLE,
    // OTP auto-copy, mail rules) keeps running via the tray icon. The tray's "終了" exits via
    // Environment.Exit(0) directly (see ExitApp), which never goes through Window.Close() at all,
    // so this handler only ever runs for the X button.
    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        args.Handled = true;
        _mainWindow?.AppWindow.Hide();
    }

    private void SetUpTrayIcon()
    {
        _trayIcon = new TaskbarIcon
        {
            Icon = new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")),
            ToolTipText = "Mail Client",
            LeftClickCommand = new RelayCommand(ShowMainWindow),
        };

        // Command, not the Click event: H.NotifyIcon's default ContextMenuMode (PopupMenu) shows
        // the flyout's items as a native Win32 popup, not a real WinUI-rendered MenuFlyout -- the
        // items apparently never go through WinUI's normal input pipeline that raises Click, which
        // is why "終了" never fired despite the menu itself opening and closing normally.
        // LeftClickCommand (already Command-based) has worked all along, so switching both items to
        // Command instead of Click matches the API shape that's actually confirmed to work here.
        var openItem = new MenuFlyoutItem { Text = "開く", Command = new RelayCommand(ShowMainWindow) };
        var exitItem = new MenuFlyoutItem { Text = "終了", Command = new RelayCommand(ExitApp) };

        var menu = new MenuFlyout();
        menu.Items.Add(openItem);
        menu.Items.Add(exitItem);
        _trayIcon.ContextFlyout = menu;

        _trayIcon.ForceCreate();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
            return;

        _mainWindow.AppWindow.Show();
        _mainWindow.Activate();
    }

    private async void ExitApp()
    {
        // Diagnostic only: Environment.Exit(0) placed first (with nothing else required to
        // succeed first) still didn't kill the process per user report, which is only explicable
        // by either (a) this method never actually running, or (b) Environment.Exit(0)'s orderly
        // shutdown (ProcessExit handlers, finalizers) itself hanging. This marker file answers (a)
        // without needing the user to check anything -- if it's missing after another failed
        // report, the click isn't reaching this method at all.
        try
        {
            var appDataPaths = Services.GetRequiredService<AppDataPaths>();
            File.WriteAllText(Path.Combine(appDataPaths.RootDirectory, "exit-clicked.txt"), DateTimeOffset.Now.ToString("o"));
        }
        catch
        {
            // Best-effort diagnostic; must not block the actual exit below.
        }

        // A message sent moments ago is still being held back; without this it would only go out with
        // the next start.
        try
        {
            _mainWindow?.AppWindow.Hide();
            await Task.Run(() => Services.GetRequiredService<OutgoingViewModel>().SendHeldAsync()).WaitAsync(TimeSpan.FromMinutes(1));
        }
        catch
        {
            // Still queued.
        }

        // Process.Kill() is a hard OS-level TerminateProcess call (the same thing Task Manager's
        // "End Task" does) -- unlike Environment.Exit(0), it doesn't run ProcessExit handlers or
        // finalizers first, so nothing managed can hang or delay it.
        Process.GetCurrentProcess().Kill();
    }

    private static string StripHtmlTags(string html) =>
        System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ");
}
