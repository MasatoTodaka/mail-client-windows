using System.Text.Json;
using MailClient.ViewModels.Compose;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MailClient.App.Views.Compose;

// Shows RichEditorPage for the message being written. The view model always has the content, so the
// page can be started afresh at any time.
public sealed partial class RichTextEditor : Grid
{
    private readonly ComposeViewModel _viewModel;
    private WebView2? _webView;
    private bool _isReady;
    private int _failures;

    public RichTextEditor(ComposeViewModel viewModel)
    {
        _viewModel = viewModel;
        viewModel.EditorOutdated += OnOutdated;
        viewModel.UpdateFromEditor = UpdateViewModelAsync;
    }

    public async Task StartAsync()
    {
        var webView = _webView = new WebView2 { DefaultBackgroundColor = Colors.White };
        Children.Add(webView);
        try
        {
            await webView.EnsureCoreWebView2Async();
        }
        catch (Exception ex)
        {
            _viewModel.ErrorMessage = $"書式付きの編集画面を表示できませんでした: {ex.Message}";
            return;
        }
        if (_webView != webView)
            return; // closed meanwhile

        var core = webView.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false; // e.g. F5, which would empty the page
        core.WebMessageReceived += OnMessage;
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.NavigationStarting += (_, args) => args.Cancel = _isReady;
        core.ProcessFailed += (_, args) =>
        {
            if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                DispatcherQueue.TryEnqueue(async () => await RestartAsync(webView));
        };
        core.NavigateToString(RichEditorPage.Create(ActualTheme == ElementTheme.Dark));
    }

    private async Task RestartAsync(WebView2 failed)
    {
        if (_webView != failed)
            return;

        Stop();
        if (++_failures <= 3)
            await StartAsync();
        else
            _viewModel.ErrorMessage = "書式付きの編集画面が停止しました。下書きに保存して、開き直してください。";
    }

    private void Stop()
    {
        _isReady = false;
        if (_webView is not { } webView)
            return;
        _webView = null;
        Children.Remove(webView);
        webView.Close();
    }

    // The editor is of no use afterwards.
    public void Close()
    {
        _viewModel.EditorOutdated -= OnOutdated;
        _viewModel.UpdateFromEditor = null;
        Stop();
    }

    private void OnOutdated(object? sender, EventArgs e) => Show();

    private void Show()
    {
        if (_isReady && _viewModel.HtmlBody is { } html)
            _webView?.CoreWebView2.PostWebMessageAsString(html);
    }

    // At the cursor.
    public async Task InsertAsync(string text)
    {
        if (!_isReady || _webView is not { } webView)
            throw new InvalidOperationException("編集画面の準備ができていません。");

        webView.Focus(FocusState.Programmatic);
        // As JSON it is a harmless JavaScript literal, too.
        await webView.CoreWebView2.ExecuteScriptAsync($"insert({JsonSerializer.Serialize(RichText.FromText(text, string.Empty))})");
    }

    private void OnMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        const string changed = "changed:";
        var message = args.TryGetWebMessageAsString();
        if (message.StartsWith(changed, StringComparison.Ordinal))
        {
            if (_viewModel.IsFormatted)
                _viewModel.HtmlBody = message[changed.Length..];
            return;
        }

        switch (message)
        {
            case "ready":
                _isReady = true;
                Show();
                _webView?.Focus(FocusState.Programmatic);
                break;
            case "send" when _viewModel.SendCommand.CanExecute(null):
                _viewModel.SendCommand.Execute(null);
                break;
            case "files":
                _viewModel.AddFiles(args.AdditionalObjects.OfType<CoreWebView2File>().Select(f => f.Path).Where(p => p.Length > 0).ToList());
                break;
            case "failed":
                _viewModel.ErrorMessage = "この画像は本文に入れられませんでした。「ファイルを添付」から添付してください。";
                break;
        }
    }

    private async Task UpdateViewModelAsync()
    {
        if (!_isReady || _webView is not { } webView)
            return; // nothing can have been written

        var json = await webView.CoreWebView2.ExecuteScriptAsync("take()").AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        if (_viewModel.IsFormatted && JsonSerializer.Deserialize<string?>(json) is { } html)
            _viewModel.HtmlBody = html;
    }
}
