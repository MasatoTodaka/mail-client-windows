using System.Reflection;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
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
            Subject = "", FromDisplay = "", FromAddress = "", ToRecipients = "", Date = DateTimeOffset.UtcNow,
            Snippet = "body", IsRead = true, IsBodyDownloaded = true, BodyTextPath = bodyPath,
        };
        _pdf = new MailAttachment
        {
            Id = Guid.NewGuid(), MessageId = _message.Id, FileName = "../請求書.pdf",
            ContentType = "application/pdf", PartSpecifier = "2",
        };

        var messages = Stub.Of<IMessageStore>((_, _) => Task.CompletedTask);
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
            new FakeSenderLogoService());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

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
