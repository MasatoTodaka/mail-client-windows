using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MailClient.ViewModels.Common;

// The bar offering to take back what was just done. Only the latest action can be.
public sealed partial class UndoViewModel : ViewModelBase
{
    private Func<Task>? _undo;
    private CancellationTokenSource? _hideCts;

    [ObservableProperty]
    private string? _text;

    [ObservableProperty]
    private string? _actionText;

    [ObservableProperty]
    private bool _isVisible;

    public void Offer(string text, string actionText, TimeSpan duration, Func<Task> undo)
    {
        (Text, ActionText, _undo, IsVisible) = (text, actionText, undo, true);
        _hideCts?.Cancel();
        _hideCts = new CancellationTokenSource();
        _ = HideLaterAsync(duration, _hideCts.Token);
    }

    private async Task HideLaterAsync(TimeSpan duration, CancellationToken ct)
    {
        try
        {
            await Task.Delay(duration, ct);
            Hide();
        }
        catch (OperationCanceledException)
        {
            // Something else is on offer, or it was taken.
        }
    }

    [RelayCommand]
    private void Hide()
    {
        _hideCts?.Cancel();
        _undo = null;
        IsVisible = false;
    }

    [RelayCommand]
    private Task UndoAsync()
    {
        var undo = _undo;
        Hide();
        return undo?.Invoke() ?? Task.CompletedTask;
    }
}
