using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

// App-level (not per-account) user preferences. Backed by a generic key/value table so new
// settings don't need a schema migration each time.
public interface ISettingsStore
{
    Task<bool> GetNotificationsEnabledAsync(CancellationToken ct);
    Task SetNotificationsEnabledAsync(bool enabled, CancellationToken ct);

    Task<bool> GetOtpAutoCopyEnabledAsync(CancellationToken ct);
    Task SetOtpAutoCopyEnabledAsync(bool enabled, CancellationToken ct);

    // Opt-in (default off): fetches each sender's domain favicon from an external service to
    // show as their avatar instead of the colored-initial fallback. Off by default since it
    // reveals sender domains to that third-party service, consistent with this app's default
    // of blocking remote content until the user opts in.
    Task<bool> GetShowSenderLogosEnabledAsync(CancellationToken ct);
    Task SetShowSenderLogosEnabledAsync(bool enabled, CancellationToken ct);

    // Loads the text of messages that haven't been opened, so that they can be searched. Default: on.
    Task<bool> GetDownloadBodiesEnabledAsync(CancellationToken ct);
    Task SetDownloadBodiesEnabledAsync(bool enabled, CancellationToken ct);

    // Whether replying to or forwarding an HTML message keeps its formatting. Default: on.
    Task<bool> GetQuoteFormattingEnabledAsync(CancellationToken ct);
    Task SetQuoteFormattingEnabledAsync(bool enabled, CancellationToken ct);

    // Whether the message list shows one row per conversation. Default: off.
    Task<bool> GetConversationViewAsync(CancellationToken ct);
    Task SetConversationViewAsync(bool enabled, CancellationToken ct);

    // Asks GitHub once a day whether there is a newer version. Default: on.
    Task<bool> GetUpdateCheckEnabledAsync(CancellationToken ct);
    Task SetUpdateCheckEnabledAsync(bool enabled, CancellationToken ct);
    Task<string?> GetSkippedVersionAsync(CancellationToken ct); // the user doesn't want to hear about it again
    Task SetSkippedVersionAsync(string version, CancellationToken ct);

    // What this app is registered as with Google or Microsoft, which signing in there requires.
    Task<string?> GetSignInClientIdAsync(SignInMethod provider, CancellationToken ct);
    Task SetSignInClientIdAsync(SignInMethod provider, string clientId, CancellationToken ct);

    // Senders whose remote images are loaded without asking.
    Task<IReadOnlyList<string>> GetImageSendersAsync(CancellationToken ct);
    Task SetImageSenderAsync(string address, bool isAllowed, CancellationToken ct);

    // Light/dark/follow-system choice; defaults to following the system.
    Task<ThemeMode> GetThemeModeAsync(CancellationToken ct);
    Task SetThemeModeAsync(ThemeMode mode, CancellationToken ct);

    // One-time-per-account guard for the received-date backfill (re-fetches IMAP INTERNALDATE
    // for already-cached messages so sort order matches actual arrival, not the sender's
    // self-reported Date: header). Keeps it from re-running on every launch once done.
    Task<bool> GetReceivedDateBackfillCompleteAsync(Guid accountId, CancellationToken ct);
    Task SetReceivedDateBackfillCompleteAsync(Guid accountId, CancellationToken ct);

    // One-time guard for the startup mojibake cleanup of subjects/bodies cached before
    // MojibakeFixer existed. Everything fetched since is fixed at fetch time, so re-reading every
    // cached body file on every launch (which used to delay the window appearing) is no longer needed.
    Task<bool> GetMojibakeBackfillCompleteAsync(CancellationToken ct);
    Task SetMojibakeBackfillCompleteAsync(CancellationToken ct);
}
