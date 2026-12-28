using System.Text.RegularExpressions;

namespace MailClient.Core.Models;

// What the List-Unsubscribe headers offer (RFC 2369, RFC 8058). IsOneClick: a request to the
// address is all it takes, without a page to go through.
public sealed partial record UnsubscribeLink(string Address, bool IsOneClick)
{
    private const string OneClickPrefix = "one-click ";

    // The best way of those offered; null = none that is of any use.
    public static UnsubscribeLink? FromHeaders(string? listUnsubscribe, string? listUnsubscribePost)
    {
        var addresses = Bracketed().Matches(listUnsubscribe ?? string.Empty)
            .Select(m => Whitespace().Replace(m.Groups[1].Value, string.Empty)).ToList();
        string? Find(string scheme) => addresses.FirstOrDefault(a => a.StartsWith(scheme, StringComparison.OrdinalIgnoreCase));

        if (Find("https:") is { } https && listUnsubscribePost?.Contains("One-Click", StringComparison.OrdinalIgnoreCase) == true)
            return new UnsubscribeLink(https, true);
        return (Find("mailto:") ?? Find("https:") ?? Find("http:")) is { } address ? new UnsubscribeLink(address, false) : null;
    }

    public static UnsubscribeLink? Parse(string? text) =>
        string.IsNullOrEmpty(text) ? null
        : text.StartsWith(OneClickPrefix, StringComparison.Ordinal) ? new UnsubscribeLink(text[OneClickPrefix.Length..], true)
        : new UnsubscribeLink(text, false);

    public override string ToString() => IsOneClick ? OneClickPrefix + Address : Address;

    [GeneratedRegex("<([^>]*)>")]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"\s+")] // from folding a long header
    private static partial Regex Whitespace();
}
