namespace MailClient.Core.Models;

// Just enough of a stored message to compare a whole folder with the server.
// IsMovePending: the user has moved it, but the server hasn't yet. AreFlagsPending: likewise for
// marking it read or flagged.
public sealed record LocalMessageRef(
    Guid Id, uint Uid, string? MessageId, bool IsMovePending, bool IsRead, bool IsFlagged, bool AreFlagsPending);
