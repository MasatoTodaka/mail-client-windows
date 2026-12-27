using MailClient.Core.Models;

namespace MailClient.Core.Events;

public sealed class SendFailedEventArgs(OutboxAction action, string error, bool willRetry) : EventArgs
{
    public OutboxAction Action { get; } = action;
    public string Error { get; } = error;
    public bool WillRetry { get; } = willRetry;
}
