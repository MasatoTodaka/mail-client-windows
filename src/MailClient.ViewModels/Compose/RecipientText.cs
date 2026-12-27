using MailClient.Core.Models;

namespace MailClient.ViewModels.Compose;

// The recipient boxes hold several addresses separated by ';' or ','. Completion is about the one
// being typed, i.e. the last.
public static class RecipientText
{
    private const int MaxSuggestions = 8;

    public static IReadOnlyList<Contact> Suggest(string text, IEnumerable<Contact> contacts)
    {
        var (before, typed) = SplitLast(text);
        if (typed.Length == 0)
            return [];

        var present = before.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return contacts
            .Where(c => c.Address.Contains(typed, StringComparison.OrdinalIgnoreCase) || c.Name.Contains(typed, StringComparison.OrdinalIgnoreCase))
            .Where(c => !c.Address.Equals(typed, StringComparison.OrdinalIgnoreCase) && !present.Contains(c.Address, StringComparer.OrdinalIgnoreCase))
            .Take(MaxSuggestions)
            .ToList();
    }

    public static string Complete(string text, string address)
    {
        var before = SplitLast(text).Before.TrimEnd();
        return before.Length == 0 ? $"{address}; " : $"{before} {address}; ";
    }

    private static (string Before, string Typed) SplitLast(string text)
    {
        var start = text.LastIndexOfAny([';', ',']) + 1;
        return (text[..start], text[start..].Trim());
    }
}
