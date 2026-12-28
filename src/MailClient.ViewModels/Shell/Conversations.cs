using MailClient.Core.Models;

namespace MailClient.ViewModels.Shell;

// Arranges a folder's messages so that each conversation takes one row, with the rest of it below
// if it is opened out. Goes by the headers mail programs use for this, not by the subject, which
// unrelated messages can share.
internal sealed class Conversations
{
    private readonly Dictionary<Guid, List<MailMessage>> _others = []; // by the message that stands for them
    private readonly HashSet<Guid> _own = []; // in the folder itself

    public List<MailMessage> Rows { get; } = [];

    // messages, sent: newest first. sent: the user's own part, from another folder.
    public Conversations(IReadOnlyList<MailMessage> messages, IReadOnlyList<MailMessage> sent, IReadOnlySet<Guid> expanded)
    {
        var parents = new Dictionary<string, string>();
        string Root(string id)
        {
            while (parents.TryGetValue(id, out var parent) && parent != id)
            {
                parents[id] = parents.GetValueOrDefault(parent, parent);
                id = parent;
            }
            return id;
        }

        string RootOf(MailMessage m) => Root(Ids(m).FirstOrDefault() ?? m.Id.ToString());

        foreach (var message in messages.Concat(sent))
        {
            string? first = null;
            foreach (var id in Ids(message))
            {
                first ??= id;
                parents[Root(id)] = Root(first);
            }
        }

        foreach (var message in messages.Concat(sent))
            (message.ConversationLabel, message.IsConversationChild) = (null, false);

        _own.UnionWith(messages.Select(m => m.Id));
        var copies = messages.Select(m => m.MessageId).OfType<string>().ToHashSet(); // e.g. sent to oneself
        var sentByRoot = sent.Where(m => !_own.Contains(m.Id) && (m.MessageId is null || !copies.Contains(m.MessageId))).ToLookup(RootOf);
        foreach (var conversation in messages.GroupBy(RootOf)) // in order of the newest message
        {
            var head = conversation.First();
            var others = conversation.Skip(1).Concat(sentByRoot[conversation.Key]).OrderByDescending(m => m.Date).ToList();
            Rows.Add(head);
            if (others.Count == 0)
                continue;

            _others[head.Id] = others;
            var isExpanded = others.Append(head).Any(m => expanded.Contains(m.Id));
            var unread = others.Count(m => !m.IsRead);
            head.ConversationLabel = $"{(isExpanded ? "▾" : "▸")} {others.Count + 1}件"
                + (unread > 0 && !isExpanded ? $"・未読{unread}" : string.Empty);
            if (isExpanded)
            {
                foreach (var message in others)
                    message.IsConversationChild = true;
                Rows.AddRange(others);
            }
        }
    }

    public IReadOnlyList<MailMessage> OthersOf(MailMessage head) => _others.GetValueOrDefault(head.Id) ?? [];

    // The messages of the folder that this row stands for, but which aren't shown.
    public IEnumerable<MailMessage> HiddenBehind(MailMessage head) =>
        OthersOf(head).Where(m => _own.Contains(m.Id) && !m.IsConversationChild);

    private static IEnumerable<string> Ids(MailMessage message) =>
        new[] { message.MessageId, message.InReplyTo, message.References }.OfType<string>()
            .SelectMany(ids => ids.Split((char[])[' ', '<', '>', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
}
