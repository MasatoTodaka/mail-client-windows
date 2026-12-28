using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;

namespace MailClient.ViewModels.Rules;

// Per-account rules that file or mark matching new mail automatically
// (applied on arrival by IMailRuleEngine), with a "run now" to apply retroactively.
public sealed partial class RulesViewModel(
    IAccountStore accountStore,
    IFolderStore folderStore,
    IMailRuleStore ruleStore,
    IMailRuleEngine ruleEngine) : ViewModelBase
{
    public ObservableCollection<Account> Accounts { get; } = [];
    public ObservableCollection<RuleTarget> Targets { get; } = [];
    public ObservableCollection<RuleDisplayItem> Rules { get; } = [];

    [ObservableProperty]
    private Account? _selectedAccount;

    [ObservableProperty]
    private RuleTarget? _selectedTarget;

    [ObservableProperty]
    private string _senderContains = string.Empty;

    [ObservableProperty]
    private string _subjectContains = string.Empty;

    [ObservableProperty]
    private string _recipientContains = string.Empty;

    [ObservableProperty]
    private string _bodyContains = string.Empty;

    [ObservableProperty]
    private bool _markRead;

    [ObservableProperty]
    private bool _markFlagged;

    [ObservableProperty]
    private string? _statusMessage;

    [RelayCommand]
    public async Task LoadAsync()
    {
        Accounts.Clear();
        foreach (var account in await accountStore.GetAllAsync(CancellationToken.None))
            Accounts.Add(account);

        SelectedAccount = Accounts.FirstOrDefault();
        if (SelectedAccount is null)
            await LoadFoldersAndRulesAsync();
    }

    partial void OnSelectedAccountChanged(Account? value) => _ = LoadFoldersAndRulesAsync();

    private async Task LoadFoldersAndRulesAsync()
    {
        Targets.Clear();
        Rules.Clear();
        StatusMessage = null;
        ErrorMessage = null;

        if (SelectedAccount is null)
            return;

        var folders = await folderStore.GetByAccountAsync(SelectedAccount.Id, CancellationToken.None);
        Targets.Add(new RuleTarget("移動しない", null));
        foreach (var folder in folders.Where(f => f.ImapFullName is not null))
            Targets.Add(new RuleTarget(folder.DisplayName, folder));
        SelectedTarget = Targets[0];

        var foldersById = folders.ToDictionary(f => f.Id);
        var rules = await ruleStore.GetByAccountAsync(SelectedAccount.Id, CancellationToken.None);
        foreach (var rule in rules)
        {
            var folderName = rule.TargetFolderId is { } id
                ? foldersById.TryGetValue(id, out var folder) ? folder.DisplayName : "(不明なフォルダ)"
                : null;
            Rules.Add(new RuleDisplayItem(rule, folderName));
        }
    }

    [RelayCommand]
    private async Task AddRuleAsync()
    {
        ErrorMessage = null;
        if (SelectedAccount is null || SelectedTarget is null)
            return;

        static string? OrNull(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var rule = new MailRule
        {
            Id = Guid.NewGuid(),
            AccountId = SelectedAccount.Id,
            SenderContains = OrNull(SenderContains),
            RecipientContains = OrNull(RecipientContains),
            SubjectContains = OrNull(SubjectContains),
            BodyContains = OrNull(BodyContains),
            TargetFolderId = SelectedTarget.Folder?.Id,
            MarkRead = MarkRead,
            MarkFlagged = MarkFlagged,
            SortOrder = Rules.Count == 0 ? 0 : Rules.Max(r => r.Rule.SortOrder) + 1,
        };
        if ((rule.SenderContains ?? rule.RecipientContains ?? rule.SubjectContains ?? rule.BodyContains) is null)
        {
            ErrorMessage = "条件を1つ以上入力してください。";
            return;
        }
        if (rule is { TargetFolderId: null, MarkRead: false, MarkFlagged: false })
        {
            ErrorMessage = "移動先を選ぶか、「既読にする」「フラグを付ける」のどちらかをオンにしてください。";
            return;
        }

        try
        {
            await ruleStore.SaveAsync(rule, CancellationToken.None);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"保存に失敗しました: {ex.Message}";
            return;
        }
        Rules.Add(new RuleDisplayItem(rule, SelectedTarget.Folder?.DisplayName));

        SenderContains = RecipientContains = SubjectContains = BodyContains = string.Empty;
        MarkRead = MarkFlagged = false;
        SelectedTarget = Targets[0];
    }

    [RelayCommand]
    private async Task DeleteRuleAsync(RuleDisplayItem item)
    {
        await ruleStore.DeleteAsync(item.Rule.Id, CancellationToken.None);
        Rules.Remove(item);
    }

    [RelayCommand]
    private async Task RunNowAsync()
    {
        if (SelectedAccount is null)
            return;

        StatusMessage = null;
        IsBusy = true;
        try
        {
            var count = await ruleEngine.RunNowAsync(SelectedAccount.Id, CancellationToken.None);
            StatusMessage = count == 0 ? "当てはまるメールはありませんでした。" : $"{count}件のメールに適用しました。";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"実行に失敗しました: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
