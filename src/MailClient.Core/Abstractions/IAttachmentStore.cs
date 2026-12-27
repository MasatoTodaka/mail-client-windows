using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

// Attachment metadata only; the files themselves are fetched when the user opens or saves one.
public interface IAttachmentStore
{
    // null = never looked up on the server yet, as opposed to an empty list (looked up, none).
    Task<IReadOnlyList<MailAttachment>?> GetAsync(Guid messageId, CancellationToken ct);

    // Replaces the message's list and marks it as looked up.
    Task SaveAsync(Guid messageId, IReadOnlyList<MailAttachment> attachments, CancellationToken ct);
}
