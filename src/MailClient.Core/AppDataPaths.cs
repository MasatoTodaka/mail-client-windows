namespace MailClient.Core;

// Resolved once (in MailClient.Infrastructure) and shared via DI so every consumer agrees on
// where local app data lives. Packaged (MSIX) apps have observed Environment.GetFolderPath(
// SpecialFolder.LocalApplicationData) resolve inconsistently between call sites — resolving it
// once here and passing the result around avoids that class of bug.
public sealed class AppDataPaths(string rootDirectory)
{
    public string RootDirectory { get; } = rootDirectory;
    public string DatabasePath => Path.Combine(RootDirectory, "mailclient.db");
    public string BodiesDirectory => Path.Combine(RootDirectory, "Bodies");

    // Pictures embedded in a message's HTML (cid:), one directory per message next to its body.
    public string InlineImagesDirectory(Guid messageId) => Path.Combine(BodiesDirectory, messageId.ToString("N"));

    public string OutboxDirectory => Path.Combine(RootDirectory, "Outbox");

    // Attachments of drafts that have no file of their own elsewhere.
    public string DraftsDirectory(Guid draftId) => Path.Combine(RootDirectory, "Drafts", draftId.ToString("N"));
    public string LogosDirectory => Path.Combine(RootDirectory, "Logos");

    // Attachments are opened by other apps, which can't see this packaged app's redirected
    // LocalApplicationData, so MailClient.App points this at a folder they can reach.
    public string AttachmentsDirectory { get; set; } = Path.Combine(rootDirectory, "Attachments");
}
