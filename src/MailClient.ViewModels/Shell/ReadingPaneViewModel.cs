using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Core.Text;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Compose;
using MailClient.ViewModels.Search;

namespace MailClient.ViewModels.Shell;

// M5: on-demand body fetch (cached to a local file, never re-downloaded once cached), HTML
// rendered with remote images blocked by default, and read-state marking on open.
// M6: flag/delete(→Trash)/archive delegate to MessageActionService (shared with the message
// list's right-click menu), which acts immediately on local state then queues the matching
// OutboxAction so the change survives being offline and replays once connectivity returns.
public sealed partial class ReadingPaneViewModel(
    IMessageStore messageStore,
    IAttachmentStore attachmentStore,
    IFolderStore folderStore,
    IAccountStore accountStore,
    ICredentialStore credentialStore,
    Func<IImapAccountClient> imapClientFactory,
    AppDataPaths appDataPaths,
    MessageActionService messageActions,
    ISenderLogoService senderLogoService,
    BodyIndexer bodyIndexer,
    ISettingsStore settingsStore,
    IUnsubscriber unsubscriber) : ViewModelBase
{
    // Embedded pictures are given URLs on this made-up host (.invalid never resolves), which the
    // view answers from GetInlineImagePathAsync. Inlining them as data: URLs instead would run
    // into NavigateToString's 2 MB limit.
    public const string InlineImageBaseUrl = "https://inline-image.invalid/";

    private string? _rawHtml;
    private Task? _inlineImages;

    public Task<string?> GetSenderLogoPathAsync(string emailAddress) =>
        senderLogoService.GetLogoPathAsync(emailAddress, CancellationToken.None);

    [ObservableProperty]
    private MailMessage? _selectedMessage;

    [ObservableProperty]
    private string? _plainTextBody;

    [ObservableProperty]
    private string? _htmlBody;

    [ObservableProperty]
    private bool _isHtml;

    [ObservableProperty]
    private bool _hasBlockedRemoteImages;

    [ObservableProperty]
    private bool _remoteImagesAllowed;

    public ObservableCollection<MailAttachment> Attachments { get; } = [];

    [ObservableProperty]
    private bool _hasAttachments;

    // Raised after any change to the open message's state (opened/flag toggled/moved) so the
    // message list can refresh the corresponding row (or remove it, if it moved elsewhere).
    public event EventHandler? MessageStateChanged;

    private Task<(string? Text, string? Html)>? _body;

    // The open message's text for a reply or forward, waiting for the body if it's still loading.
    // From the HTML when there is any: that is what the user is looking at, while the plain text
    // next to it is sometimes just "please view this as HTML". Throws if the body can't be loaded.
    public async Task<string> GetQuotableBodyAsync()
    {
        if (_body is not { } loading)
            return string.Empty;

        var (text, html) = await loading;
        var quotable = await Task.Run(() => HtmlToText.Convert(html));
        return quotable.Length > 0 ? quotable : (text ?? string.Empty).ReplaceLineEndings("\n").TrimEnd();
    }

    // The same with its formatting. null = it has none, or the user doesn't want it.
    public async Task<string?> GetQuotableHtmlAsync()
    {
        if (_body is not { } loading || SelectedMessage is not { } message)
            return null;

        try
        {
            if (!await settingsStore.GetQuoteFormattingEnabledAsync(CancellationToken.None) || (await loading).Html is not { } html)
                return null;

            // Pictures that are still being downloaded by then are left out.
            var deadline = Task.Delay(TimeSpan.FromSeconds(10));
            return await Task.Run(() => QuotedHtml.CreateAsync(html, async contentId =>
            {
                var path = GetInlineImagePathAsync($"{InlineImageBaseUrl}{message.Id:N}/{InlineImageFileName(contentId)}");
                return await Task.WhenAny(path, deadline) == path && await path is { } file ? await File.ReadAllBytesAsync(file) : null;
            }));
        }
        catch
        {
            return null; // the text will do, and reports what's wrong
        }
    }

    public async Task LoadAsync(MailMessage message)
    {
        SelectedMessage = message;
        ErrorMessage = null;
        PlainTextBody = null;
        HtmlBody = null;
        IsHtml = false;
        HasBlockedRemoteImages = false;
        RemoteImagesAllowed = false;
        _rawHtml = null;
        _inlineImages = null;
        ShowAttachments([]);
        UnsubscribeLink = null;
        IsBusy = true;
        try
        {
            var loading = _body = message.IsBodyDownloaded
                ? ReadCachedBodyAsync(message)
                : FetchAndCacheBodyAsync(message);
            var (textBody, htmlBody) = await loading;

            await EnsureSnippetAsync(message, textBody, htmlBody);
            var areImagesAllowed = htmlBody is not null && message.FromAddress.Length > 0
                && (await settingsStore.GetImageSendersAsync(CancellationToken.None))
                    .Contains(message.FromAddress.Trim(), StringComparer.OrdinalIgnoreCase);

            // The user may have opened another message in the meantime, whose body this must
            // not replace.
            if (ReferenceEquals(SelectedMessage, message))
            {
                _rawHtml = htmlBody;
                if (htmlBody is not null)
                {
                    IsHtml = true;
                    RemoteImagesAllowed = areImagesAllowed;
                    ApplyHtmlRendering();
                }
                else
                {
                    IsHtml = false;
                    PlainTextBody = string.IsNullOrEmpty(textBody) ? "(本文がありません)" : textBody;
                }
            }

            await MarkAsReadAsync(message);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(SelectedMessage, message))
                ErrorMessage = $"本文の取得に失敗しました: {ex.Message}";
            return;
        }
        finally
        {
            // Still busy if another message is loading by now.
            if (SelectedMessage is null || ReferenceEquals(SelectedMessage, message))
                IsBusy = false;
            MessageStateChanged?.Invoke(this, EventArgs.Empty);
        }

        // Last, because it may need the network even when the body was cached, and a slow or
        // missing connection shouldn't hold up the read state above.
        await LoadAttachmentsAsync(message);
        await LoadUnsubscribeLinkAsync(message);
    }

    [RelayCommand]
    private void LoadRemoteImages()
    {
        RemoteImagesAllowed = true;
        ApplyHtmlRendering();
    }

    // From now on, without asking.
    [RelayCommand]
    private async Task AlwaysLoadRemoteImagesAsync()
    {
        if (SelectedMessage is not { FromAddress.Length: > 0 } message)
            return;

        LoadRemoteImages();
        try
        {
            await settingsStore.SetImageSenderAsync(message.FromAddress, true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"設定を保存できませんでした: {ex.Message}";
        }
    }

    // How to leave the mailing list the open message is from; null = there is no (known) way.
    [ObservableProperty]
    private UnsubscribeLink? _unsubscribeLink;

    private async Task LoadUnsubscribeLinkAsync(MailMessage message)
    {
        try
        {
            if (message.Unsubscribe is null)
                await LoadMissingHeadersAsync(message);
            if (ReferenceEquals(SelectedMessage, message))
                UnsubscribeLink = UnsubscribeLink.Parse(message.Unsubscribe);
        }
        catch
        {
            // Tried again the next time it is opened.
        }
    }

    public async Task<bool> UnsubscribeAsync(UnsubscribeLink link)
    {
        ErrorMessage = null;
        try
        {
            await unsubscriber.UnsubscribeAsync(new Uri(link.Address), CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"配信停止を申し込めませんでした: {ex.Message}";
            return false;
        }
    }

    // What to warn about before opening a link of the open message; null = nothing.
    public string? FindLinkProblem(Uri link) => LinkInspector.FindProblem(_rawHtml, link);

    [RelayCommand]
    private async Task ToggleFlagAsync()
    {
        var message = SelectedMessage;
        if (message is null)
            return;

        await messageActions.ToggleFlagAsync(message, CancellationToken.None);
        MessageStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Close()
    {
        SelectedMessage = null;
        PlainTextBody = null;
        HtmlBody = null;
        IsHtml = false;
        ShowAttachments([]);
    }

    private void ApplyHtmlRendering()
    {
        if (_rawHtml is null || SelectedMessage is not { } message)
            return;

        var contentIds = new HashSet<string>();
        var (sanitized, blockedAny) = HtmlSanitizer.Sanitize(_rawHtml, RemoteImagesAllowed, contentId =>
        {
            contentIds.Add(contentId);
            return $"{InlineImageBaseUrl}{message.Id:N}/{InlineImageFileName(contentId)}";
        });

        // Not awaited: the body shows right away, and each picture appears once it's there.
        if (contentIds.Count > 0)
            _inlineImages ??= DownloadInlineImagesAsync(message, contentIds);

        HtmlBody = sanitized;
        HasBlockedRemoteImages = blockedAny && !RemoteImagesAllowed;
    }

    // Content ids are chosen by the sender, so they never become file names themselves.
    private static string InlineImageFileName(string contentId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contentId)));

    // Local file behind one of the InlineImageBaseUrl URLs in HtmlBody, waiting for the download
    // if it's still running. null = there is no such picture.
    public async Task<string?> GetInlineImagePathAsync(string url)
    {
        if (!url.StartsWith(InlineImageBaseUrl, StringComparison.OrdinalIgnoreCase)
            || url[InlineImageBaseUrl.Length..].Split('/') is not [var id, var fileName]
            || !Guid.TryParseExact(id, "N", out var messageId)
            || !fileName.All(char.IsAsciiHexDigit))
            return null;

        if (_inlineImages is { } download)
            await download;

        var file = new FileInfo(Path.Combine(appDataPaths.InlineImagesDirectory(messageId), fileName));
        return file is { Exists: true, Length: > 0 } ? file.FullName : null;
    }

    // Moved into place when complete, so a crash can't leave a truncated picture.
    private async Task SaveInlineImageAsync(Guid messageId, string contentId, byte[] image)
    {
        var directory = appDataPaths.InlineImagesDirectory(messageId);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, InlineImageFileName(contentId));
        var partialPath = $"{path}.{Guid.NewGuid():N}.part";
        await File.WriteAllBytesAsync(partialPath, image);
        File.Move(partialPath, path, overwrite: true);
    }

    // Normally the pictures were saved along with the body; this is for bodies cached before
    // that was done, and for references the message turns out not to contain.
    private async Task DownloadInlineImagesAsync(MailMessage message, IEnumerable<string> contentIds)
    {
        try
        {
            var directory = appDataPaths.InlineImagesDirectory(message.Id);
            var missing = contentIds.Where(id => !File.Exists(Path.Combine(directory, InlineImageFileName(id)))).ToList();
            if (missing.Count == 0)
                return;

            using var client = imapClientFactory();
            var imapFullName = await ConnectForAsync(client, message);
            var images = await client.FetchInlineImagesAsync(imapFullName, message, missing, CancellationToken.None);
            await client.DisconnectAsync();

            // An empty file records that the message has no such part, so it isn't looked up again
            // every time.
            foreach (var contentId in missing)
                await SaveInlineImageAsync(message.Id, contentId, images.GetValueOrDefault(contentId) ?? []);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(SelectedMessage, message))
                ErrorMessage = $"本文の画像を取得できませんでした: {ex.Message}";
        }
    }

    private static async Task<(string? Text, string? Html)> ReadCachedBodyAsync(MailMessage message)
    {
        string? text = null;
        string? html = null;
        if (message.BodyTextPath is not null && File.Exists(message.BodyTextPath))
            text = await File.ReadAllTextAsync(message.BodyTextPath);
        if (message.BodyHtmlPath is not null && File.Exists(message.BodyHtmlPath))
            html = await File.ReadAllTextAsync(message.BodyHtmlPath);
        return (text, html);
    }

    private async Task<(string? Text, string? Html)> FetchAndCacheBodyAsync(MailMessage message)
    {
        // It may have been loaded in the background since the list was.
        if (await messageStore.GetByIdAsync(message.Id, CancellationToken.None) is { IsBodyDownloaded: true } stored)
        {
            (message.IsBodyDownloaded, message.BodyTextPath, message.BodyHtmlPath) = (true, stored.BodyTextPath, stored.BodyHtmlPath);
            return await ReadCachedBodyAsync(message);
        }

        using var client = imapClientFactory();
        var imapFullName = await ConnectForAsync(client, message);
        var (text, html, embeddedImages) = await client.FetchBodyAsync(imapFullName, message.Uid, CancellationToken.None);

        // Same connection, so opening a message for the first time costs one login, not two. The
        // body must still show if this fails; LoadAttachmentsAsync then retries and reports it.
        IReadOnlyList<MailAttachment>? attachments = null;
        try
        {
            attachments = await client.FetchAttachmentListAsync(imapFullName, message, CancellationToken.None);
        }
        catch
        {
            // Retried in LoadAttachmentsAsync.
        }

        await client.DisconnectAsync();

        var (textPath, htmlPath) = await BodyCache.WriteAsync(appDataPaths, message.Id, text, html, CancellationToken.None);
        foreach (var (contentId, image) in embeddedImages)
            await SaveInlineImageAsync(message.Id, contentId, image);

        message.IsBodyDownloaded = true;
        message.BodyTextPath = textPath;
        message.BodyHtmlPath = htmlPath;
        await messageStore.SaveAsync(message, CancellationToken.None);
        await bodyIndexer.IndexAsync(message.Id, text, html);
        if (attachments is not null)
            await SaveAttachmentListAsync(message, attachments);

        return (text, html);
    }

    // Connects and returns the IMAP name of the folder the message is in on the server, having
    // made sure that message.Uid is its UID there.
    private async Task<string> ConnectForAsync(IImapAccountClient client, MailMessage message)
    {
        // The open instance may have been loaded before a move, so go by the stored location.
        var stored = await messageStore.GetByIdAsync(message.Id, CancellationToken.None) ?? message;
        var folder = await folderStore.GetByIdAsync(stored.ServerFolderId, CancellationToken.None)
            ?? throw new InvalidOperationException("フォルダが見つかりません。");
        if (folder.ImapFullName is null)
            throw new InvalidOperationException("このフォルダはローカル専用のためサーバーから取得できません。");

        var account = await accountStore.GetByIdAsync(message.AccountId, CancellationToken.None)
            ?? throw new InvalidOperationException("アカウントが見つかりません。");
        var password = credentialStore.GetImapPassword(account.Id)
            ?? throw new ImapAuthenticationException("保存されたパスワードが見つかりません。アカウントを再作成してください。");

        await client.ConnectAsync(account, password, CancellationToken.None);
        message.Uid = await client.FindUidAsync(folder.ImapFullName, stored, CancellationToken.None)
            ?? throw new InvalidOperationException("サーバー上にメールが見つかりません。フォルダを更新してください。");
        if (message.Uid != stored.Uid)
            await messageStore.SetServerLocationAsync(message.Id, stored.ServerFolderId, message.Uid, CancellationToken.None);
        return folder.ImapFullName;
    }

    // The open message on a page of its own, for printing. null = nothing to print (yet).
    public string? GetPrintableHtml()
    {
        if (SelectedMessage is not { } message || (IsHtml ? HtmlBody : PlainTextBody) is not { } body)
            return null;
        return PrintableMessage.Build(message, body, IsHtml, Attachments.Select(a => a.FileName));
    }

    // For messages stored before the reply address was. Throws if the server can't be asked.
    public Task EnsureReplyToAsync(MailMessage message) =>
        message.ReplyTo is null ? LoadMissingHeadersAsync(message) : Task.CompletedTask;

    // What a message loaded by an earlier version of this app doesn't have.
    private async Task LoadMissingHeadersAsync(MailMessage message)
    {
        using var client = imapClientFactory();
        var imapFullName = await ConnectForAsync(client, message);
        var header = (await client.FetchHeadersByUidAsync(imapFullName, [message.Uid], CancellationToken.None))
            .First(h => h.Uid == message.Uid);
        message.ReplyTo = header.ReplyTo ?? string.Empty;
        message.Unsubscribe = header.Unsubscribe ?? string.Empty;
        await messageStore.SetReplyHeadersAsync(message.Id, message.ReplyTo, message.Unsubscribe, CancellationToken.None);
        await client.DisconnectAsync();
    }

    // Uses the stored list when there is one. Messages first opened before attachments were
    // supported have a cached body but no list, so those are looked up on the server once.
    public async Task<IReadOnlyList<MailAttachment>> GetAttachmentsAsync(MailMessage message)
    {
        if (await attachmentStore.GetAsync(message.Id, CancellationToken.None) is { } stored)
            return stored;

        using var client = imapClientFactory();
        var imapFullName = await ConnectForAsync(client, message);
        var attachments = await client.FetchAttachmentListAsync(imapFullName, message, CancellationToken.None);
        await client.DisconnectAsync();
        await SaveAttachmentListAsync(message, attachments);
        return attachments;
    }

    private async Task LoadAttachmentsAsync(MailMessage message)
    {
        try
        {
            var attachments = await GetAttachmentsAsync(message);

            // The user may have moved on to another message in the meantime.
            if (ReferenceEquals(SelectedMessage, message))
                ShowAttachments(attachments);
        }
        catch (Exception ex)
        {
            // Offline with a cached, attachment-free message is normal and not worth an error.
            if (message.HasAttachments && ReferenceEquals(SelectedMessage, message))
                ErrorMessage = $"添付ファイルの一覧を取得できませんでした: {ex.Message}";
        }
    }

    private async Task SaveAttachmentListAsync(MailMessage message, IReadOnlyList<MailAttachment> attachments)
    {
        await attachmentStore.SaveAsync(message.Id, attachments, CancellationToken.None);

        // Corrects the list's paperclip for messages synced when inline PDFs weren't recognized.
        if (message.HasAttachments != attachments.Count > 0)
        {
            message.HasAttachments = attachments.Count > 0;
            await messageStore.SaveAsync(message, CancellationToken.None);
            MessageStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ShowAttachments(IReadOnlyList<MailAttachment> attachments)
    {
        Attachments.Clear();
        foreach (var attachment in attachments)
            Attachments.Add(attachment);
        HasAttachments = Attachments.Count > 0;
    }

    // Returns the local path of the attachment, downloading it the first time. null = failed, with
    // the reason in ErrorMessage.
    public async Task<string?> GetAttachmentFileAsync(MailAttachment attachment)
    {
        var message = SelectedMessage;
        if (message is null || message.Id != attachment.MessageId)
            return null;

        ErrorMessage = null;
        IsBusy = true;
        try
        {
            return await DownloadAttachmentAsync(message, attachment);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(SelectedMessage, message))
                ErrorMessage = $"添付ファイルの取得に失敗しました: {ex.Message}";
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // The same for any message, not just the open one (a forward may still be collecting its
    // attachments when the user has moved on). Throws on failure.
    public async Task<string> DownloadAttachmentAsync(MailMessage message, MailAttachment attachment)
    {
        // One directory per attachment, so equal names in different messages don't collide.
        var directory = Path.Combine(appDataPaths.AttachmentsDirectory, attachment.Id.ToString("N"));
        var path = Path.Combine(directory, SafeFileName.From(attachment.FileName));
        if (File.Exists(path))
            return path;

        var partialPath = Path.Combine(directory, $"{Guid.NewGuid():N}.part");
        try
        {
            Directory.CreateDirectory(directory);
            using (var client = imapClientFactory())
            {
                var imapFullName = await ConnectForAsync(client, message);
                await using (var stream = File.Create(partialPath))
                    await client.DownloadAttachmentAsync(imapFullName, message, attachment, stream, CancellationToken.None);
                await client.DisconnectAsync();
            }

            // Moved into place only when complete, so a dropped connection can't leave a
            // truncated file that would be treated as cached next time.
            File.Move(partialPath, path, overwrite: true);
            return path;
        }
        catch
        {
            TryDelete(partialPath);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Leftover partial file in a temp folder; harmless.
        }
    }

    // The list previews a message's first lines, but headers don't carry them: derive the preview
    // from the body the first time it's available and keep it, so later list loads show it too.
    private async Task EnsureSnippetAsync(MailMessage message, string? textBody, string? htmlBody)
    {
        if (!string.IsNullOrEmpty(message.Snippet))
            return;

        var snippet = SnippetBuilder.From(textBody, htmlBody);
        if (snippet.Length == 0)
            return;

        message.Snippet = snippet;
        await messageStore.SaveAsync(message, CancellationToken.None);
    }

    private Task MarkAsReadAsync(MailMessage message) => messageActions.SetReadAsync(message, true, CancellationToken.None);
}
