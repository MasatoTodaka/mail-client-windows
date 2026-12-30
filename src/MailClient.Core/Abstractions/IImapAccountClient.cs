using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

// Wraps a single account's IMAP connection (implemented over MailKit in MailClient.Mail).
// One instance per connection attempt — resolve a fresh instance per account, don't share.
public interface IImapAccountClient : IDisposable
{
    Task ConnectAsync(Account account, string password, CancellationToken ct);
    Task DisconnectAsync();
    bool SupportsIdle { get; }

    Task<IReadOnlyList<MailFolder>> ListFoldersAsync(CancellationToken ct);
    Task<(uint UidValidity, uint UidNext)> SelectFolderAsync(string imapFullName, CancellationToken ct);

    // Lightweight IMAP STATUS query (no message fetch) — for badging folders the user hasn't
    // opened yet with accurate total/unread counts.
    Task<(int TotalCount, int UnreadCount)> GetFolderStatusAsync(string imapFullName, CancellationToken ct);

    // Lightweight fetch of just INTERNALDATE (server-received time) for an explicit UID set —
    // for backfilling already-cached messages' sort date without re-fetching full headers.
    Task<IReadOnlyDictionary<uint, DateTimeOffset>> FetchInternalDatesAsync(
        string imapFullName, IReadOnlyList<uint> uids, CancellationToken ct);

    Task<IReadOnlyList<MailMessage>> FetchHeadersAsync(
        string imapFullName, uint fromUid, uint? toUid, int maxCount, CancellationToken ct);

    Task<IReadOnlyList<MailMessage>> FetchHeadersByUidAsync(
        string imapFullName, IReadOnlyCollection<uint> uids, CancellationToken ct);

    // Read/flagged state of all messages in the folder, by UID. null = the answer doesn't add up
    // to the number of messages the server reports, so nothing may be concluded from it, least of
    // all from a UID missing in it.
    Task<IReadOnlyDictionary<uint, ServerMessageState>?> ListStatesAsync(string imapFullName, CancellationToken ct);

    // The message's UID in this folder: message.Uid if that really is this message, otherwise
    // wherever its Message-Id is found. null = not in this folder. To be asked before using a
    // stored UID, which may be out of date and belong to a different message by now.
    Task<uint?> FindUidAsync(string imapFullName, MailMessage message, CancellationToken ct);

    // Only the text, without downloading attachments and embedded pictures.
    Task<MessageBody> FetchTextAsync(string imapFullName, uint uid, CancellationToken ct);
    Task<MessageBody> FetchBodyAsync(string imapFullName, uint uid, CancellationToken ct);

    // Metadata only (BODYSTRUCTURE), nothing is downloaded.
    Task<IReadOnlyList<MailAttachment>> FetchAttachmentListAsync(
        string imapFullName, MailMessage message, CancellationToken ct);

    // Downloads just that one part and writes its decoded content to the stream.
    Task DownloadAttachmentAsync(
        string imapFullName, MailMessage message, MailAttachment attachment, Stream destination, CancellationToken ct);

    // Downloads the parts an HTML body refers to as cid:<content id>, for a body that was cached
    // without them. Ids the message doesn't contain are left out of the result.
    Task<IReadOnlyDictionary<string, byte[]>> FetchInlineImagesAsync(
        string imapFullName, MailMessage message, IReadOnlyCollection<string> contentIds, CancellationToken ct);

    // The Message-Id of every message in the folder, by UID. null = incomplete, as above.
    Task<IReadOnlyDictionary<uint, string?>?> ListMessageIdsAsync(string imapFullName, CancellationToken ct);

    Task MarkAnsweredAsync(string imapFullName, uint uid, CancellationToken ct);

    // null = leave as it is on the server, like all other flags.
    Task SetFlagsAsync(string imapFullName, uint uid, bool? isRead, bool? isFlagged, CancellationToken ct);

    // Returns the UID the message got in the destination, or null if the server doesn't tell.
    Task<uint?> MoveAsync(string imapFullName, uint uid, string destinationFullName, CancellationToken ct);
    // For good, and only these.
    Task DeleteAsync(string imapFullName, IReadOnlyCollection<uint> uids, CancellationToken ct);
    Task CreateFolderAsync(string name, CancellationToken ct);

    // Returns the new path, and what separates its parts.
    Task<(string FullName, char Separator)> RenameFolderAsync(string imapFullName, string newName, CancellationToken ct);

    Task<bool> FolderExistsAsync(string imapFullName, CancellationToken ct);

    // Moves its messages to the trash first, except on Gmail: folders are labels there, so that would
    // take the messages out of the inbox and everywhere else. Throws if there are other folders in it.
    Task DeleteFolderAsync(string imapFullName, string trashFullName, CancellationToken ct);
    Task AppendAsync(string imapFullName, byte[] mimeMessage, CancellationToken ct);
}
