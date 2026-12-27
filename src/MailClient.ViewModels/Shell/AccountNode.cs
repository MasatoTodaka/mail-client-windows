using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MailClient.Core.Models;

namespace MailClient.ViewModels.Shell;

// One sidebar tree node: an account plus the folders discovered under it.
public sealed partial class AccountNode(Account account) : ObservableObject
{
    public Account Account { get; } = account;
    public string DisplayName => Account.DisplayName;
    public ObservableCollection<MailFolder> Folders { get; } = [];

    [ObservableProperty]
    private bool _isConnecting;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private int _unreadTotal;

    // Call after any folder's count changes. The virtual folders (フラグ付き/今日, no ImapFullName)
    // only repeat messages that live in a real one, so counting them too would inflate the total.
    public void RecalculateUnreadTotal() =>
        UnreadTotal = Folders.Where(f => f.ImapFullName is not null).Sum(f => f.UnreadCount);
}
