using MailClient.Mail.SignIn;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Core.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using MailFolder = MailClient.Core.Models.MailFolder;

namespace MailClient.Mail.Imap;

public sealed class ImapAccountClient(IAccessTokenSource? tokens = null) : IImapAccountClient
{
    private readonly ImapClient _client = new();
    private Guid _accountId;

    public bool SupportsIdle => _client.IsConnected && _client.Capabilities.HasFlag(ImapCapabilities.Idle);

    public async Task ConnectAsync(Account account, string password, CancellationToken ct)
    {
        _accountId = account.Id;
        var options = account.ImapSecurity switch
        {
            SecurityMode.SslOnConnect => SecureSocketOptions.SslOnConnect,
            SecurityMode.StartTls => SecureSocketOptions.StartTls,
            _ => SecureSocketOptions.None,
        };

        try
        {
            await _client.ConnectAsync(account.ImapHost, account.ImapPort, options, ct);
            await _client.SignInAsync(account, account.ImapUsername, password, tokens, ct);
        }
        catch (SignInRequiredException ex)
        {
            throw new ImapAuthenticationException(ex.Message, ex);
        }
        catch (AuthenticationException ex)
        {
            throw new ImapAuthenticationException(
                account.SignIn == SignInMethod.Password
                    ? "IMAP認証に失敗しました。ユーザー名またはパスワードを確認してください。"
                    : "メールサーバーがサインインを受け付けませんでした。メールの設定で IMAP が有効になっているか確認してください。", ex);
        }
        catch (Exception ex) when (ex is not ImapAuthenticationException and not OperationCanceledException)
        {
            throw new ImapConnectionException($"IMAPサーバーに接続できませんでした: {ex.Message}", ex);
        }
    }

    public Task DisconnectAsync() => _client.DisconnectAsync(true);

    public async Task<IReadOnlyList<MailFolder>> ListFoldersAsync(CancellationToken ct)
    {
        var personalNamespace = _client.PersonalNamespaces[0];
        var root = await _client.GetFolderAsync(personalNamespace.Path, ct);
        var imapFolders = await root.GetSubfoldersAsync(true, ct);

        // Some servers (e.g. iCloud) don't return INBOX from GetSubfoldersAsync — it's always
        // reachable via the client's own Inbox property, so fold it in explicitly.
        if (imapFolders.All(f => !string.Equals(f.FullName, _client.Inbox.FullName, StringComparison.OrdinalIgnoreCase)))
            imapFolders = [_client.Inbox, .. imapFolders];

        var result = new List<MailFolder>();
        foreach (var folder in imapFolders)
        {
            if (folder.Attributes.HasFlag(FolderAttributes.NonExistent) || folder.Attributes.HasFlag(FolderAttributes.NoSelect))
                continue;

            result.Add(new MailFolder
            {
                Id = Guid.NewGuid(),
                AccountId = _accountId,
                ImapFullName = folder.FullName,
                DisplayName = folder.Name,
                SpecialUse = MapSpecialUse(folder.Attributes, folder.Name),
            });
        }
        return result;
    }

    public async Task<(uint UidValidity, uint UidNext)> SelectFolderAsync(string imapFullName, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        await folder.OpenAsync(FolderAccess.ReadWrite, ct);
        return (folder.UidValidity, folder.UidNext?.Id ?? 0u);
    }

    public async Task<(int TotalCount, int UnreadCount)> GetFolderStatusAsync(string imapFullName, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (folder.IsOpen)
            return (folder.Count, folder.Unread);

        await folder.StatusAsync(StatusItems.Count | StatusItems.Unread, ct);
        return (folder.Count, folder.Unread);
    }

    public async Task<IReadOnlyDictionary<uint, DateTimeOffset>> FetchInternalDatesAsync(
        string imapFullName, IReadOnlyList<uint> uids, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        var uniqueIds = uids.Select(u => new UniqueId(u)).ToList();
        var summaries = await folder.FetchAsync(uniqueIds, MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate, ct);

        var result = new Dictionary<uint, DateTimeOffset>();
        foreach (var summary in summaries)
        {
            if (summary.InternalDate is { } date)
                result[summary.UniqueId.Id] = date;
        }
        return result;
    }

    private const MessageSummaryItems HeaderItems =
        MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags
            | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure | MessageSummaryItems.References
            | MessageSummaryItems.InternalDate;

    private static readonly string[] ExtraHeaders = ["List-Unsubscribe", "List-Unsubscribe-Post"];

    public async Task<IReadOnlyList<MailMessage>> FetchHeadersAsync(
        string imapFullName, uint fromUid, uint? toUid, int maxCount, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        // Only the newest maxCount messages in the range are wanted, so pick those out *before*
        // the expensive ENVELOPE/BODYSTRUCTURE fetch. Fetching the whole range and trimming
        // afterwards meant every new-mail sync downloaded headers for the entire mailbox.
        IList<IMessageSummary> summaries;
        if (fromUid <= 1 && !toUid.HasValue)
        {
            // "Newest N" — sequence numbers ascend with UID, so the last N sequence numbers are
            // the newest N messages. No UID round-trip needed.
            if (folder.Count == 0)
                return [];
            summaries = await folder.FetchAsync(Math.Max(0, folder.Count - maxCount), -1, HeaderItems, ExtraHeaders, ct);
        }
        else
        {
            var range = toUid.HasValue
                ? new UniqueIdRange(new UniqueId(fromUid), new UniqueId(toUid.Value))
                : new UniqueIdRange(new UniqueId(fromUid), UniqueId.MaxValue);

            // UID SEARCH returns just the UID list (cheap) — then fetch headers for the newest N only.
            var uidsInRange = await folder.SearchAsync(SearchQuery.Uids(range), ct);
            var newest = uidsInRange.OrderByDescending(u => u.Id).Take(maxCount).ToList();
            if (newest.Count == 0)
                return [];
            summaries = await folder.FetchAsync(newest, HeaderItems, ExtraHeaders, ct);
        }

        return summaries
            .OrderByDescending(s => s.UniqueId.Id)
            .Take(maxCount)
            .Select(MapSummary)
            .ToList();
    }

    public async Task<IReadOnlyList<MailMessage>> FetchHeadersByUidAsync(
        string imapFullName, IReadOnlyCollection<uint> uids, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        var summaries = await folder.FetchAsync(uids.Select(uid => new UniqueId(uid)).ToList(), HeaderItems, ExtraHeaders, ct);
        return summaries.Select(MapSummary).ToList();
    }

    public async Task<IReadOnlyDictionary<uint, ServerMessageState>?> ListStatesAsync(string imapFullName, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        // Searches rather than FETCH FLAGS: the answer is a list of UIDs instead of a line for
        // every message, and this runs on every sync. Each state is asked for both ways, so that a
        // cut-off answer (or a change in between) shows.
        async Task<HashSet<uint>> SearchAsync(SearchQuery query) =>
            (await folder.SearchAsync(query, ct)).Select(uid => uid.Id).ToHashSet();

        var read = await SearchAsync(SearchQuery.Seen);
        var unread = await SearchAsync(SearchQuery.NotSeen);
        var flagged = await SearchAsync(SearchQuery.Flagged);
        var unflagged = await SearchAsync(SearchQuery.NotFlagged);

        var all = read.Union(unread).ToHashSet();
        if (all.Count != folder.Count || read.Count + unread.Count != all.Count
            || flagged.Count + unflagged.Count != all.Count || !all.SetEquals(flagged.Union(unflagged)))
            return null;

        return all.ToDictionary(uid => uid, uid => new ServerMessageState(read.Contains(uid), flagged.Contains(uid)));
    }

    public async Task<IReadOnlyDictionary<uint, string?>?> ListMessageIdsAsync(string imapFullName, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        if (folder.Count == 0)
            return new Dictionary<uint, string?>();

        var summaries = await folder.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope, ct);
        var ids = new Dictionary<uint, string?>();
        foreach (var summary in summaries.Where(s => s.Envelope is not null))
            ids[summary.UniqueId.Id] = summary.Envelope.MessageId;
        return ids.Count == folder.Count ? ids : null;
    }

    public async Task<uint?> FindUidAsync(string imapFullName, MailMessage message, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        const MessageSummaryItems items = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Size;
        var current = (await folder.FetchAsync([new UniqueId(message.Uid)], items, ct))
            .FirstOrDefault(s => s.UniqueId.Id == message.Uid);
        if (current is not null && current.Envelope?.MessageId == message.MessageId
            // Without an id to compare, at least the size has to be the same.
            && (message.MessageId is not null || (int)(current.Size ?? 0) == message.Size))
            return message.Uid;

        if (string.IsNullOrEmpty(message.MessageId))
            return null;

        // The server searches for a substring, hence the comparison afterwards.
        var candidates = await folder.SearchAsync(SearchQuery.HeaderContains("Message-Id", message.MessageId), ct);
        if (candidates.Count == 0)
            return null;
        return (await folder.FetchAsync(candidates, items, ct))
            .Where(s => s.Envelope?.MessageId == message.MessageId)
            .Max(s => (uint?)s.UniqueId.Id);
    }

    public async Task<MessageBody> FetchTextAsync(string imapFullName, uint uid, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        var id = new UniqueId(uid);
        var summary = (await folder.FetchAsync([id], MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure, ct))
            .FirstOrDefault(s => s.UniqueId == id) ?? throw new InvalidOperationException("サーバー上にメールが見つかりません。");
        return new MessageBody(await ReadAsync(summary.TextBody), await ReadAsync(summary.HtmlBody), new Dictionary<string, byte[]>());

        async Task<string?> ReadAsync(BodyPart? part) =>
            part is not null && await folder.GetBodyPartAsync(id, part, ct) is TextPart { Text: { } text } ? MojibakeFixer.Fix(text) : null;
    }

    public async Task<MessageBody> FetchBodyAsync(string imapFullName, uint uid, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        var message = await folder.GetMessageAsync(new UniqueId(uid), ct);
        var html = message.HtmlBody is null ? null : MojibakeFixer.Fix(message.HtmlBody);
        return new MessageBody(
            message.TextBody is null ? null : MojibakeFixer.Fix(message.TextBody),
            html,
            html is null ? new Dictionary<string, byte[]>() : await ReadEmbeddedImagesAsync(message, html, ct));
    }

    // The whole message was downloaded anyway, so its embedded pictures needn't be fetched again.
    // Only the ones the HTML mentions: Outlook gives ordinary attachments a content id as well.
    private static async Task<Dictionary<string, byte[]>> ReadEmbeddedImagesAsync(
        MimeMessage message, string html, CancellationToken ct)
    {
        var images = new Dictionary<string, byte[]>();
        foreach (var part in message.BodyParts.OfType<MimePart>())
        {
            if (part is not { ContentId: { Length: > 0 } contentId, Content: { } content }
                || !(html.Contains($"cid:{contentId}", StringComparison.OrdinalIgnoreCase)
                    || html.Contains($"cid:{Uri.EscapeDataString(contentId)}", StringComparison.OrdinalIgnoreCase)))
                continue;

            using var stream = new MemoryStream();
            await content.DecodeToAsync(stream, ct);
            images[contentId] = stream.ToArray();
        }
        return images;
    }

    public async Task<IReadOnlyList<MailAttachment>> FetchAttachmentListAsync(
        string imapFullName, MailMessage message, CancellationToken ct)
    {
        var (_, body) = await FetchStructureAsync(imapFullName, message, ct);
        return AttachmentParts.Find(body).Select(part => AttachmentParts.ToModel(part, message.Id)).ToList();
    }

    public async Task DownloadAttachmentAsync(
        string imapFullName, MailMessage message, MailAttachment attachment, Stream destination, CancellationToken ct)
    {
        var (folder, body) = await FetchStructureAsync(imapFullName, message, ct);
        var part = AttachmentParts.Find(body).FirstOrDefault(p => p.PartSpecifier == attachment.PartSpecifier)
            ?? throw new InvalidOperationException("サーバー上に添付ファイルが見つかりません。");

        using var entity = await folder.GetBodyPartAsync(new UniqueId(message.Uid), part, ct);
        switch (entity)
        {
            case MessagePart { Message: { } attachedMessage }:
                await attachedMessage.WriteToAsync(destination, ct);
                break;
            case MimePart { Content: { } content }:
                await content.DecodeToAsync(destination, ct);
                break;
            default:
                throw new InvalidOperationException("添付ファイルの内容を読み取れませんでした。");
        }
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> FetchInlineImagesAsync(
        string imapFullName, MailMessage message, IReadOnlyCollection<string> contentIds, CancellationToken ct)
    {
        var (folder, body) = await FetchStructureAsync(imapFullName, message, ct);
        var images = new Dictionary<string, byte[]>();
        foreach (var contentId in contentIds)
        {
            if (AttachmentParts.FindByContentId(body, contentId) is not { } part)
                continue;

            using var entity = await folder.GetBodyPartAsync(new UniqueId(message.Uid), part, ct);
            if (entity is not MimePart { Content: { } content })
                continue;

            using var stream = new MemoryStream();
            await content.DecodeToAsync(stream, ct);
            images[contentId] = stream.ToArray();
        }
        return images;
    }

    private async Task<(IMailFolder Folder, BodyPart? Body)> FetchStructureAsync(
        string imapFullName, MailMessage message, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (!folder.IsOpen)
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        var summaries = await folder.FetchAsync(
            [new UniqueId(message.Uid)],
            MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.BodyStructure, ct);
        var summary = summaries.FirstOrDefault(s => s.UniqueId.Id == message.Uid)
            ?? throw new InvalidOperationException("サーバー上にメールが見つかりません。フォルダを更新してください。");

        // Callers look the UID up first (FindUidAsync); this only guards against handing out a
        // different message's files.
        if (message.MessageId is not null && summary.Envelope?.MessageId is { } serverId && serverId != message.MessageId)
            throw new InvalidOperationException("メールの移動がまだ反映されていません。フォルダを更新してください。");

        return (folder, summary.Body);
    }

    public async Task SetFlagsAsync(string imapFullName, uint uid, bool? isRead, bool? isFlagged, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (folder.Access != FolderAccess.ReadWrite) // FindUidAsync may have opened it read-only
            await folder.OpenAsync(FolderAccess.ReadWrite, ct);

        await ApplyAsync(isRead, MessageFlags.Seen);
        await ApplyAsync(isFlagged, MessageFlags.Flagged);

        // Adds or removes just that one: setting the flags as a whole would also wipe the ones we
        // don't deal with, such as "answered".
        Task ApplyAsync(bool? on, MessageFlags flag) => on switch
        {
            true => folder.AddFlagsAsync(new UniqueId(uid), flag, true, ct),
            false => folder.RemoveFlagsAsync(new UniqueId(uid), flag, true, ct),
            null => Task.CompletedTask,
        };
    }

    public async Task MarkAnsweredAsync(string imapFullName, uint uid, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (folder.Access != FolderAccess.ReadWrite) // FindUidAsync may have opened it read-only
            await folder.OpenAsync(FolderAccess.ReadWrite, ct);

        await folder.AddFlagsAsync(new UniqueId(uid), MessageFlags.Answered, true, ct);
    }

    public async Task<uint?> MoveAsync(string imapFullName, uint uid, string destinationFullName, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (folder.Access != FolderAccess.ReadWrite) // FindUidAsync may have opened it read-only
            await folder.OpenAsync(FolderAccess.ReadWrite, ct);

        var destination = await _client.GetFolderAsync(destinationFullName, ct);
        return (await folder.MoveToAsync(new UniqueId(uid), destination, ct))?.Id;
    }

    public async Task DeleteAsync(string imapFullName, IReadOnlyCollection<uint> uids, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if (folder.Access != FolderAccess.ReadWrite) // FindUidAsync may have opened it read-only
            await folder.OpenAsync(FolderAccess.ReadWrite, ct);

        if (uids.Count == 0)
            return; // an empty list must not end up as "everything"

        // Not a plain EXPUNGE, which would also remove what another mail app has marked as deleted.
        var ids = uids.Select(uid => new UniqueId(uid)).ToList();
        await folder.AddFlagsAsync(ids, MessageFlags.Deleted, true, ct);
        await folder.ExpungeAsync(ids, ct);
    }

    public async Task CreateFolderAsync(string name, CancellationToken ct)
    {
        var root = await _client.GetFolderAsync(_client.PersonalNamespaces[0].Path, ct);
        CheckFolderName(name, _client.PersonalNamespaces[0].DirectorySeparator);
        var folder = await root.CreateAsync(name, true, ct)
            ?? throw new InvalidOperationException("フォルダを作成できませんでした。");
        try
        {
            await folder.SubscribeAsync(ct);
        }
        catch (ImapCommandException)
        {
            // Only matters to other mail apps, some of which show nothing but these.
        }
    }

    private static void CheckFolderName(string name, char separator)
    {
        if (name.Contains(separator) || name.Any(char.IsControl))
            throw new InvalidOperationException($"フォルダ名に「{(name.Contains(separator) ? separator : "改行など")}」は使えません。");
    }

    public async Task<(string FullName, char Separator)> RenameFolderAsync(string imapFullName, string newName, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        CheckFolderName(newName, folder.DirectorySeparator);
        var parent = folder.ParentFolder ?? await _client.GetFolderAsync(string.Empty, ct);
        await folder.RenameAsync(parent, newName, ct);
        return (folder.FullName, folder.DirectorySeparator);
    }

    public async Task<bool> FolderExistsAsync(string imapFullName, CancellationToken ct)
    {
        try
        {
            var attributes = (await _client.GetFolderAsync(imapFullName, ct)).Attributes;
            return (attributes & (FolderAttributes.NonExistent | FolderAttributes.NoSelect)) == 0;
        }
        catch (FolderNotFoundException)
        {
            return false;
        }
    }

    public async Task DeleteFolderAsync(string imapFullName, string trashFullName, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        if ((await folder.GetSubfoldersAsync(false, ct)).Any())
            throw new InvalidOperationException("中に別のフォルダがあるため削除できません。先に中のフォルダを削除してください。");

        if (_client.Capabilities.HasFlag(ImapCapabilities.GMailExt1))
        {
            await folder.DeleteAsync(ct);
            return;
        }

        var trash = await _client.GetFolderAsync(trashFullName, ct);
        await folder.OpenAsync(FolderAccess.ReadWrite, ct);
        if (folder.Count > 0)
        {
            foreach (var portion in (await folder.SearchAsync(SearchQuery.All, ct)).Chunk(500))
                await folder.MoveToAsync(portion, trash, ct);
            await _client.NoOpAsync(ct);
        }

        // Deleting it deletes whatever is still in it, for good.
        if (folder.Count > 0)
            throw new InvalidOperationException("フォルダのメールをすべてゴミ箱へ移せなかったため、フォルダは削除していません。もう一度お試しください。");
        await folder.CloseAsync(false, ct);
        await folder.DeleteAsync(ct);
    }

    public async Task AppendAsync(string imapFullName, byte[] mimeMessage, CancellationToken ct)
    {
        var folder = await _client.GetFolderAsync(imapFullName, ct);
        using var stream = new MemoryStream(mimeMessage);
        var message = await MimeMessage.LoadAsync(stream, ct);
        await folder.AppendAsync(message, MessageFlags.Seen, ct);
    }

    private static MailFolderSpecialUse MapSpecialUse(FolderAttributes attributes, string displayName)
    {
        if (attributes.HasFlag(FolderAttributes.Inbox)) return MailFolderSpecialUse.Inbox;
        if (attributes.HasFlag(FolderAttributes.Sent)) return MailFolderSpecialUse.Sent;
        if (attributes.HasFlag(FolderAttributes.Drafts)) return MailFolderSpecialUse.Drafts;
        if (attributes.HasFlag(FolderAttributes.Trash)) return MailFolderSpecialUse.Trash;
        if (attributes.HasFlag(FolderAttributes.Junk)) return MailFolderSpecialUse.Junk;
        if (attributes.HasFlag(FolderAttributes.Archive)) return MailFolderSpecialUse.Archive;

        // Some servers (e.g. iCloud) don't advertise RFC 6154 SPECIAL-USE attributes at all —
        // fall back to conventional folder names, same as most real-world mail clients do.
        // Where a server exposes more than one plausible name (e.g. both "Sent Items" and
        // "Sent Messages"), prefer the legacy Apple/Cyrus-style name since it's the one iCloud
        // actually files mail into.
        return displayName switch
        {
            "Sent Messages" or "Sent" => MailFolderSpecialUse.Sent,
            "Deleted Messages" or "Trash" => MailFolderSpecialUse.Trash,
            "Drafts" => MailFolderSpecialUse.Drafts,
            "Junk" or "Junk E-mail" or "迷惑メール" => MailFolderSpecialUse.Junk,
            "Archive" or "All Mail" => MailFolderSpecialUse.Archive,
            _ => MailFolderSpecialUse.None,
        };
    }

    private MailMessage MapSummary(IMessageSummary summary) => new()
    {
        Id = Guid.NewGuid(),
        AccountId = _accountId,
        FolderId = Guid.Empty, // caller (MailSyncService, M4) fills in the real FolderId when persisting
        Uid = summary.UniqueId.Id,
        MessageId = summary.Envelope?.MessageId,
        InReplyTo = summary.Envelope?.InReplyTo,
        References = summary.References is { Count: > 0 } refs ? string.Join(' ', refs) : null,
        Subject = MojibakeFixer.Fix(summary.Envelope?.Subject ?? string.Empty),
        FromDisplay = summary.Envelope?.From?.Mailboxes?.FirstOrDefault()?.Name ?? string.Empty,
        FromAddress = summary.Envelope?.From?.Mailboxes?.FirstOrDefault()?.Address ?? string.Empty,
        ToRecipients = summary.Envelope?.To is { Count: > 0 } to
            ? string.Join(';', to.Mailboxes.Select(m => m.Address))
            : string.Empty,
        CcRecipients = summary.Envelope?.Cc is { Count: > 0 } cc
            ? string.Join(';', cc.Mailboxes.Select(m => m.Address))
            : null,
        ReplyTo = summary.Envelope?.ReplyTo is { Count: > 0 } replyTo
            ? string.Join(';', replyTo.Mailboxes.Select(m => m.Address))
            : string.Empty,
        Unsubscribe = UnsubscribeLink.FromHeaders(
            summary.Headers?["List-Unsubscribe"], summary.Headers?["List-Unsubscribe-Post"])?.ToString() ?? string.Empty,
        // IMAP INTERNALDATE reflects when the server actually received the message, which is
        // what "sort by received time" means — the Envelope's Date: header is just whatever the
        // sender's own client put there and can lag or be skewed (relays, bulk senders, clock
        // drift), which showed up as adjacent messages appearing swapped when sorted by date.
        Date = summary.InternalDate ?? summary.Envelope?.Date ?? DateTimeOffset.UtcNow,
        IsRead = summary.Flags?.HasFlag(MessageFlags.Seen) ?? false,
        IsFlagged = summary.Flags?.HasFlag(MessageFlags.Flagged) ?? false,
        IsAnswered = summary.Flags?.HasFlag(MessageFlags.Answered) ?? false,
        IsDraft = summary.Flags?.HasFlag(MessageFlags.Draft) ?? false,
        HasAttachments = AttachmentParts.Find(summary.Body).Any(),
        Size = (int)(summary.Size ?? 0),
    };

    public void Dispose() => _client.Dispose();
}
