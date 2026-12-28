using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public interface IMessageStore
{
    Task<IReadOnlyList<MailMessage>> GetPageAsync(Guid folderId, int skip, int take, CancellationToken ct);
    Task<MailMessage?> GetByIdAsync(Guid id, CancellationToken ct);
    // By location on the server, so this also finds a message the user has already moved elsewhere.
    Task<MailMessage?> GetByUidAsync(Guid folderId, uint uid, CancellationToken ct);
    Task<uint?> GetMinUidAsync(Guid folderId, CancellationToken ct);
    Task<(int Total, int Unread)> GetFolderCountsAsync(Guid folderId, CancellationToken ct);

    // Flagged messages across every real folder in the account — backs the virtual "フラグ付き"
    // smart folder (aggregated view, not a real IMAP folder).
    Task<IReadOnlyList<MailMessage>> GetFlaggedPageAsync(Guid accountId, int skip, int take, CancellationToken ct);
    Task<int> GetFlaggedCountAsync(Guid accountId, CancellationToken ct);

    // Messages received since local midnight, across every real folder in the account — backs
    // the virtual "今日" smart folder.
    Task<IReadOnlyList<MailMessage>> GetInboxesPageAsync(int skip, int take, CancellationToken ct); // of all accounts, newest first
    Task<IReadOnlyList<MailMessage>> GetTodayPageAsync(Guid accountId, int skip, int take, CancellationToken ct);
    Task<int> GetTodayCountAsync(Guid accountId, CancellationToken ct);

    // Every locally-known message across all of an account's folders — used to apply mail rules
    // retroactively ("run now"), not for normal list display (which pages per folder).
    Task<IReadOnlyList<MailMessage>> GetByAccountAsync(Guid accountId, CancellationToken ct);

    // One-time local cleanup: re-runs MojibakeFixer over every cached subject and rewrites
    // any that change. Needed because the fixer only runs on freshly-fetched headers going
    // forward — this catches subjects that were cached before the fixer existed. Returns the
    // number of rows updated.
    Task<int> FixMojibakeSubjectsAsync(CancellationToken ct);

    // Messages with a cached body file on disk (IsBodyDownloaded), for the equivalent body-side
    // backfill — that one has to happen at the file-I/O layer (MailClient.App), not here.
    Task<IReadOnlyList<MailMessage>> GetDownloadedBodyMessagesAsync(CancellationToken ct);

    // For an existing message this leaves its folder and UID alone: the instance being saved may
    // have been loaded before a move.
    Task SaveAsync(MailMessage message, CancellationToken ct);

    // Shows the message in another folder; its location on the server stays what it was.
    // Nothing else, as the message may have been changed or deleted since it was loaded.
    Task SetReplyHeadersAsync(Guid id, string replyTo, string unsubscribe, CancellationToken ct);
    Task MoveAsync(Guid id, Guid folderId, CancellationToken ct);

    // Records where the message is on the server. If a sync has meanwhile stored the same server
    // message as a new one, that duplicate is removed.
    Task SetServerLocationAsync(Guid id, Guid serverFolderId, uint uid, CancellationToken ct);
    Task UpdateDateAsync(Guid messageId, DateTimeOffset date, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);

    // Hides a message until it has been deleted on the server, and then DeleteAsync is called.
    Task MarkDeletedAsync(Guid id, CancellationToken ct);

    // Every message located in the folder on the server, including ones the user has moved away.
    Task<IReadOnlyList<LocalMessageRef>> GetRefsByServerFolderAsync(Guid folderId, CancellationToken ct);

    // Deletes a message that is gone from the server, unless it has been moved since the
    // reference was read. Returns whether it was deleted.
    Task<bool> DeleteVanishedAsync(LocalMessageRef message, Guid folderId, CancellationToken ct);

    // Corrects the UIDs of messages in a server folder, all at once since they may trade places.
    // Skips any that was moved since its reference was read. forgetContent: also drop the cached
    // body and attachment list, which may have been fetched under the wrong UID.
    Task CorrectUidsAsync(
        Guid serverFolderId, IReadOnlyCollection<(LocalMessageRef Message, uint Uid)> corrections, bool forgetContent, CancellationToken ct);

    // Takes over read/flagged states from the server. Skips any message that was moved, or marked
    // read or flagged here, since its reference was read.
    Task ApplyServerStatesAsync(IReadOnlyCollection<(LocalMessageRef Message, ServerMessageState State)> changes, CancellationToken ct);
    // Messages whose body isn't here yet, newest first, except in the trash and junk folders.
    Task<IReadOnlyList<Guid>> GetIdsWithoutBodyAsync(Guid accountId, CancellationToken ct);

    // Returns false if the message is gone. The snippet is only taken if there is none yet.
    Task<bool> SetBodyAsync(Guid id, string? textPath, string? htmlPath, string snippet, CancellationToken ct);
    Task SetReadAsync(Guid id, bool isRead, CancellationToken ct);
    Task SetAnsweredAsync(Guid id, CancellationToken ct);
    Task SetFlaggedAsync(Guid id, bool isFlagged, CancellationToken ct);
}
