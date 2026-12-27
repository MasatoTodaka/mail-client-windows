using MailClient.Core.Models;

namespace MailClient.ViewModels.Compose;

public sealed record UnsentItem(OutboxAction Action, string Subject, string Recipients)
{
    public bool HasFailed => Action.AttemptCount > 0;

    public string Status => Action switch
    {
        { IsBlocked: true } => $"送信できませんでした: {Action.LastError}",
        { AttemptCount: > 0 } => $"自動で再送します。{Action.LastError}",
        _ => "送信待ち",
    };
}
