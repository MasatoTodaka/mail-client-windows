using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
using MimeKit;

namespace MailClient.ViewModels.Compose;

// M6: builds a real RFC 5322 message (via MimeKit) and queues it as an Outbox SendMessage
// action. Actual delivery is wired up in M7 once ISmtpSender exists — until then the action
// simply stays queued (OutboxProcessor reports it as not-yet-supported on each retry).
public sealed partial class ComposeViewModel(
    IAccountStore accountStore,
    IOutboxStore outboxStore,
    IOutboxProcessor outboxProcessor,
    AppDataPaths appDataPaths) : ViewModelBase
{
    // What iCloud accepts, and within the limits of the other big providers. Checked here because
    // a message the server turns down would sit in the Outbox without the user noticing.
    public const long MaxAttachmentBytes = 20_000_000;

    private Guid _accountId;
    private Task _forwardedAttachments = Task.CompletedTask;

    public ObservableCollection<ComposeAttachment> Attachments { get; } = [];

    [ObservableProperty]
    private long _totalAttachmentBytes;

    [ObservableProperty]
    private string _to = string.Empty;

    [ObservableProperty]
    private string _cc = string.Empty;

    [ObservableProperty]
    private string _subject = string.Empty;

    [ObservableProperty]
    private string _body = string.Empty;

    [ObservableProperty]
    private bool _isQueued;

    public void Prepare(ComposeMode mode, MailMessage sourceMessage, string? quotedBodyText)
    {
        _accountId = sourceMessage.AccountId;

        var quotedHeader = $"{sourceMessage.FromDisplay} ({sourceMessage.Date:yyyy/MM/dd HH:mm}) wrote:";
        var quotedBody = string.Join(
            '\n',
            (quotedBodyText ?? string.Empty).Split('\n').Select(line => $"> {line}"));

        switch (mode)
        {
            case ComposeMode.Reply:
                To = sourceMessage.FromAddress;
                Subject = EnsurePrefix(sourceMessage.Subject, "Re: ");
                Body = $"\n\n{quotedHeader}\n{quotedBody}";
                break;

            case ComposeMode.ReplyAll:
                To = string.Join("; ", new[] { sourceMessage.FromAddress }
                    .Concat(SplitAddresses(sourceMessage.ToRecipients))
                    .Concat(SplitAddresses(sourceMessage.CcRecipients))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
                Subject = EnsurePrefix(sourceMessage.Subject, "Re: ");
                Body = $"\n\n{quotedHeader}\n{quotedBody}";
                break;

            case ComposeMode.Forward:
                To = string.Empty;
                Subject = EnsurePrefix(sourceMessage.Subject, "Fwd: ");
                Body = $"\n\n--- Forwarded message ---\nFrom: {sourceMessage.FromDisplay} <{sourceMessage.FromAddress}>\nSubject: {sourceMessage.Subject}\n\n{quotedBodyText}";
                break;
        }
    }

    public void AddFiles(IEnumerable<string> paths)
    {
        ErrorMessage = null;
        foreach (var path in paths)
        {
            if (Attachments.Any(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)))
                continue;

            var file = new FileInfo(path);
            if (!file.Exists)
                ErrorMessage = $"ファイルが見つかりません: {file.Name}";
            else if (Attachments.Sum(a => a.Size) + file.Length > MaxAttachmentBytes)
                ErrorMessage = $"「{file.Name}」を添付できません。{SizeLimitMessage}";
            else
                Attachments.Add(new ComposeAttachment(file.Name, MimeTypes.GetMimeType(file.Name)) { Path = path, Size = file.Length });
        }
        UpdateTotal();
    }

    [RelayCommand]
    private void RemoveAttachment(ComposeAttachment attachment)
    {
        Attachments.Remove(attachment);
        UpdateTotal();
    }

    private void UpdateTotal() => TotalAttachmentBytes = Attachments.Sum(a => a.Size);

    // Fills in the original message's attachments in the background; sending waits for them.
    public Task AddForwardedAttachmentsAsync(
        Func<Task<IReadOnlyList<MailAttachment>>> getAttachments, Func<MailAttachment, Task<string>> download) =>
        _forwardedAttachments = LoadForwardedAttachmentsAsync(getAttachments, download);

    private async Task LoadForwardedAttachmentsAsync(
        Func<Task<IReadOnlyList<MailAttachment>>> getAttachments, Func<MailAttachment, Task<string>> download)
    {
        List<(MailAttachment Source, ComposeAttachment Target)> pending = [];
        try
        {
            foreach (var source in await getAttachments())
            {
                var target = new ComposeAttachment(source.FileName, source.ContentType) { Size = source.Size, IsLoading = true };
                Attachments.Add(target);
                pending.Add((source, target));
            }
            UpdateTotal();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"元のメールの添付ファイルを確認できませんでした。このまま送信すると添付されません: {ex.Message}";
            return;
        }

        foreach (var (source, target) in pending)
        {
            if (!Attachments.Contains(target))
                continue; // removed by the user meanwhile

            try
            {
                target.Path = await download(source);
                target.Size = new FileInfo(target.Path).Length;
                UpdateTotal();
            }
            catch (Exception ex)
            {
                target.HasFailed = true;
                ErrorMessage = $"「{source.FileName}」を取得できませんでした: {ex.Message}";
            }
            finally
            {
                target.IsLoading = false;
            }
        }
    }

    private static string SizeLimitMessage => $"添付できるのは合計 {MaxAttachmentBytes / 1_000_000} MB までです。";

    [RelayCommand]
    private async Task SendAsync()
    {
        ErrorMessage = null;

        if (string.IsNullOrWhiteSpace(To))
        {
            ErrorMessage = "宛先を入力してください。";
            return;
        }

        var account = await accountStore.GetByIdAsync(_accountId, CancellationToken.None);
        if (account is null)
        {
            ErrorMessage = "送信元アカウントが見つかりません。";
            return;
        }

        IsBusy = true;
        try
        {
            if (!_forwardedAttachments.IsCompleted)
            {
                await _forwardedAttachments;
                if (ErrorMessage is not null)
                    return; // the user hasn't seen this yet; sending again goes ahead without
            }

            var attachments = Attachments.ToList();
            if (attachments.FirstOrDefault(a => a.HasFailed) is { } failed)
            {
                ErrorMessage = $"「{failed.FileName}」は取得できていないため送信できません。添付から外すか、もう一度転送してください。";
                return;
            }
            if (attachments.Sum(a => a.Size) > MaxAttachmentBytes)
            {
                ErrorMessage = $"添付ファイルが大きすぎます。{SizeLimitMessage}";
                return;
            }

            var mimeMessage = new MimeMessage();
            mimeMessage.Date = DateTimeOffset.Now;
            mimeMessage.From.Add(MailboxAddress.Parse(account.EmailAddress));
            foreach (var address in SplitAddresses(To))
                mimeMessage.To.Add(MailboxAddress.Parse(address));
            foreach (var address in SplitAddresses(Cc))
                mimeMessage.Cc.Add(MailboxAddress.Parse(address));
            mimeMessage.Subject = Subject;
            var body = Body.ReplaceLineEndings("\r\n"); // an edited TextBox separates lines with a bare CR

            Directory.CreateDirectory(appDataPaths.OutboxDirectory);
            var actionId = Guid.NewGuid();
            var emlPath = Path.Combine(appDataPaths.OutboxDirectory, $"{actionId}.eml");
            await Task.Run(async () => // encoding megabytes would freeze the window
            {
                mimeMessage.Body = await BuildBodyAsync(body, attachments);
                await using var stream = File.Create(emlPath);
                await mimeMessage.WriteToAsync(stream);
            });

            var action = new OutboxAction
            {
                Id = actionId,
                AccountId = account.Id,
                Type = OutboxActionType.SendMessage,
                PayloadJson = JsonSerializer.Serialize(new OutboxSendPayload(emlPath)),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await outboxStore.EnqueueAsync(action, CancellationToken.None);
            _ = outboxProcessor.ProcessAsync(account.Id, CancellationToken.None);

            IsQueued = true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"送信キューへの登録に失敗しました: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static async Task<MimeEntity> BuildBodyAsync(string body, IReadOnlyList<ComposeAttachment> attachments)
    {
        var builder = new BodyBuilder { TextBody = body };
        foreach (var attachment in attachments)
        {
            var contentType = ContentType.TryParse(attachment.ContentType, out var parsed)
                ? parsed
                : new ContentType("application", "octet-stream");
            var entity = builder.Attachments.Add(attachment.FileName, await File.ReadAllBytesAsync(attachment.Path!), contentType);

            // Text would otherwise travel as text, and have its line endings rewritten.
            if (entity is MimePart part)
                part.ContentTransferEncoding = ContentEncoding.Base64;
        }
        return builder.ToMessageBody();
    }

    private static string EnsurePrefix(string subject, string prefix) =>
        subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? subject : prefix + subject;

    private static IEnumerable<string> SplitAddresses(string? joined) =>
        (joined ?? string.Empty)
            .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
