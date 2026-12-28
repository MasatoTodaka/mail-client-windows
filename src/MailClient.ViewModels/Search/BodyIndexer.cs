using System.Text.RegularExpressions;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Shell;

namespace MailClient.ViewModels.Search;

// Makes the bodies kept on this PC searchable.
public sealed partial class BodyIndexer(IMessageStore messageStore, ISearchIndex searchIndex)
{
    // A few messages carry whole logs or books; the beginning has to do.
    private const int MaxLength = 100_000;

    private const string Japanese = @"[\u3005-\u3007\u3040-\u30FF\u3400-\u9FFF\uF900-\uFAFF]";

    // Mail is often wrapped at a fixed width, which in Japanese splits words.
    [GeneratedRegex($@"(?<={Japanese})[ \t]*\r?\n[ \t]*(?={Japanese})")]
    private static partial Regex WrappedJapanese();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    public static string ToSearchText(string? text, string? html)
    {
        var source = html is null ? null : HtmlToText.Convert(html);
        if (string.IsNullOrWhiteSpace(source))
            source = text ?? string.Empty;
        var result = Whitespace().Replace(WrappedJapanese().Replace(source, string.Empty), " ").Trim();
        return result.Length <= MaxLength ? result : result[..MaxLength];
    }

    // Best-effort: what is missed here is picked up by IndexMissingAsync.
    public async Task IndexAsync(Guid messageId, string? text, string? html)
    {
        try
        {
            await searchIndex.IndexBodyAsync(messageId, ToSearchText(text, html), CancellationToken.None);
        }
        catch
        {
            // See above.
        }
    }

    public async Task IndexMissingAsync(CancellationToken ct)
    {
        foreach (var id in await searchIndex.GetUnindexedBodiesAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (await messageStore.GetByIdAsync(id, ct) is not { } message)
                continue;

            try
            {
                string? text = await ReadAsync(message.BodyTextPath, ct), html = await ReadAsync(message.BodyHtmlPath, ct);
                await searchIndex.IndexBodyAsync(id, text is null && html is null ? message.Snippet : ToSearchText(text, html), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One unreadable body must not keep the others from being found.
            }
        }
    }

    internal static async Task<string?> ReadAsync(string? path, CancellationToken ct) =>
        path is not null && File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
}
