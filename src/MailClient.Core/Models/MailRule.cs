namespace MailClient.Core.Models;

// What to do with matching mail. All of the conditions given have to be met; there must be at
// least one, as well as at least one thing to do.
public sealed class MailRule
{
    public required Guid Id { get; init; }
    public required Guid AccountId { get; init; }
    public string? SenderContains { get; set; }
    public string? RecipientContains { get; set; } // To or Cc
    public string? SubjectContains { get; set; }
    public string? BodyContains { get; set; }
    public Guid? TargetFolderId { get; set; }
    public bool MarkRead { get; set; }
    public bool MarkFlagged { get; set; }
    public int SortOrder { get; set; }
}
