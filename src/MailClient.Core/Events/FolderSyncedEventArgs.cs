namespace MailClient.Core.Events;

public sealed class FolderSyncedEventArgs(Guid folderId) : EventArgs
{
    public Guid FolderId { get; } = folderId;
}
