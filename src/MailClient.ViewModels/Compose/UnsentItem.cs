using MailClient.Core.Models;

namespace MailClient.ViewModels.Compose;

public sealed record UnsentItem(OutboxAction Action, string Subject, string Recipients)
{
    public bool HasFailed => Action.AttemptCount > 0;

    public string SendText => IsWaiting ? "今すぐ送信" : "再送";

    public bool IsWaiting => Action is { IsScheduled: true, IsBlocked: false, AttemptCount: 0 };

    public string Status => Action switch
    {
        { IsBlocked: true } => $"送信できませんでした: {Action.LastError}",
        { AttemptCount: > 0 } => $"自動で再送します。{Action.LastError}",
        { IsScheduled: true, NotBefore: { } time } when time > DateTimeOffset.UtcNow => $"{SendTimes.Describe(time)} に送信します",
        { NotBefore: { } due } when due > DateTimeOffset.UtcNow => "まもなく送信します",
        _ => "送信待ち",
    };
}
