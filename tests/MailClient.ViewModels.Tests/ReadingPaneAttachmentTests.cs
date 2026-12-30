using System.Reflection;
using System.Text.RegularExpressions;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Search;
using MailClient.ViewModels.Shell;
using Xunit;

namespace MailClient.ViewModels.Tests;

public sealed class ReadingPaneAttachmentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mailclient-test-{Guid.NewGuid():N}");
    private readonly MailMessage _message;
    private readonly MailAttachment _pdf;
    private readonly ReadingPaneViewModel _viewModel;

    private IReadOnlyList<MailAttachment>? _stored;
    private Dictionary<string, byte[]> _inlineImages = [];
    private List<string> _requestedContentIds = [];
    private TaskCompletionSource<MessageBody>? _body;
    private readonly List<string> _imageSenders = [];
    private readonly List<Uri> _unsubscribed = [];
    private int _connections;
    private Exception? _connectError;
    private Exception? _downloadError;

    public ReadingPaneAttachmentTests()
    {
        Directory.CreateDirectory(_root);
        var bodyPath = Path.Combine(_root, "body.txt");
        File.WriteAllText(bodyPath, "body");

        // Opened by an earlier version: the body is cached, the attachments were never listed.
        _message = new MailMessage
        {
            Id = Guid.NewGuid(), AccountId = Guid.NewGuid(), FolderId = Guid.NewGuid(), Uid = 1,
            Subject = "", FromDisplay = "", FromAddress = "", ToRecipients = "", Unsubscribe = "", Date = DateTimeOffset.UtcNow,
            Snippet = "body", IsRead = true, IsBodyDownloaded = true, BodyTextPath = bodyPath,
        };
        _pdf = new MailAttachment
        {
            Id = Guid.NewGuid(), MessageId = _message.Id, FileName = "../請求書.pdf",
            ContentType = "application/pdf", PartSpecifier = "2",
        };

        var messages = Stub.Of<IMessageStore>((method, _) =>
            method == nameof(IMessageStore.GetByIdAsync) ? Task.FromResult<MailMessage?>(_message) : Task.CompletedTask);
        var folders = Stub.Of<IFolderStore>((_, _) => Task.FromResult<MailFolder?>(new MailFolder
        {
            Id = _message.FolderId, AccountId = _message.AccountId, DisplayName = "INBOX", ImapFullName = "INBOX",
        }));
        var accounts = Stub.Of<IAccountStore>((_, _) => Task.FromResult<Account?>(new Account
        {
            Id = _message.AccountId, DisplayName = "", EmailAddress = "",
            ImapHost = "", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "",
            SmtpHost = "", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "",
        }));
        var attachments = Stub.Of<IAttachmentStore>((method, args) =>
        {
            if (method == nameof(IAttachmentStore.GetAsync))
                return Task.FromResult(_stored);
            _stored = (IReadOnlyList<MailAttachment>)args[1]!;
            return Task.CompletedTask;
        });
        var imap = Stub.Of<IImapAccountClient>((method, args) =>
        {
            switch (method)
            {
                case nameof(IImapAccountClient.ConnectAsync):
                    _connections++;
                    return _connectError is null ? Task.CompletedTask : Task.FromException(_connectError);
                case nameof(IImapAccountClient.FetchAttachmentListAsync):
                    return Task.FromResult<IReadOnlyList<MailAttachment>>([_pdf]);
                case nameof(IImapAccountClient.FindUidAsync):
                    return Task.FromResult<uint?>(((MailMessage)args[1]!).Uid);
                case nameof(IImapAccountClient.FetchBodyAsync):
                    return _body!.Task;
                case nameof(IImapAccountClient.FetchInlineImagesAsync):
                    _requestedContentIds.AddRange((IEnumerable<string>)args[2]!);
                    return Task.FromResult<IReadOnlyDictionary<string, byte[]>>(_inlineImages);
                case nameof(IImapAccountClient.DownloadAttachmentAsync):
                    ((Stream)args[3]!).Write("%PDF"u8);
                    return _downloadError is null ? Task.CompletedTask : Task.FromException(_downloadError);
                default:
                    return Task.CompletedTask;
            }
        });

        _viewModel = new ReadingPaneViewModel(
            messages, attachments, folders, accounts, Stub.Of<ICredentialStore>((_, _) => "password"), () => imap,
            new AppDataPaths(_root),
            new MessageActionService(messages, folders, new FakeOutboxStore(), new FakeOutboxProcessor(), new FakeMailSyncService()),
            new FakeSenderLogoService(), new BodyIndexer(messages, Stub.Of<ISearchIndex>((_, _) => Task.CompletedTask)),
            Stub.Of<ISettingsStore>((method, args) =>
            {
                if (method == "SetImageSenderAsync")
                    _imageSenders.Add((string)args[0]!);
                if (method == "GetQuoteFormattingEnabledAsync")
                    return Task.FromResult(_quoteFormatting);
                return method == "GetImageSendersAsync" ? Task.FromResult<IReadOnlyList<string>>(_imageSenders) : Task.CompletedTask;
            }),
            Stub.Of<IUnsubscriber>((_, args) =>
            {
                _unsubscribed.Add((Uri)args[0]!);
                return Task.CompletedTask;
            }));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("<html><head></head><body style=\"a>b\"><p>x &amp; y</p></body></html>", "<body style=\"a>b\"><div")]
    [InlineData("<p>x &amp; y</p>", "<div")]
    [InlineData(null, "white-space:pre-wrap")]
    public async Task ThePrintedPage_SaysWhoAndWhat_WithoutLettingTheSenderAddMarkup(string? html, string expected)
    {
        Assert.Null(_viewModel.GetPrintableHtml());
        _message.Subject = "<script>1</script>";
        _message.ToRecipients = "a@x;b@x";
        if (html is null)
            File.WriteAllText(_message.BodyTextPath!, "x & y <i>");
        else
            File.WriteAllText(_message.BodyHtmlPath = Path.Combine(_root, "body.html"), html);
        await _viewModel.LoadAsync(_message);

        var page = _viewModel.GetPrintableHtml()!;
        Assert.Contains(expected, page);
        Assert.Contains("x &amp; y", page);
        Assert.Contains("宛先: a@x; b@x", page);
        Assert.Contains("請求書.pdf", page);
        Assert.Contains("&lt;script&gt;", page);
        Assert.DoesNotContain("<script>", page);
        Assert.DoesNotContain("<i>", page);
    }

    [Theory]
    [InlineData("<mailto:u@x>, <https://x/u?a=1,2>", "List-Unsubscribe=One-Click", "https://x/u?a=1,2", true)]
    [InlineData("<https://x/u>,\r\n <mailto:u@x?subject=bye>", null, "mailto:u@x?subject=bye", false)]
    [InlineData("<http://x/very/\r\n long>", "List-Unsubscribe=One-Click", "http://x/very/long", false)]
    [InlineData("<javascript:alert(1)>", null, null, false)]
    [InlineData(null, "List-Unsubscribe=One-Click", null, false)]
    public async Task MailingLists_OfferAWayOut(string? header, string? post, string? address, bool isOneClick)
    {
        var link = UnsubscribeLink.FromHeaders(header, post);
        Assert.Equal(address is null ? null : new UnsubscribeLink(address, isOneClick), link);

        _message.Unsubscribe = link?.ToString() ?? "";
        File.WriteAllText(_message.BodyHtmlPath = Path.Combine(_root, "body.html"), "x");
        await _viewModel.LoadAsync(_message);
        Assert.Equal(link, _viewModel.UnsubscribeLink);
        if (isOneClick)
        {
            Assert.True(await _viewModel.UnsubscribeAsync(link!));
            Assert.Equal(address, _unsubscribed.Single().AbsoluteUri);
        }
    }

    [Fact]
    public async Task ASenderCanBeTrustedWithImages()
    {
        _message.FromAddress = "News@x";
        File.WriteAllText(_message.BodyHtmlPath = Path.Combine(_root, "body.html"), "<img src='https://x/a.png'>");
        await _viewModel.LoadAsync(_message);
        Assert.True(_viewModel.HasBlockedRemoteImages);
        await _viewModel.AlwaysLoadRemoteImagesCommand.ExecuteAsync(null);
        Assert.False(_viewModel.HasBlockedRemoteImages);

        _message.FromAddress = "news@X";
        await _viewModel.LoadAsync(_message);
        Assert.False(_viewModel.HasBlockedRemoteImages);
        Assert.Contains("https://x/a.png", _viewModel.HtmlBody);
        _message.FromAddress = "other@x";
        await _viewModel.LoadAsync(_message);
        Assert.True(_viewModel.HasBlockedRemoteImages);
    }

    [Theory]
    [InlineData("<div style=\"background:url('https://t.x/a')\">")]
    [InlineData("<div style=\"background:url(&quot;https://t.x/a&quot;)\">")]
    [InlineData("<table background='http://t.x/a'>")]
    [InlineData("<style>@import 'https://t.x/a';</style>")]
    [InlineData("<style>p{background:url( //t.x/a )}</style><p>x")]
    [InlineData("<img srcset='https://t.x/a 2x'>")]
    [InlineData("<img src='//t.x/a'>")]
    [InlineData("<video poster='https://t.x/a'></video>")]
    [InlineData("<svg><image xlink:href='https://t.x/a'/></svg>")]
    public async Task EveryKindOfRemoteContent_IsNoticed(string html)
    {
        File.WriteAllText(_message.BodyHtmlPath = Path.Combine(_root, "body.html"), html);
        await _viewModel.LoadAsync(_message);
        Assert.True(_viewModel.HasBlockedRemoteImages);
        Assert.Contains("default-src 'none'", _viewModel.HtmlBody);
        Assert.DoesNotContain("https: ", _viewModel.HtmlBody);
    }

    [Fact]
    public async Task CachedMessageWithoutAList_IsLookedUpOnce_AndGetsItsPaperclip()
    {
        await _viewModel.LoadAsync(_message);
        Assert.Same(_pdf, Assert.Single(_viewModel.Attachments));
        Assert.True(_viewModel.HasAttachments);
        Assert.True(_message.HasAttachments);

        await _viewModel.LoadAsync(_message);
        Assert.Single(_viewModel.Attachments);
        Assert.Equal(1, _connections);
    }

    [Fact]
    public async Task Offline_StillShowsTheBody_AndOnlyReportsWhenAttachmentsAreExpected()
    {
        _connectError = new ImapConnectionException("offline", new IOException());
        await _viewModel.LoadAsync(_message);
        Assert.Equal("body", _viewModel.PlainTextBody);
        Assert.Null(_viewModel.ErrorMessage);

        _message.HasAttachments = true;
        await _viewModel.LoadAsync(_message);
        Assert.Equal("body", _viewModel.PlainTextBody);
        Assert.NotNull(_viewModel.ErrorMessage);
    }

    [Fact]
    public async Task Download_StaysInItsDirectory_AndIsReused()
    {
        await _viewModel.LoadAsync(_message);
        var path = await _viewModel.GetAttachmentFileAsync(_pdf);

        Assert.Equal(Path.Combine(_root, "Attachments", _pdf.Id.ToString("N"), ".._請求書.pdf"), path);
        Assert.Equal("%PDF", await File.ReadAllTextAsync(path!));

        var connections = _connections;
        Assert.Equal(path, await _viewModel.GetAttachmentFileAsync(_pdf));
        Assert.Equal(connections, _connections);
    }

    [Fact]
    public async Task FailedDownload_ReportsAndLeavesNoPartialFile()
    {
        await _viewModel.LoadAsync(_message);
        _downloadError = new IOException("dropped");

        Assert.Null(await _viewModel.GetAttachmentFileAsync(_pdf));
        Assert.Contains("dropped", _viewModel.ErrorMessage);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "Attachments"), "*", SearchOption.AllDirectories));
        Assert.False(_viewModel.IsBusy);
    }

    [Fact]
    public async Task EmbeddedImages_AreMappedAndDownloadedOnce_WithoutCountingAsRemote()
    {
        _stored = [];
        _inlineImages = new() { ["logo@x"] = [1, 2, 3], ["bg 1@x"] = [4] };
        UseHtml("""
            <style>.a{background:url('cid:bg%201@x')}</style>
            <img src="cid:logo@x"><img src="CID:gone@x"><td background="cid:logo@x" style="background:url(&quot;cid:logo@x&quot;)">
            """);

        await _viewModel.LoadAsync(_message);
        Assert.DoesNotContain("cid:", _viewModel.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.False(_viewModel.HasBlockedRemoteImages);
        Assert.Equal(["bg 1@x", "gone@x", "logo@x"], _requestedContentIds.Order());

        // In document order: the style sheet, the two pictures, then the cell's two references.
        var urls = InlineUrls();
        Assert.Equal(5, urls.Count);
        Assert.Equal([4], await ReadInlineAsync(urls[0]));
        Assert.Equal([1, 2, 3], await ReadInlineAsync(urls[1]));
        Assert.Null(await _viewModel.GetInlineImagePathAsync(urls[2]));
        Assert.Equal(urls[1], urls[3]);
        Assert.Equal(urls[1], urls[4]);

        // Cached now, including the fact that one is missing.
        await _viewModel.LoadAsync(_message);
        Assert.Equal([1, 2, 3], await ReadInlineAsync(urls[1]));
        Assert.Equal(1, _connections);
    }

    [Fact]
    public async Task EmbeddedImages_ThatCameWithTheBody_AreNotFetchedAgain()
    {
        _message.IsBodyDownloaded = false;
        _body = new();
        _body.SetResult(new MessageBody(null, "<img src=\"cid:logo@x\">", new Dictionary<string, byte[]> { ["logo@x"] = [7] }));

        await _viewModel.LoadAsync(_message);

        Assert.Equal([7], await ReadInlineAsync(InlineUrls()[0]));
        Assert.Empty(_requestedContentIds);
        Assert.Equal(1, _connections);
    }

    [Fact]
    public async Task SlowBody_DoesNotReplaceTheMessageOpenedAfterIt()
    {
        var slow = new MailMessage
        {
            Id = Guid.NewGuid(), AccountId = _message.AccountId, FolderId = _message.FolderId, Uid = 2,
            Subject = "", FromDisplay = "", FromAddress = "", ToRecipients = "", Unsubscribe = "", Date = DateTimeOffset.UtcNow, IsRead = true,
        };
        _body = new();

        var slowLoad = _viewModel.LoadAsync(slow);
        await _viewModel.LoadAsync(_message);
        _body.SetResult(new MessageBody(null, "<p>slow</p>", new Dictionary<string, byte[]>()));
        await slowLoad;

        Assert.Equal("body", _viewModel.PlainTextBody);
        Assert.Null(_viewModel.HtmlBody);
        Assert.False(_viewModel.IsHtml);
        Assert.False(_viewModel.IsBusy);
        Assert.True(slow.IsBodyDownloaded);
    }

    [Fact]
    public async Task QuotableBody_WaitsForTheBody_AndPrefersTheHtml()
    {
        _message.IsBodyDownloaded = false;
        _body = new();
        var load = _viewModel.LoadAsync(_message);

        var quote = _viewModel.GetQuotableBodyAsync();
        Assert.False(quote.IsCompleted);
        _body.SetResult(new MessageBody("HTMLで表示してください", "<p>a</p><p>b</p>", new Dictionary<string, byte[]>()));
        await load;

        Assert.Equal("a\n\nb", await quote);
    }

    private bool _quoteFormatting = true;

    [Fact]
    public async Task QuotableHtml_BringsItsPictures_UnlessTurnedOff()
    {
        _message.IsBodyDownloaded = false;
        _body = new();
        _body.SetResult(new MessageBody(null, "<p>a</p><img src=\"cid:logo@x\">", new Dictionary<string, byte[]> { ["logo@x"] = [0x89, 0x50, 0x4E, 0x47] }));
        await _viewModel.LoadAsync(_message);

        Assert.Equal("<div><p>a</p><img src=\"data:image/png;base64,iVBORw==\"></div>", await _viewModel.GetQuotableHtmlAsync());
        _quoteFormatting = false;
        Assert.Null(await _viewModel.GetQuotableHtmlAsync());
    }

    [Fact]
    public async Task QuotableBody_FallsBackToTheText()
    {
        _stored = [];
        UseHtml("<img src='https://example.test/p.gif'>");
        await _viewModel.LoadAsync(_message);
        Assert.Equal("body", await _viewModel.GetQuotableBodyAsync());
    }

    [Fact]
    public async Task QuotableBody_ReportsABodyThatCouldNotBeLoaded()
    {
        _message.IsBodyDownloaded = false;
        _connectError = new ImapConnectionException("offline", new IOException());
        await _viewModel.LoadAsync(_message);
        await Assert.ThrowsAsync<ImapConnectionException>(_viewModel.GetQuotableBodyAsync);
    }

    [Fact]
    public async Task EmbeddedImages_Offline_ShowTheBodyWithAnError_AndAreRetried()
    {
        _stored = [];
        _inlineImages = new() { ["logo@x"] = [1] };
        UseHtml("<p>text</p><img src=\"cid:logo@x\">");
        _connectError = new ImapConnectionException("offline", new IOException());

        await _viewModel.LoadAsync(_message);
        Assert.Contains("text", _viewModel.HtmlBody);
        Assert.Null(await _viewModel.GetInlineImagePathAsync(InlineUrls()[0]));
        Assert.Contains("offline", _viewModel.ErrorMessage);

        _connectError = null;
        await _viewModel.LoadAsync(_message);
        Assert.Equal([1], await ReadInlineAsync(InlineUrls()[0]));
        Assert.Null(_viewModel.ErrorMessage);
    }

    [Theory]
    [InlineData("https://inline-image.invalid/../body.txt")]
    [InlineData("https://inline-image.invalid/00000000000000000000000000000000/..%5Cbody.txt")]
    [InlineData("https://inline-image.invalid/00000000000000000000000000000000/..\\body.txt")]
    [InlineData("https://example.com/x")]
    public async Task InlineImageUrls_CannotReachOtherFiles(string url) =>
        Assert.Null(await _viewModel.GetInlineImagePathAsync(url));

    [Fact]
    public async Task RemoteImages_AreStillBlocked()
    {
        _stored = [];
        UseHtml("<img src=\"https://tracker.example/p.gif\">");

        await _viewModel.LoadAsync(_message);

        Assert.DoesNotContain("tracker.example", _viewModel.HtmlBody);
        Assert.True(_viewModel.HasBlockedRemoteImages);
        Assert.Equal(0, _connections);
    }

    private void UseHtml(string html)
    {
        _message.BodyHtmlPath = Path.Combine(_root, "body.html");
        File.WriteAllText(_message.BodyHtmlPath, html);
    }

    private List<string> InlineUrls() =>
        Regex.Matches(_viewModel.HtmlBody!, @"https://inline-image\.invalid/[0-9a-fA-F/]+").Select(m => m.Value).ToList();

    private async Task<byte[]> ReadInlineAsync(string url) =>
        await File.ReadAllBytesAsync((await _viewModel.GetInlineImagePathAsync(url))!);

    // Interface stand-in answering every call through one delegate.
    public class Stub : DispatchProxy
    {
        private Func<string, object?[], object?> _handler = null!;

        public static T Of<T>(Func<string, object?[], object?> handler) where T : class
        {
            var proxy = Create<T, Stub>();
            ((Stub)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => _handler(method!.Name, args ?? []);
    }
}
