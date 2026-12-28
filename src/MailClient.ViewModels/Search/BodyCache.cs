using MailClient.Core;

namespace MailClient.ViewModels.Search;

internal static class BodyCache
{
    public static async Task<(string? TextPath, string? HtmlPath)> WriteAsync(
        AppDataPaths paths, Guid messageId, string? text, string? html, CancellationToken ct)
    {
        Directory.CreateDirectory(paths.BodiesDirectory);
        return (await WriteAsync($"{messageId}.txt", text), await WriteAsync($"{messageId}.html", html));

        async Task<string?> WriteAsync(string name, string? content)
        {
            if (content is null)
                return null;

            // Moved into place when complete: the same body may be loading in the background.
            var path = Path.Combine(paths.BodiesDirectory, name);
            var partialPath = $"{path}.{Guid.NewGuid():N}.part";
            await File.WriteAllTextAsync(partialPath, content, ct);
            File.Move(partialPath, path, overwrite: true);
            return path;
        }
    }

    public static void Delete(params string?[] paths)
    {
        foreach (var path in paths)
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
