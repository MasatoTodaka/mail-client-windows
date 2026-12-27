using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Core.Text;
using MailClient.ViewModels.Compose;
using MimeKit;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class ComposeAttachmentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mailclient-test-").FullName;
    private readonly List<OutboxAction> _queued = [];
    private readonly ComposeViewModel _viewModel;
    private readonly MailMessage _source = new()
    {
        Id = Guid.NewGuid(), AccountId = Guid.NewGuid(), FolderId = Guid.NewGuid(), Uid = 1,
        Subject = "hi", FromDisplay = "", FromAddress = "a@example.test", ToRecipients = "", Date = DateTimeOffset.UtcNow,
    };

    public ComposeAttachmentTests()
    {
        var accounts = Stub.Of<IAccountStore>((_, _) => Task.FromResult<Account?>(new Account
        {
            Id = _source.AccountId, DisplayName = "", EmailAddress = "me@example.test",
            ImapHost = "", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "",
            SmtpHost = "", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "",
        }));
        var outbox = Stub.Of<IOutboxStore>((_, args) =>
        {
            _queued.Add((OutboxAction)args[0]!);
            return Task.CompletedTask;
        });
        _viewModel = new ComposeViewModel(accounts, outbox, new FakeOutboxProcessor(), new AppDataPaths(_root),
            Stub.Of<IDraftStore>((_, _) => Task.CompletedTask), Stub.Of<IContactStore>((_, _) => throw new NotImplementedException()));
        _viewModel.Prepare(ComposeMode.Forward, _source, "text");
        _viewModel.To = "b@example.test";
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Files_ArriveByteForByte_WithTheirNames()
    {
        byte[] text = [.. "日本語\nLF only\r\nmixed\n"u8], binary = [0, 255, 13, 10, 10];
        _viewModel.AddFiles([Write("請求書 12月.txt", text), Write("data.bin", binary)]);

        var parts = (await SendAsync()).Attachments.Cast<MimePart>().ToList();

        Assert.Equal(["請求書 12月.txt", "data.bin"], parts.Select(p => p.FileName));
        Assert.Equal(["text/plain", "application/octet-stream"], parts.Select(p => p.ContentType.MimeType));
        Assert.Equal(text, Decode(parts[0]));
        Assert.Equal(binary, Decode(parts[1]));
    }

    [Fact]
    public async Task WithoutAttachments_StaysPlainText()
    {
        Assert.IsType<TextPart>((await SendAsync()).Body);
    }

    [Fact]
    public async Task LinesEditedInTheTextBox_AreSentAsLines()
    {
        _viewModel.Body = "一行目\r二行目\r\n三行目\n四行目";
        var text = Assert.IsType<TextPart>((await SendAsync()).Body).Text;
        // TextPart hands text out with the line endings of the platform the tests run on.
        Assert.Equal(string.Join(Environment.NewLine, "一行目", "二行目", "三行目", "四行目"), text.TrimEnd());
    }

    [Fact]
    public void Files_OverTheLimit_AreRefused_AndDuplicatesIgnored()
    {
        var big = Write("big.bin", new byte[ComposeViewModel.MaxAttachmentBytes]);
        _viewModel.AddFiles([big, big]);
        Assert.Single(_viewModel.Attachments);
        Assert.Null(_viewModel.ErrorMessage);

        _viewModel.AddFiles([Write("one.bin", [1])]);
        Assert.Single(_viewModel.Attachments);
        Assert.Contains("one.bin", _viewModel.ErrorMessage);
        Assert.Equal(ComposeViewModel.MaxAttachmentBytes, _viewModel.TotalAttachmentBytes);

        _viewModel.RemoveAttachmentCommand.Execute(_viewModel.Attachments[0]);
        Assert.Equal(0, _viewModel.TotalAttachmentBytes);
    }

    [Fact]
    public async Task Forward_WaitsForTheOriginalAttachments()
    {
        var download = new TaskCompletionSource<string>();
        _ = _viewModel.AddForwardedAttachmentsAsync(List("a.pdf"), _ => download.Task);
        Assert.True(Assert.Single(_viewModel.Attachments).IsLoading);

        var send = _viewModel.SendCommand.ExecuteAsync(null);
        Assert.Empty(_queued);
        download.SetResult(Write("cached", [1, 2]));
        await send;

        var part = Assert.IsType<MimePart>(Assert.Single(Sent().Attachments));
        Assert.Equal("a.pdf", part.FileName);
        Assert.Equal([1, 2], Decode(part));
    }

    [Fact]
    public async Task Forward_CarriesAnAttachedMessage()
    {
        var eml = Write("inner.eml", [.. "Subject: inner\r\n\r\nhello\r\n"u8]);
        await _viewModel.AddForwardedAttachmentsAsync(List("inner.eml", "message/rfc822"), _ => Task.FromResult(eml));

        var part = Assert.IsType<MessagePart>(Assert.Single((await SendAsync()).Attachments));
        Assert.Equal("inner", part.Message!.Subject);
    }

    [Fact]
    public async Task Forward_DoesNotSilentlyDropAnAttachmentThatFailed()
    {
        await _viewModel.AddForwardedAttachmentsAsync(List("a.pdf"), _ => throw new IOException("offline"));
        Assert.Contains("offline", _viewModel.ErrorMessage);

        await _viewModel.SendCommand.ExecuteAsync(null);
        Assert.Empty(_queued);
        Assert.Contains("a.pdf", _viewModel.ErrorMessage);

        _viewModel.RemoveAttachmentCommand.Execute(_viewModel.Attachments[0]);
        await _viewModel.SendCommand.ExecuteAsync(null);
        Assert.Single(_queued);
    }

    [Fact]
    public async Task Forward_TellsWhenTheListIsUnavailable_BeforeSending()
    {
        var list = new TaskCompletionSource<IReadOnlyList<MailAttachment>>();
        _ = _viewModel.AddForwardedAttachmentsAsync(() => list.Task, _ => throw new InvalidOperationException());

        var send = _viewModel.SendCommand.ExecuteAsync(null);
        list.SetException(new IOException("offline"));
        await send;

        Assert.Empty(_queued);
        Assert.Contains("offline", _viewModel.ErrorMessage);
    }

    [Fact]
    public void UniquePath_NeverPointsAtAnExistingFile()
    {
        Assert.Equal(Path.Combine(_root, "a.pdf"), SafeFileName.UniquePath(_root, "a.pdf"));
        Write("a.pdf", []);
        Write("a (2).pdf", []);
        Assert.Equal(Path.Combine(_root, "a (3).pdf"), SafeFileName.UniquePath(_root, "a.pdf"));
    }

    private Func<Task<IReadOnlyList<MailAttachment>>> List(string name, string type = "application/pdf") =>
        () => Task.FromResult<IReadOnlyList<MailAttachment>>(
            [new() { Id = Guid.NewGuid(), MessageId = _source.Id, FileName = name, ContentType = type, PartSpecifier = "2" }]);

    private string Write(string name, byte[] content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private async Task<MimeMessage> SendAsync()
    {
        await _viewModel.SendCommand.ExecuteAsync(null);
        Assert.Null(_viewModel.ErrorMessage);
        return Sent();
    }

    private MimeMessage Sent()
    {
        Assert.Single(_queued);
        return MimeMessage.Load(Assert.Single(Directory.GetFiles(Path.Combine(_root, "Outbox"))));
    }

    private static byte[] Decode(MimePart part)
    {
        using var stream = new MemoryStream();
        part.Content!.DecodeTo(stream);
        return stream.ToArray();
    }
}
