using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Core.Text;
using MailClient.ViewModels.Common;
using MimeKit;

namespace MailClient.ViewModels.Compose;

// Everything written but not on its way yet: drafts, and messages that couldn't be sent. One
// instance, shared by the sidebar (counts) and the window listing them.
public sealed partial class OutgoingViewModel : ViewModelBase
{
    private readonly IOutboxStore _outboxStore;
    private readonly IOutboxProcessor _outboxProcessor;
    private readonly IDraftStore _draftStore;
    private readonly AppDataPaths _appDataPaths;
    private int _refreshes;

    public OutgoingViewModel(
        IOutboxStore outboxStore, IOutboxProcessor outboxProcessor, IDraftStore draftStore, AppDataPaths appDataPaths, IUiDispatcher uiDispatcher)
    {
        _outboxStore = outboxStore;
        _outboxProcessor = outboxProcessor;
        _draftStore = draftStore;
        _appDataPaths = appDataPaths;
        outboxProcessor.SendFailed += (_, _) => uiDispatcher.Post(() => _ = RefreshAsync());
        outboxProcessor.MessageSent += (_, _) => uiDispatcher.Post(() => _ = RefreshAsync());
    }

    public ObservableCollection<UnsentItem> Unsent { get; } = [];
    public ObservableCollection<Draft> Drafts { get; } = [];

    // Not counting those merely waiting their turn, which takes a moment for every message.
    [ObservableProperty]
    private int _failedCount;

    [ObservableProperty]
    private int _draftCount;

    [ObservableProperty]
    private int _unsentCount;

    public async Task RefreshAsync()
    {
        var refresh = ++_refreshes;
        try
        {
            var unsent = new List<UnsentItem>();
            foreach (var action in await _outboxStore.GetUnsentAsync(CancellationToken.None))
                unsent.Add(await DescribeAsync(action));
            var drafts = await _draftStore.GetAllAsync(CancellationToken.None);
            if (refresh != _refreshes)
                return; // a newer one is under way

            Unsent.Clear();
            foreach (var item in unsent)
                Unsent.Add(item);
            Drafts.Clear();
            foreach (var draft in drafts)
                Drafts.Add(draft);
            UnsentCount = unsent.Count;
            FailedCount = unsent.Count(i => i.HasFailed);
            DraftCount = drafts.Count;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"下書きと未送信のメールを読み込めませんでした: {ex.Message}";
        }
    }

    private static string? EmlPath(OutboxAction action) =>
        action.PayloadJson is null ? null : JsonSerializer.Deserialize<OutboxSendPayload>(action.PayloadJson)?.EmlFilePath;

    private static async Task<UnsentItem> DescribeAsync(OutboxAction action)
    {
        try
        {
            await using var stream = File.OpenRead(EmlPath(action)!);
            var headers = await new MimeParser(stream, MimeFormat.Entity).ParseHeadersAsync();
            return new UnsentItem(action, headers[HeaderId.Subject] ?? string.Empty, headers[HeaderId.To] ?? headers[HeaderId.Cc] ?? headers[HeaderId.Bcc] ?? string.Empty);
        }
        catch
        {
            return new UnsentItem(action, "(内容を読み取れません)", string.Empty);
        }
    }

    [RelayCommand]
    private async Task RetryAsync(UnsentItem item)
    {
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            await _outboxStore.UnblockAsync(item.Action.Id, CancellationToken.None);
            await _outboxProcessor.ProcessAsync(item.Action.AccountId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"再送できませんでした: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteUnsentAsync(UnsentItem item)
    {
        ErrorMessage = await _outboxProcessor.CancelSendAsync(item.Action, CancellationToken.None) ? null : AlreadySent;
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteDraftAsync(Draft draft)
    {
        await _draftStore.DeleteAsync(draft.Id, CancellationToken.None);
        DraftFiles.Delete(_appDataPaths, draft.Id);
        await RefreshAsync();
    }

    // At startup: what was waiting for its time, or for a connection, when the app was closed.
    public async Task ResumeAsync()
    {
        foreach (var accountId in (await _outboxStore.GetUnsentAsync(CancellationToken.None)).Select(a => a.AccountId).Distinct())
            await _outboxProcessor.ProcessAsync(accountId, CancellationToken.None);
    }

    private const string AlreadySent = "このメールはすでに送信されました。";

    // Sends what is only being held back for the user to change their mind. For quitting the app.
    public async Task SendHeldAsync()
    {
        var held = (await _outboxStore.GetUnsentAsync(CancellationToken.None))
            .Where(a => a is { NotBefore: not null, IsScheduled: false, IsBlocked: false, AttemptCount: 0 }).ToList();
        foreach (var action in held)
            await _outboxStore.UnblockAsync(action.Id, CancellationToken.None);
        foreach (var accountId in held.Select(a => a.AccountId).Distinct())
            await _outboxProcessor.ProcessAsync(accountId, CancellationToken.None);
    }

    // Turns an unsent message back into a draft, so that e.g. a wrong address can be corrected.
    // null = not possible, with the reason in ErrorMessage.
    public async Task<Draft?> EditUnsentAsync(UnsentItem item)
    {
        ErrorMessage = null;
        try
        {
            var message = await MimeMessage.LoadAsync(EmlPath(item.Action)!);
            var id = Guid.NewGuid();
            var draft = new Draft
            {
                Id = id,
                AccountId = item.Action.AccountId,
                To = string.Join("; ", message.To.Mailboxes.Select(m => m.Address)),
                Cc = string.Join("; ", message.Cc.Mailboxes.Select(m => m.Address)),
                Bcc = string.Join("; ", message.Bcc.Mailboxes.Select(m => m.Address)),
                Subject = message.Subject ?? string.Empty,
                Body = (message.TextBody ?? string.Empty).ReplaceLineEndings("\n").TrimEnd('\n'),
                HtmlBody = RichText.FromMessage(message),
                Attachments = await ExtractAttachmentsAsync(message, _appDataPaths.DraftsDirectory(id)),
                Reply = new ReplyContext(
                    JsonSerializer.Deserialize<OutboxSendPayload>(item.Action.PayloadJson!)!.AnswersMessageId,
                    message.InReplyTo, string.Join(' ', message.References)),
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            // In this order, so that the message exists in one place or the other at any time.
            await _draftStore.SaveAsync(draft, CancellationToken.None);
            if (await _outboxProcessor.CancelSendAsync(item.Action, CancellationToken.None))
                return draft;

            await _draftStore.DeleteAsync(id, CancellationToken.None);
            DraftFiles.Delete(_appDataPaths, id);
            ErrorMessage = AlreadySent;
            return null;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"編集できませんでした: {ex.Message}";
            return null;
        }
        finally
        {
            await RefreshAsync();
        }
    }

    private static async Task<IReadOnlyList<DraftAttachment>> ExtractAttachmentsAsync(MimeMessage message, string directory)
    {
        var attachments = new List<DraftAttachment>();
        foreach (var entity in message.Attachments)
        {
            Directory.CreateDirectory(directory);
            var name = entity.ContentDisposition?.FileName ?? entity.ContentType.Name;
            var path = SafeFileName.UniquePath(directory, SafeFileName.From(name));
            await using (var stream = File.Create(path))
            {
                if (entity is MessagePart { Message: { } inner })
                    await inner.WriteToAsync(stream);
                else if (entity is MimePart { Content: { } content })
                    await content.DecodeToAsync(stream);
            }
            attachments.Add(new DraftAttachment(name ?? Path.GetFileName(path), entity.ContentType.MimeType, path));
        }
        return attachments;
    }
}
