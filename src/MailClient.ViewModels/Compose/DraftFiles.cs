using MailClient.Core;

namespace MailClient.ViewModels.Compose;

internal static class DraftFiles
{
    public static void Delete(AppDataPaths paths, Guid draftId)
    {
        try
        {
            var directory = paths.DraftsDirectory(draftId);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only leftover copies.
        }
    }
}
