namespace MailClient.Core.Abstractions;

public interface IUnsubscriber
{
    // The request of RFC 8058. Throws unless the server accepts it.
    Task UnsubscribeAsync(Uri address, CancellationToken ct);
}
