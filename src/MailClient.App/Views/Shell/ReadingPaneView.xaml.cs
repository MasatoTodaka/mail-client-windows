using MailClient.App.Views.Compose;
using MailClient.App.Views.Converters;
using MailClient.Core.Models;
using MailClient.ViewModels.Compose;
using MailClient.ViewModels.Shell;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace MailClient.App.Views.Shell;

public sealed partial class ReadingPaneView : UserControl
{
    public ReadingPaneViewModel ViewModel { get; }

    public ReadingPaneView()
    {
        ViewModel = App.Services.GetRequiredService<ReadingPaneViewModel>();
        InitializeComponent();
        ViewModel.Attachments.CollectionChanged += (_, _) => OnAttachmentsChanged();

        // async void by nature: anything thrown here would surface on the UI thread's unhandled
        // exception path, so each branch contains its own failures.
        ViewModel.PropertyChanged += async (_, e) =>
        {
            try
            {
                if (e.PropertyName == nameof(ReadingPaneViewModel.HtmlBody) && ViewModel.HtmlBody is not null)
                    await NavigateAsync(ViewModel.HtmlBody);
                if (e.PropertyName == nameof(ReadingPaneViewModel.SelectedMessage))
                    await UpdateSenderLogoAsync();
            }
            catch (Exception ex)
            {
                LogWebViewEvent($"PropertyChanged handler failed ({e.PropertyName}): {ex}");
            }
        };
    }

    private async Task UpdateSenderLogoAsync()
    {
        var message = ViewModel.SelectedMessage;
        if (message is null)
        {
            ApplySenderLogo(null);
            return;
        }

        var path = await ViewModel.GetSenderLogoPathAsync(message.FromAddress);

        // The user may have moved on to another message while the logo was being fetched.
        if (!ReferenceEquals(ViewModel.SelectedMessage, message))
            return;

        ApplySenderLogo(SenderLogoRender.For(path, SenderLogoRender.ReadingPaneAvatarDip));
    }

    private void ApplySenderLogo(SenderLogoRender.Info? info)
    {
        // info is null for "no logo" and for "logo too low-resolution to look good" (see
        // SenderLogoRender); both keep the colored-initial avatar.
        SenderLogoBrush.ImageSource = info?.Source;
        SenderLogoBacking.Background = info is null ? null : new SolidColorBrush(Colors.White);
    }

    // ---- Message body (WebView2) ------------------------------------------------------------
    //
    // The WebView2 is created lazily, in code, and can be replaced: a long-running, often hidden
    // (tray) app outlives WebView2 runtime updates, GPU resets and renderer crashes, any of which
    // used to leave the body pane permanently blank until the app was restarted -- the control
    // never recovered on its own and nothing here noticed. Now a ProcessFailed handler recovers,
    // navigation failures rebuild the control, and the window re-checks the page when it's
    // brought back to the foreground (EnsureBodyRenderedAsync).

    private Task<WebView2>? _webViewReady;
    private string? _currentHtml;
    private int _recoveryCount;
    private DateTimeOffset _recoveryWindowStart;

    private Task<WebView2> GetWebViewAsync() => _webViewReady ??= CreateWebViewAsync();

    private async Task<WebView2> CreateWebViewAsync()
    {
        // White, not transparent: mail HTML assumes a white page (see BodyWebViewHost in the XAML).
        var webView = new WebView2 { DefaultBackgroundColor = Colors.White };
        BodyWebViewHost.Children.Add(webView);
        try
        {
            await webView.EnsureCoreWebView2Async();
        }
        catch
        {
            BodyWebViewHost.Children.Remove(webView);
            _webViewReady = null;
            throw;
        }

        // The default, Auto, follows Windows: in dark mode the page is then painted near-black
        // despite DefaultBackgroundColor, while mail that sets no colors keeps its black text.
        webView.CoreWebView2.ProcessFailed += OnWebViewProcessFailed;
        Configure(webView.CoreWebView2);
        return webView;
    }

    private void Configure(CoreWebView2 webView)
    {
        webView.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Light;

        // For the page's own scripts, none of which should be left. Ours still run.
        webView.Settings.IsScriptEnabled = false;

        // The only page ever shown in here is the message itself.
        webView.NavigationStarting += (_, args) =>
        {
            if (!args.IsUserInitiated && (args.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)
                || args.Uri.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase)))
                return;

            args.Cancel = true;
            OpenLink(args.Uri);
        };
        webView.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            OpenLink(args.Uri);
        };
        webView.AddWebResourceRequestedFilter(
            ReadingPaneViewModel.InlineImageBaseUrl + "*", CoreWebView2WebResourceContext.Image);
        webView.WebResourceRequested += OnInlineImageRequested;
    }

    private Visibility AnyVisibility(object? value) => value is null ? Visibility.Collapsed : Visibility.Visible;

    private async void OnUnsubscribeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.UnsubscribeLink is not { } link)
            return;
        if (!link.IsOneClick)
        {
            // A message to be sent, or a page to be filled in, by the user.
            OpenLink(link.Address);
            return;
        }

        UnsubscribeButton.IsEnabled = false;
        try
        {
            var answer = await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "配信を停止しますか？",
                Content = new TextBlock
                {
                    Text = $"配信元（{new Uri(link.Address).Host}）に配信停止を申し込みます。\n\n"
                        + "心当たりのない差出人の場合は、このアドレスが使われていることを相手に知らせてしまうため、代わりに「迷惑メール」へ移すことをおすすめします。",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "配信を停止",
                CloseButtonText = "キャンセル",
                DefaultButton = ContentDialogButton.Close,
            }.ShowAsync();
            if (answer != ContentDialogResult.Primary || !await ViewModel.UnsubscribeAsync(link))
                return;

            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "配信停止を申し込みました",
                Content = "反映されるまで数日かかることがあります。",
                CloseButtonText = "閉じる",
            }.ShowAsync();
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"配信停止を申し込めませんでした: {ex.Message}";
        }
        finally
        {
            UnsubscribeButton.IsEnabled = true;
        }
    }

    private bool _isAskingAboutLink;

    private async void OpenLink(string address)
    {
        try
        {
            if (MailtoLink.Parse(address) is { } mailto)
            {
                await ComposeWindow.OpenNewAsync(ViewModel.SelectedMessage?.AccountId, mailto);
                return;
            }

            if (!Uri.TryCreate(address, UriKind.Absolute, out var link) || (link.Scheme != Uri.UriSchemeHttp && link.Scheme != Uri.UriSchemeHttps))
            {
                ViewModel.ErrorMessage = "この種類のリンクは、安全のため開きません。";
                return;
            }

            if (ViewModel.FindLinkProblem(link) is { } problem)
            {
                if (_isAskingAboutLink)
                    return;

                _isAskingAboutLink = true;
                try
                {
                    var answer = await new ContentDialog
                    {
                        XamlRoot = XamlRoot,
                        Title = "このリンクを開きますか？",
                        Content = new TextBlock { Text = $"{problem}\n\n{address}", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                        PrimaryButtonText = "開く",
                        CloseButtonText = "開かない",
                        DefaultButton = ContentDialogButton.Close,
                    }.ShowAsync();
                    if (answer != ContentDialogResult.Primary)
                        return;
                }
                finally
                {
                    _isAskingAboutLink = false;
                }
            }
            await Windows.System.Launcher.LaunchUriAsync(link);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"リンクを開けませんでした: {ex.Message}";
        }
    }

    private Window? _printWindow;

    private async void OnPrintClick(object sender, RoutedEventArgs e) => await PrintAsync();

    // In a window of its own: the page has a header the one shown here lacks, and the print dialog
    // (with its preview, and PDF as one of the printers) takes up the whole view.
    public async Task PrintAsync()
    {
        if (ViewModel.GetPrintableHtml() is not { } html)
            return;

        _printWindow?.Close();
        var webView = new WebView2 { DefaultBackgroundColor = Colors.White };
        var window = _printWindow = new Window { Title = $"印刷 - {ViewModel.SelectedMessage?.Subject}", Content = webView };
        window.Closed += (_, _) =>
        {
            webView.Close();
            if (ReferenceEquals(_printWindow, window))
                _printWindow = null;
        };
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1100, 850));
        window.Activate();
        try
        {
            await webView.EnsureCoreWebView2Async();
            Configure(webView.CoreWebView2);
            webView.CoreWebView2.NavigationCompleted += (page, _) => page.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);
            webView.CoreWebView2.NavigateToString(html);
        }
        catch (Exception ex)
        {
            LogWebViewEvent($"Printing failed: {ex}");
            if (!ReferenceEquals(_printWindow, window))
                return; // closed by the user meanwhile

            window.Close();
            ViewModel.ErrorMessage = $"印刷できませんでした: {ex.Message}";
        }
    }

    // Serves the pictures embedded in the message (cid:) from the local cache.
    private async void OnInlineImageRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var path = await ViewModel.GetInlineImagePathAsync(args.Request.Uri);
            var content = path is null ? null : new MemoryStream(await File.ReadAllBytesAsync(path)).AsRandomAccessStream();
            args.Response = content is null
                ? sender.Environment.CreateWebResourceResponse(null, 404, "Not Found", "")
                : sender.Environment.CreateWebResourceResponse(content, 200, "OK", "Cache-Control: no-store");
        }
        catch (Exception ex)
        {
            LogWebViewEvent($"Inline image failed: {ex}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task DiscardWebViewAsync()
    {
        var pending = _webViewReady;
        _webViewReady = null;
        BodyWebViewHost.Children.Clear();

        if (pending is null)
            return;

        try
        {
            (await pending).Close();
        }
        catch
        {
            // Already dead or never finished starting -- nothing left to release.
        }
    }

    private async Task NavigateAsync(string html)
    {
        _currentHtml = html;

        // Second attempt runs against a freshly built WebView2.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var webView = await GetWebViewAsync();
                webView.CoreWebView2.NavigateToString(html);
                return;
            }
            catch (Exception ex)
            {
                LogWebViewEvent($"NavigateToString failed (attempt {attempt + 1}, {html.Length} chars): {ex}");
                await DiscardWebViewAsync();
            }
        }
    }

    private void OnWebViewProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        LogWebViewEvent($"ProcessFailed: kind={args.ProcessFailedKind} reason={args.Reason} exitCode={args.ExitCode}");

        switch (args.ProcessFailedKind)
        {
            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                // The whole control is dead (typically a runtime update replaced the binaries).
                _ = RecoverAsync(rebuild: true);
                break;
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
            case CoreWebView2ProcessFailedKind.FrameRenderProcessExited:
                _ = RecoverAsync(rebuild: false);
                break;
            default:
                // GPU/utility/helper processes are restarted by the runtime itself.
                break;
        }
    }

    private async Task RecoverAsync(bool rebuild)
    {
        // A page that crashes its renderer every time must not turn into a reload loop.
        var now = DateTimeOffset.UtcNow;
        if (now - _recoveryWindowStart > TimeSpan.FromSeconds(30))
        {
            _recoveryWindowStart = now;
            _recoveryCount = 0;
        }

        if (++_recoveryCount > 3)
            return;

        try
        {
            if (rebuild)
                await DiscardWebViewAsync();

            if (_currentHtml is not null && ViewModel.IsHtml)
                await NavigateAsync(_currentHtml);
        }
        catch (Exception ex)
        {
            LogWebViewEvent($"Recovery failed: {ex}");
        }
    }

    // Called when the main window is activated (including when it's restored from the tray after
    // sitting hidden for a long time). Cheap when healthy: a single script round trip.
    public async Task EnsureBodyRenderedAsync()
    {
        if (_webViewReady is null || _currentHtml is null || !ViewModel.IsHtml)
            return;

        try
        {
            var webView = await GetWebViewAsync();
            var probe = webView.CoreWebView2.ExecuteScriptAsync(
                "document.documentElement ? document.documentElement.outerHTML.length : 0").AsTask();

            if (await Task.WhenAny(probe, Task.Delay(TimeSpan.FromSeconds(3))) != probe)
            {
                LogWebViewEvent("Health check timed out; rebuilding the WebView2");
                await DiscardWebViewAsync();
                await NavigateAsync(_currentHtml);
                return;
            }

            // An empty/default document is ~39 chars ("<html><head></head><body></body></html>").
            if (!int.TryParse(await probe, out var length) || length < 60)
            {
                LogWebViewEvent($"Health check found a blank page (length={length}); re-rendering");
                await NavigateAsync(_currentHtml);
            }
        }
        catch (Exception ex)
        {
            LogWebViewEvent($"Health check failed: {ex}");
            await DiscardWebViewAsync();
            await NavigateAsync(_currentHtml);
        }
    }

    // Diagnostic trail for "the body went blank after a while" reports: the underlying cause
    // (runtime update vs. renderer crash vs. something else) isn't knowable from here, so record it.
    private static void LogWebViewEvent(string message)
    {
        try
        {
            var path = Path.Combine(App.Services.GetRequiredService<MailClient.Core.AppDataPaths>().RootDirectory, "webview2.log");
            if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024)
                File.Delete(path);
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics only.
        }
    }

    private Visibility NoSelectionVisibility(object? selectedMessage) =>
        selectedMessage is null ? Visibility.Visible : Visibility.Collapsed;

    private Visibility IsPlainTextVisible(bool isHtml) => isHtml ? Visibility.Collapsed : Visibility.Visible;

    private string SenderInitial(string? fromDisplay) => SenderAvatar.Initial(fromDisplay);

    private Brush SenderAvatarColor(string? fromDisplay) => SenderAvatar.ColorFor(fromDisplay);

    private async void OnOpenAttachmentClick(object sender, RoutedEventArgs e) =>
        await WithAttachmentFileAsync(sender, async path =>
        {
            if (!await AttachmentFiles.OpenAsync(path))
                ViewModel.ErrorMessage = "このファイルは直接開けません。保存してから開いてください。";
        });

    private async void OnSaveAttachmentClick(object sender, RoutedEventArgs e) =>
        await WithAttachmentFileAsync(sender, path => AttachmentFiles.SaveCopyAsync(path, XamlRoot));

    // ---- Attachment chips --------------------------------------------------------------------

    private const double ChipMinWidth = 160, ChipMaxWidth = 260, ChipSpacing = 8;
    private bool _allAttachmentsShown;

    private void OnAttachmentsChanged()
    {
        if (ViewModel.Attachments.Count == 0) // another message is being opened
            _allAttachmentsShown = false;
        AttachmentChips.ItemsSource = null;
        SaveAllText.Text = ViewModel.Attachments.Count > 1 ? "すべて保存" : "保存";
        UpdateAttachmentChips();
    }

    private void OnMessageHeaderSizeChanged(object sender, SizeChangedEventArgs e) => UpdateAttachmentChips();

    private void OnMoreAttachmentsClick(object sender, RoutedEventArgs e)
    {
        _allAttachmentsShown = !_allAttachmentsShown;
        UpdateAttachmentChips();
    }

    // Works from the header's width: the row's own depends on the outcome, and wouldn't shrink.
    private void UpdateAttachmentChips()
    {
        var count = ViewModel.Attachments.Count;
        // Two spacings: the row keeps the one around "+N件" even while that is collapsed.
        var width = MessageHeader.ActualWidth - MessageHeader.Padding.Left - MessageHeader.Padding.Right - SaveAllButton.Width - 2 * ChipSpacing;
        if (count == 0 || width <= MoreAttachmentsButton.Width)
            return;

        static int Fitting(double width) => Math.Max(1, (int)((width + ChipSpacing) / (ChipMinWidth + ChipSpacing)));

        var fitsInOneRow = Fitting(width) >= count;
        if (!fitsInOneRow)
            width -= MoreAttachmentsButton.Width;
        var columns = fitsInOneRow ? count : Fitting(width);
        var shown = fitsInOneRow || _allAttachmentsShown ? count : columns;

        // The layout stretches the chips to the width given here, in exactly this many columns.
        AttachmentScroller.Width = Math.Min(width, columns * (ChipMaxWidth + ChipSpacing) - ChipSpacing);
        AttachmentChipLayout.MaximumRowsOrColumns = columns;
        AttachmentChipLayout.MinItemWidth = Math.Max(1, Math.Floor(AttachmentScroller.Width / columns) - ChipSpacing);
        MoreAttachmentsButton.Visibility = fitsInOneRow ? Visibility.Collapsed : Visibility.Visible;
        MoreAttachmentsButton.Content = _allAttachmentsShown ? "閉じる" : $"+{count - shown}件";

        // Resizing the window calls this constantly; the chips are only rebuilt when needed.
        if (AttachmentChips.ItemsSource is not List<MailAttachment> current || current.Count != shown)
            AttachmentChips.ItemsSource = ViewModel.Attachments.Take(shown).ToList();
    }

    private async void OnSaveAllAttachmentsClick(object sender, RoutedEventArgs e)
    {
        var message = ViewModel.SelectedMessage;
        var attachments = ViewModel.Attachments.ToList();
        if (message is null || attachments.Count == 0)
            return;

        SaveAllButton.IsEnabled = false;
        ViewModel.ErrorMessage = null;
        var result = SaveAllText.Text;
        try
        {
            if (attachments.Count == 1)
            {
                await AttachmentFiles.SaveCopyAsync(await ViewModel.DownloadAttachmentAsync(message, attachments[0]), XamlRoot);
            }
            else if (await AttachmentFiles.PickFolderAsync(XamlRoot) is { } folder)
            {
                SaveAllText.Text = "保存中…";
                foreach (var attachment in attachments)
                    await AttachmentFiles.SaveIntoAsync(await ViewModel.DownloadAttachmentAsync(message, attachment), folder);
                result = "保存しました";
            }
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"添付ファイルを保存できませんでした: {ex.Message}";
        }
        finally
        {
            // Another message may be open by now, whose own label is already in place.
            if (ReferenceEquals(ViewModel.SelectedMessage, message))
                SaveAllText.Text = result;
            SaveAllButton.IsEnabled = true;
        }
    }

    // Disables the clicked button meanwhile, so an impatient second click doesn't download twice.
    private async Task WithAttachmentFileAsync(object sender, Func<string, Task> action)
    {
        if (sender is not Control { Tag: MailAttachment attachment } button)
            return;

        button.IsEnabled = false;
        try
        {
            if (await ViewModel.GetAttachmentFileAsync(attachment) is { } path)
                await action(path);
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = $"添付ファイルを処理できませんでした: {ex.Message}";
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private async void OnReplyClick(object sender, RoutedEventArgs e) => await OpenComposeAsync(ComposeMode.Reply);

    private async void OnReplyAllClick(object sender, RoutedEventArgs e) => await OpenComposeAsync(ComposeMode.ReplyAll);

    private async void OnForwardClick(object sender, RoutedEventArgs e) => await OpenComposeAsync(ComposeMode.Forward);

    // Left to the message list, which also takes care of confirming and undoing.
    public event EventHandler<MailMessage>? DeleteRequested;
    public event EventHandler<MailMessage>? ArchiveRequested;

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedMessage is { } message)
            DeleteRequested?.Invoke(this, message);
    }

    private void OnArchiveClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedMessage is { } message)
            ArchiveRequested?.Invoke(this, message);
    }

    private bool _isOpeningCompose;

    public async Task OpenComposeAsync(ComposeMode mode)
    {
        var sourceMessage = ViewModel.SelectedMessage;
        if (sourceMessage is null || _isOpeningCompose)
            return;

        string? quotedBody = null;
        string? quotedHtml = null;
        string? quoteError = null;
        _isOpeningCompose = true;
        try
        {
            quotedBody = await ViewModel.GetQuotableBodyAsync();
            quotedHtml = await ViewModel.GetQuotableHtmlAsync();
        }
        catch (Exception ex)
        {
            quoteError = $"元のメールの本文を取得できなかったため、引用していません: {ex.Message}";
        }

        try
        {
            if (mode != ComposeMode.Forward)
                await ViewModel.EnsureReplyToAsync(sourceMessage).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch
        {
            quoteError ??= "返信先の指定があるか確認できなかったため、差出人を宛先にしています。";
        }
        finally
        {
            _isOpeningCompose = false;
        }

        var composeViewModel = App.Services.GetRequiredService<ComposeViewModel>();
        await composeViewModel.PrepareAsync(mode, sourceMessage, quotedBody, quotedHtml);
        composeViewModel.ErrorMessage = quoteError;
        if (mode == ComposeMode.Forward)
            _ = composeViewModel.AddForwardedAttachmentsAsync(
                () => ViewModel.GetAttachmentsAsync(sourceMessage),
                attachment => ViewModel.DownloadAttachmentAsync(sourceMessage, attachment));

        var composeWindow = new ComposeWindow(composeViewModel);
        composeWindow.Activate();
    }
}
