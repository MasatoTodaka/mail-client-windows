using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public interface IFolderStore
{
    Task<IReadOnlyList<MailFolder>> GetAllAsync(CancellationToken ct); // of every account
    Task<IReadOnlyList<MailFolder>> GetByAccountAsync(Guid accountId, CancellationToken ct);
    Task<MailFolder?> GetByIdAsync(Guid id, CancellationToken ct);
    Task SaveAsync(MailFolder folder, CancellationToken ct);
    Task UpdateCountsAsync(Guid folderId, int unreadCount, int totalCount, CancellationToken ct);

    // Applies a relative change in one statement, so overlapping ones can't lose each other's
    // update, and returns the resulting counts (never below 0). null = no such folder.
    Task<(int Unread, int Total)?> AdjustCountsAsync(Guid folderId, int unreadDelta, int totalDelta, CancellationToken ct);

    // What a sync has found out. Only that: the folder may have been renamed or deleted meanwhile.
    Task SetSyncStateAsync(Guid folderId, uint uidValidity, uint uidNext, int unreadCount, int totalCount, CancellationToken ct);

    // Follows a renaming on the server, which gives the folders inside it a new path as well.
    Task RenameAsync(MailFolder folder, string newFullName, char separator, string newDisplayName, CancellationToken ct);

    // Together with its messages, except those the server has yet to move here: they go back.
    Task DeleteAsync(Guid folderId, CancellationToken ct);

    // Persists a new display order for a set of sibling folders (e.g. after a sidebar drag
    // reorder) — orderedFolderIds[i]'s sort_order becomes i.
    Task ReorderAsync(IReadOnlyList<Guid> orderedFolderIds, CancellationToken ct);
}
