using System.ComponentModel;

namespace MailClient.Core.Models;

public sealed class MailFolder : INotifyPropertyChanged
{
    public required Guid Id { get; init; }
    public required Guid AccountId { get; init; }

    // Server-side path, e.g. "INBOX.Archive". Null for local-only folders (Outbox).
    public string? ImapFullName { get; set; }
    public required string DisplayName { get; set; }
    public MailFolderSpecialUse SpecialUse { get; set; } = MailFolderSpecialUse.None;
    public Guid? ParentFolderId { get; set; }

    // UIDVALIDITY changing invalidates the entire local cache for this folder (IMAP spec).
    public uint UidValidity { get; set; }
    public uint UidNext { get; set; }
    public ulong? HighestModSeq { get; set; }

    // Notifies so the sidebar can update the number in place: replacing the row instead would
    // lose its selection highlight, on every message read.
    private int _unreadCount;
    public int UnreadCount
    {
        get => _unreadCount;
        set
        {
            if (_unreadCount == value)
                return;
            _unreadCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadCount)));
        }
    }

    public int TotalCount { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public int SortOrder { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
}
