namespace MailClient.Core.Abstractions;

public sealed record AppRelease(Version Version, Uri Page);

public interface IReleaseFeed
{
    // null = there is none.
    Task<AppRelease?> GetLatestAsync(CancellationToken ct);
}
