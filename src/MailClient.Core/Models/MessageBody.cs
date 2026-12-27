namespace MailClient.Core.Models;

// EmbeddedImages holds the parts the HTML refers to as cid:, keyed by content id.
public sealed record MessageBody(
    string? Text, string? Html, IReadOnlyDictionary<string, byte[]> EmbeddedImages);
