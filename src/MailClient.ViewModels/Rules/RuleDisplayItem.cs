using MailClient.Core.Models;

namespace MailClient.ViewModels.Rules;

// Pairs a rule with its target folder's display name, resolved once at load time — DataTemplates
// bound to this only need members of the item itself, not a lookup back into the ViewModel.
public sealed record RuleDisplayItem(MailRule Rule, string? TargetFolderName)
{
    public string Summary
    {
        get
        {
            List<string> conditions = [], actions = [];
            void Add(string what, string? text)
            {
                if (!string.IsNullOrWhiteSpace(text))
                    conditions.Add($"{what}に「{text}」を含む");
            }
            Add("送信者", Rule.SenderContains);
            Add("宛先・Cc", Rule.RecipientContains);
            Add("件名", Rule.SubjectContains);
            Add("本文", Rule.BodyContains);
            if (Rule.MarkRead)
                actions.Add("既読にする");
            if (Rule.MarkFlagged)
                actions.Add("フラグを付ける");
            if (TargetFolderName is not null)
                actions.Add($"「{TargetFolderName}」へ移動");
            return $"{string.Join(" かつ ", conditions)} → {string.Join("、", actions)}";
        }
    }
}

// Folder: null = leave it where it is.
public sealed record RuleTarget(string Name, MailFolder? Folder);
