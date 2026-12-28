namespace MailClient.Core.Models;

// A message being written, kept on this PC only.
public sealed record Draft
{
    public required Guid Id { get; init; }
    public required Guid AccountId { get; init; }
    public string To { get; init; } = string.Empty;
    public string Cc { get; init; } = string.Empty;
    public string Bcc { get; init; } = string.Empty;
    public string Subject { get; init; } = string.Empty;
    public string Body { get; init; } = string.Empty;
    public string? HtmlBody { get; init; } // null = without formatting; Body has the text either way
    public IReadOnlyList<DraftAttachment> Attachments { get; init; } = [];
    public ReplyContext? Reply { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

// Path is null for one that hadn't been fetched from the forwarded message yet.
public sealed record DraftAttachment(string FileName, string ContentType, string? Path);

// What a reply answers. AnswersMessageId is the local id of the message to mark as answered.
public sealed record ReplyContext(Guid? AnswersMessageId, string? InReplyTo, string? References);
