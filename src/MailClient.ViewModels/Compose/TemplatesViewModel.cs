using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;

namespace MailClient.ViewModels.Compose;

// The list of templates, and the one being written: a new one, or one from the list.
public sealed partial class TemplatesViewModel(ITemplateStore templateStore) : ViewModelBase
{
    public ObservableCollection<MessageTemplate> Templates { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing))]
    private Guid? _editedId; // null = new

    public bool IsEditing => EditedId is not null;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _text = string.Empty;

    [RelayCommand]
    public async Task LoadAsync()
    {
        try
        {
            var templates = await templateStore.GetAllAsync(CancellationToken.None);
            Templates.Clear();
            foreach (var template in templates)
                Templates.Add(template);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"定型文を読み込めませんでした: {ex.Message}";
        }
    }

    public void Edit(MessageTemplate template)
    {
        ErrorMessage = null;
        (EditedId, Name, Text) = (template.Id, template.Name, template.Text);
    }

    [RelayCommand]
    private void StartNew()
    {
        ErrorMessage = null;
        (EditedId, Name, Text) = (null, string.Empty, string.Empty);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        if (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Text))
        {
            ErrorMessage = "名前と本文を入力してください。";
            return;
        }

        try
        {
            // An edited TextBox separates lines with a bare CR.
            await templateStore.SaveAsync(
                new MessageTemplate(EditedId ?? Guid.NewGuid(), Name.Trim(), Text.ReplaceLineEndings("\n").TrimEnd()), CancellationToken.None);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"定型文を保存できませんでした: {ex.Message}";
            return;
        }
        StartNew();
        await LoadAsync();
    }

    public async Task DeleteAsync(MessageTemplate template)
    {
        ErrorMessage = null;
        try
        {
            await templateStore.DeleteAsync(template.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"定型文を削除できませんでした: {ex.Message}";
            return;
        }
        if (EditedId == template.Id)
            StartNew();
        await LoadAsync();
    }
}
