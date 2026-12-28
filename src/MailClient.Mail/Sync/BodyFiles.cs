using MailClient.Core.Models;

namespace MailClient.Mail.Sync;

internal static class BodyFiles
{
    public static void Delete(MailMessage message)
    {
        foreach (var path in new[] { message.BodyTextPath, message.BodyHtmlPath })
        {
            try
            {
                if (path is not null)
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Only a leftover cache file.
            }
        }
    }
}
