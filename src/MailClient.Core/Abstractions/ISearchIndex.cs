using MailClient.Core.Models;

namespace MailClient.Core.Abstractions;

public sealed record SearchResult(MailMessage Message, string Snippet);

// What a search is narrowed down to; null = doesn't matter.
public sealed record SearchFilter
{
    public Guid? AccountId { get; init; }
    public Guid? FolderId { get; init; }
    public string? Sender { get; init; } // part of the name or address
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? Before { get; init; }
    public bool WithAttachments { get; init; }

    public bool IsEmpty => this == new SearchFilter();
}

public interface ISearchIndex
{
    // An empty query finds everything the filter lets through, but nothing without a filter.
    Task<IReadOnlyList<SearchResult>> SearchAsync(string query, SearchFilter? filter, int limit, CancellationToken ct); // newest first

    // Makes a downloaded body searchable.
    Task IndexBodyAsync(Guid messageId, string body, CancellationToken ct);
    Task<IReadOnlyList<Guid>> GetUnindexedBodiesAsync(CancellationToken ct);
}
