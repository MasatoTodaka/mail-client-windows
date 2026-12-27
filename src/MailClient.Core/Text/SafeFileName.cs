namespace MailClient.Core.Text;

// Attachment names come from the sender, so they must never be able to steer where a file is
// written (path separators, "..", device names) or contain characters Windows rejects.
public static class SafeFileName
{
    private const int MaxLength = 120;

    // Fixed rather than Path.GetInvalidFileNameChars(), which differs by operating system.
    private const string InvalidCharacters = "<>:\"/\\|?*";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // "report.pdf", or "report (2).pdf" when the folder already has one, and so on.
    public static string UniquePath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        for (var n = 2; Path.Exists(path); n++)
            path = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(fileName)} ({n}){Path.GetExtension(fileName)}");
        return path;
    }

    public static string From(string? name)
    {
        // Format characters include the right-to-left override used to disguise "exe" as "pdf".
        var cleaned = string.Concat((name ?? string.Empty)
            .Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
            .Select(c => InvalidCharacters.Contains(c) ? '_' : c));

        cleaned = cleaned.Trim().TrimEnd('.', ' ');
        if (cleaned.Length == 0)
            return "attachment";

        if (ReservedNames.Contains(cleaned.Split('.')[0].TrimEnd()))
            cleaned = "_" + cleaned;

        if (cleaned.Length > MaxLength)
        {
            var extension = Path.GetExtension(cleaned);
            if (extension.Length > 20)
                extension = string.Empty;
            var stem = cleaned[..(MaxLength - extension.Length)];
            if (char.IsHighSurrogate(stem[^1]))
                stem = stem[..^1];
            cleaned = stem + extension;
        }

        return cleaned;
    }
}
