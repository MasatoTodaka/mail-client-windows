using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;
using MailClient.ViewModels.Shell;
using MimeKit;

namespace MailClient.ViewModels.Compose;

// M6: builds a real RFC 5322 message (via MimeKit) and queues it as an Outbox SendMessage
// action. While it is being written it is saved as a draft every so often.
public sealed partial class ComposeViewModel(
    IAccountStore accountStore,
    IOutboxStore outboxStore,
    IOutboxProcessor outboxProcessor,
    AppDataPaths appDataPaths,
    IDraftStore draftStore,
    IContactStore contactStore) : ViewModelBase
{
    // What iCloud accepts, and within the limits of the other big providers. Checked here because
    // a message the server turns down would sit in the Outbox without the user noticing.
    public const long MaxAttachmentBytes = 20_000_000;

    private static readonly TimeSpan AutoSaveDelay = TimeSpan.FromSeconds(2);

    // Time to notice a mistake, during which sending can be taken back.
    public static readonly TimeSpan SendDelay = TimeSpan.FromSeconds(10);

    public OutboxAction? QueuedAction { get; private set; }

    private Guid _accountId;
    private ReplyContext? _reply;
    private string _signatureBlock = string.Empty;
    private IReadOnlyList<Contact>? _contacts;

    private Guid _draftId = Guid.NewGuid();
    private bool _isOpenedDraft;
    private bool _isDraftSaved;
    private bool _isFinished; // sent, discarded or closed: nothing may be saved any more
    private string? _untouched; // content before the user did anything; null = not prepared yet
    private CancellationTokenSource? _autoSaveCts;
    private readonly SemaphoreSlim _draftGate = new(1, 1);
    private Task _forwardedAttachments = Task.CompletedTask;

    public ObservableCollection<ComposeAttachment> Attachments { get; } = [];

    [ObservableProperty]
    private long _totalAttachmentBytes;

    [ObservableProperty]
    private string _to = string.Empty;

    [ObservableProperty]
    private string _cc = string.Empty;

    [ObservableProperty]
    private string _bcc = string.Empty;

    [ObservableProperty]
    private bool _isBccVisible;

    [ObservableProperty]
    private string _subject = string.Empty;

    [ObservableProperty]
    private string _body = string.Empty;

    // null = without formatting, in which case Body is the message. As the editor gives it, that is,
    // only fit to be saved or sent once cleaned.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFormatted))]
    private string? _htmlBody;

    public bool IsFormatted => HtmlBody is not null;

    // Gets the latest from the editor, which otherwise follows with a little delay.
    public Func<Task>? UpdateFromEditor { get; set; }

    // HtmlBody was changed by other means than the editor.
    public event EventHandler? EditorOutdated;

    public void StartFormatting()
    {
        var isUntouched = !HasChanges;
        HtmlBody ??= RichText.FromText(Body, _signatureBlock);
        if (isUntouched)
            _untouched = Snapshot();
    }

    public async Task StopFormattingAsync()
    {
        if (UpdateFromEditor is { } update)
            await update();
        Body = await GetTextAsync();
        HtmlBody = null;
    }

    private async Task<string> GetTextAsync() =>
        HtmlBody is { } html ? await Task.Run(() => HtmlToText.Convert(html)) : Body.ReplaceLineEndings("\n");

    [ObservableProperty]
    private bool _isQueued;

    // Only filled for a new message; a reply goes out from the account that got the original.
    public ObservableCollection<Account> Accounts { get; } = [];

    [ObservableProperty]
    private Account? _selectedAccount;

    [ObservableProperty]
    private bool _canChooseAccount;

    public async Task PrepareNewAsync(Guid? accountId, MailtoLink? link = null)
    {
        foreach (var account in await accountStore.GetAllAsync(CancellationToken.None))
            Accounts.Add(account);
        SelectedAccount = Accounts.FirstOrDefault(a => a.Id == accountId) ?? Accounts.FirstOrDefault();
        CanChooseAccount = Accounts.Count > 1;
        if (SelectedAccount is null)
            ErrorMessage = "送信元アカウントが見つかりません。";
        if (link is not null)
            (To, Cc, Subject, Body) = (link.To, link.Cc, link.Subject, link.Body + Body);
        _untouched = Snapshot();
    }

    partial void OnSelectedAccountChanged(Account? value)
    {
        if (value is null)
            return;

        if (IsFormatted)
        {
            _ = ChangeFormattedAccountAsync(value);
            return;
        }

        var isUntouched = _untouched is null || !HasChanges;
        _accountId = value.Id;
        var body = Body.ReplaceLineEndings("\n");
        var signatureBlock = SignatureBlock(value.Signature);
        if (body.EndsWith(_signatureBlock, StringComparison.Ordinal))
            Body = body[..^_signatureBlock.Length] + signatureBlock;
        _signatureBlock = signatureBlock;
        if (isUntouched)
            _untouched = Snapshot();
    }

    private async Task ChangeFormattedAccountAsync(Account account)
    {
        _accountId = account.Id;
        try
        {
            if (UpdateFromEditor is { } update)
                await update();
        }
        catch
        {
            return; // only the signature stays as it was
        }
        if (HtmlBody is not { } html || _accountId != account.Id)
            return;

        var isUntouched = !HasChanges;
        var signatureBlock = SignatureBlock(account.Signature);
        HtmlBody = RichText.ReplaceSignature(html, _signatureBlock, signatureBlock);
        _signatureBlock = signatureBlock;
        if (isUntouched)
            _untouched = Snapshot();
        if (HtmlBody != html)
            EditorOutdated?.Invoke(this, EventArgs.Empty);
    }

    // Leaves an empty line to start writing in above it.
    private static string SignatureBlock(string? signature) =>
        string.IsNullOrWhiteSpace(signature) ? string.Empty : $"\n\n{signature.ReplaceLineEndings("\n").TrimEnd()}";

    public async Task PrepareAsync(ComposeMode mode, MailMessage sourceMessage, string? quotedBodyText, string? quotedHtml = null)
    {
        var account = await accountStore.GetByIdAsync(sourceMessage.AccountId, CancellationToken.None);
        Prepare(mode, sourceMessage, quotedBodyText, account?.Signature, account?.EmailAddress, quotedHtml);
    }

    // quotedHtml: the same with its formatting, see QuotedHtml. null = write without formatting.
    public void Prepare(
        ComposeMode mode, MailMessage sourceMessage, string? quotedBodyText, string? signature = null, string? ownAddress = null,
        string? quotedHtml = null)
    {
        _accountId = sourceMessage.AccountId;
        if (mode != ComposeMode.Forward)
            _reply = new ReplyContext(sourceMessage.Id, sourceMessage.MessageId, sourceMessage.References);

        var lead = mode == ComposeMode.Forward
            ? $"\n\n{ForwardLine}\nFrom: {sourceMessage.FromDisplay} <{sourceMessage.FromAddress}>\nSubject: {sourceMessage.Subject}\n"
            : $"\n\n{sourceMessage.FromDisplay} ({sourceMessage.Date:yyyy/MM/dd HH:mm}) wrote:";
        var quotedBody = string.Join(
            '\n',
            (quotedBodyText ?? string.Empty).Split('\n').Select(line => $"> {line}"));

        switch (mode)
        {
            case ComposeMode.Reply:
            case ComposeMode.ReplyAll:
                (To, Cc) = Recipients(sourceMessage, ownAddress, all: mode == ComposeMode.ReplyAll);
                Subject = EnsurePrefix(sourceMessage.Subject, "Re: ");
                Body = $"{lead}\n{quotedBody}";
                break;

            case ComposeMode.Forward:
                To = string.Empty;
                Subject = EnsurePrefix(sourceMessage.Subject, "Fwd: ");
                Body = $"{lead}\n{quotedBodyText}";
                break;
        }
        Body = SignatureBlock(signature) + Body;
        if (quotedHtml is not null)
        {
            HtmlBody = RichText.FromText(SignatureBlock(signature) + lead, string.Empty) + (mode == ComposeMode.Forward
                ? quotedHtml
                : $"<blockquote style=\"margin:0 0 0 4px;padding-left:10px;border-left:2px solid #bbb;color:inherit\">{quotedHtml}</blockquote>");
        }
        _untouched = Snapshot();
    }

    private const string ForwardLine = "--- Forwarded message ---";

    private static (string To, string Cc) Recipients(MailMessage source, string? ownAddress, bool all)
    {
        bool IsOwn(string address) => address.Equals(ownAddress, StringComparison.OrdinalIgnoreCase);

        var to = SplitAddresses(source.ToRecipients).ToList();
        List<string> main = string.IsNullOrWhiteSpace(source.ReplyTo) ? [source.FromAddress] : SplitAddresses(source.ReplyTo).ToList();

        // Following up on one's own message is meant for those who got it.
        if (IsOwn(source.FromAddress) && to.Any(a => !IsOwn(a)))
            main = to.Where(a => !IsOwn(a)).ToList();
        if (!all)
            return (Join(main), string.Empty);

        // Everyone stays where they were, and nobody gets it twice.
        var others = main.Concat(to).Where(a => !IsOwn(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (others.Count == 0)
            others = main;
        var cc = SplitAddresses(source.CcRecipients)
            .Where(a => !IsOwn(a)).Except(others, StringComparer.OrdinalIgnoreCase);
        return (Join(others), Join(cc));

        static string Join(IEnumerable<string> addresses) => string.Join("; ", addresses);
    }

    public void Open(Draft draft)
    {
        _draftId = draft.Id;
        _accountId = draft.AccountId;
        _reply = draft.Reply;
        _isOpenedDraft = _isDraftSaved = true;
        (To, Cc, Bcc, Subject, Body) = (draft.To, draft.Cc, draft.Bcc, draft.Subject, draft.Body);
        HtmlBody = draft.HtmlBody is null ? null : RichText.Clean(draft.HtmlBody);
        IsBccVisible = Bcc.Length > 0;

        foreach (var saved in draft.Attachments)
        {
            var file = saved.Path is null ? null : new FileInfo(saved.Path);
            Attachments.Add(file is { Exists: true }
                ? new ComposeAttachment(saved.FileName, saved.ContentType) { Path = saved.Path, Size = file.Length }
                : new ComposeAttachment(saved.FileName, saved.ContentType) { HasFailed = true });
        }
        UpdateTotal();
        if (Attachments.FirstOrDefault(a => a.HasFailed) is { } missing)
            ErrorMessage = $"「{missing.FileName}」が見つかりません。もう一度添付してください。";
        _untouched = Snapshot();
    }

    // Whether closing the window would lose something the user did.
    public bool HasChanges => !_isFinished && _untouched is not null && Snapshot() != _untouched;

    // An edited TextBox separates lines with a bare CR, which is no change by itself.
    private string Snapshot() => string.Join('\0',
        [To, Cc, Bcc, Subject, HtmlBody ?? Body.ReplaceLineEndings("\n"), .. Attachments.Select(a => a.Path ?? a.FileName)]);

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(To) or nameof(Cc) or nameof(Bcc) or nameof(Subject) or nameof(Body) or nameof(HtmlBody) or nameof(TotalAttachmentBytes))
            _ = AutoSaveAsync();
    }

    private async Task AutoSaveAsync()
    {
        _autoSaveCts?.Cancel();
        if (_untouched is null || _isFinished)
            return;

        var cts = _autoSaveCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(AutoSaveDelay, cts.Token);
            if (HasChanges)
                await SaveDraftAsync();
        }
        catch
        {
            // Superseded by further typing, or not saved: tried again with the next change, and
            // when the window is closed (where a failure is reported).
        }
    }

    public async Task SaveDraftAsync()
    {
        await _draftGate.WaitAsync();
        try
        {
            if (_isFinished)
                return;

            var (html, text) = (HtmlBody, await GetTextAsync());
            await draftStore.SaveAsync(new Draft
            {
                Id = _draftId,
                AccountId = _accountId,
                To = To,
                Cc = Cc,
                Bcc = Bcc,
                Subject = Subject,
                Body = text,
                HtmlBody = html is null ? null : await Task.Run(() => RichText.Clean(html)),
                Attachments = Attachments.Select(a => new DraftAttachment(a.FileName, a.ContentType, a.Path)).ToList(),
                Reply = _reply,
                UpdatedAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None);
            _isDraftSaved = true;
        }
        finally
        {
            _draftGate.Release();
        }
    }

    // Closes a message without changes: whatever was saved on the way is no longer wanted either,
    // unless it was a draft to begin with.
    public Task CloseUnchangedAsync() => _isOpenedDraft ? FinishAsync(deleteDraft: false) : FinishAsync(deleteDraft: true);

    public async Task SaveAndCloseAsync()
    {
        await SaveDraftAsync();
        await FinishAsync(deleteDraft: false);
    }

    public Task DiscardAsync() => FinishAsync(deleteDraft: true);

    private async Task FinishAsync(bool deleteDraft)
    {
        _autoSaveCts?.Cancel();
        await _draftGate.WaitAsync();
        try
        {
            if (deleteDraft && _isDraftSaved)
            {
                await draftStore.DeleteAsync(_draftId, CancellationToken.None);
                DraftFiles.Delete(appDataPaths, _draftId);
            }
            _isFinished = true;
        }
        finally
        {
            _draftGate.Release();
        }
    }

    public async Task<IReadOnlyList<Contact>> SuggestRecipientsAsync(string text)
    {
        try
        {
            _contacts ??= await contactStore.GetAllAsync(CancellationToken.None);
        }
        catch
        {
            return []; // only a convenience
        }
        return RecipientText.Suggest(text, _contacts);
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
    private Task SendAsync() => SendAsync(null);

    [RelayCommand]
    private Task ScheduleAsync(DateTimeOffset time)
    {
        if (time > DateTimeOffset.Now.AddSeconds(30) && time < DateTimeOffset.Now.AddYears(1))
            return SendAsync(time);
        ErrorMessage = "送信する日時は、今より後の1年以内にしてください。";
        return Task.CompletedTask;
    }

    // scheduledFor: null = now.
    private async Task SendAsync(DateTimeOffset? scheduledFor)
    {
        // "Now" and "later" are commands of their own, which don't wait for each other.
        if (_isSending || _isFinished)
            return;

        _isSending = true;
        try
        {
            await QueueAsync(scheduledFor);
        }
        finally
        {
            _isSending = false;
        }
    }

    private bool _isSending;

    private async Task QueueAsync(DateTimeOffset? scheduledFor)
    {
        ErrorMessage = null;

        var recipients = SplitAddresses(To).Concat(SplitAddresses(Cc)).Concat(SplitAddresses(Bcc)).ToList();
        if (recipients.Count == 0)
        {
            ErrorMessage = "宛先を入力してください。";
            return;
        }

        if (recipients.FirstOrDefault(a => !IsAddress(a)) is { } invalid)
        {
            ErrorMessage = $"「{invalid}」は正しいメールアドレスではありません。";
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
            if (UpdateFromEditor is { } update)
                await update();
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
            if (attachments.Count == 0 && ConfirmWithoutAttachment is { } confirm
                && MentionsAttachment(await GetTextAsync(), account.Signature) && !await confirm())
                return;

            var html = HtmlBody;
            if (attachments.Sum(a => a.Size) + (html is null ? 0 : RichText.PictureBytes(html)) > MaxAttachmentBytes)
            {
                ErrorMessage = $"{(html is null ? "添付ファイル" : "添付ファイルと本文の画像")}が大きすぎます。{SizeLimitMessage}";
                return;
            }

            var mimeMessage = new MimeMessage();
            mimeMessage.Date = scheduledFor?.ToLocalTime() ?? DateTimeOffset.Now;
            mimeMessage.From.Add(MailboxAddress.Parse(account.EmailAddress));
            foreach (var address in SplitAddresses(To))
                mimeMessage.To.Add(MailboxAddress.Parse(address));
            foreach (var address in SplitAddresses(Cc))
                mimeMessage.Cc.Add(MailboxAddress.Parse(address));
            // The SMTP client leaves this header out of what it sends; only the copy in Sent has it.
            foreach (var address in SplitAddresses(Bcc))
                mimeMessage.Bcc.Add(MailboxAddress.Parse(address));
            mimeMessage.Subject = Subject;
            AddThreadHeaders(mimeMessage);
            var body = Body.ReplaceLineEndings("\r\n"); // an edited TextBox separates lines with a bare CR

            Directory.CreateDirectory(appDataPaths.OutboxDirectory);
            var actionId = Guid.NewGuid();
            var emlPath = Path.Combine(appDataPaths.OutboxDirectory, $"{actionId}.eml");
            await Task.Run(async () => // encoding megabytes would freeze the window
            {
                mimeMessage.Body = await BuildBodyAsync(body, html, attachments);
                await using var stream = File.Create(emlPath);
                await mimeMessage.WriteToAsync(stream);
            });

            var action = new OutboxAction
            {
                Id = actionId,
                AccountId = account.Id,
                Type = OutboxActionType.SendMessage,
                PayloadJson = JsonSerializer.Serialize(new OutboxSendPayload(emlPath, _reply?.AnswersMessageId)),
                CreatedAt = DateTimeOffset.UtcNow,
                NotBefore = scheduledFor?.ToUniversalTime() ?? DateTimeOffset.UtcNow + SendDelay,
                IsScheduled = scheduledFor is not null,
            };
            await outboxStore.EnqueueAsync(action, CancellationToken.None);
            _ = outboxProcessor.ProcessAsync(account.Id, CancellationToken.None);

            try
            {
                await FinishAsync(deleteDraft: true);
            }
            catch
            {
                _isFinished = true; // a leftover draft must not make the message look unsent
            }
            QueuedAction = action;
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

    // Asks the user whether to send a message that speaks of an attachment without having one.
    public Func<Task<bool>>? ConfirmWithoutAttachment { get; set; }

    // Only going by what the user wrote, not by what is quoted or always there.
    private static bool MentionsAttachment(string text, string? signature)
    {
        var lines = text.Split('\n').TakeWhile(l => l.TrimEnd() != ForwardLine)
            .Where(l => !l.StartsWith('>') && !l.TrimEnd().EndsWith(") wrote:", StringComparison.Ordinal))
            .Except((signature ?? string.Empty).ReplaceLineEndings("\n").Split('\n'));
        return lines.Any(l => AttachmentWord().IsMatch(l));
    }

    [GeneratedRegex(@"添付|\battach(?:ed|ments?|ing)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex AttachmentWord();

    private static bool IsAddress(string text) =>
        MailboxAddress.TryParse(text, out var mailbox) && mailbox.Address.Contains('@');

    // Lets other mail apps show the reply in the same conversation.
    private void AddThreadHeaders(MimeMessage message)
    {
        if (_reply?.InReplyTo is not { Length: > 0 } inReplyTo)
            return;

        try
        {
            message.InReplyTo = inReplyTo;
            foreach (var id in (_reply.References ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Append(inReplyTo).Distinct())
                message.References.Add(id);
        }
        catch (ArgumentException)
        {
            // The original has a malformed id; the reply can do without.
        }
    }

    private static async Task<MimeEntity> BuildBodyAsync(string body, string? html, IReadOnlyList<ComposeAttachment> attachments)
    {
        var builder = new BodyBuilder { TextBody = body };
        if (html is not null)
            RichText.Apply(builder, html);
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
