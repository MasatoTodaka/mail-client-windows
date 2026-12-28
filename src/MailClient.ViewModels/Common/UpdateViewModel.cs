using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core.Abstractions;

namespace MailClient.ViewModels.Common;

// Tells about a newer version of the app. Getting and installing it is up to the user.
public sealed partial class UpdateViewModel(IReleaseFeed releaseFeed, ISettingsStore settingsStore) : ViewModelBase
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    [ObservableProperty]
    private AppRelease? _available;

    public string Text => Available is null ? string.Empty : $"新しいバージョン {Available.Version} があります";

    partial void OnAvailableChanged(AppRelease? value) => OnPropertyChanged(nameof(Text));

    // Runs for as long as the app does, which can be weeks in the tray.
    public async Task WatchAsync(Version current, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await CheckAsync(current, ct);
            await Task.Delay(Interval, ct);
        }
    }

    public async Task CheckAsync(Version current, CancellationToken ct)
    {
        try
        {
            if (!await settingsStore.GetUpdateCheckEnabledAsync(ct))
            {
                Available = null;
                return;
            }

            var latest = await releaseFeed.GetLatestAsync(ct);
            Available = latest is not null && latest.Version > current
                && latest.Version.ToString() != await settingsStore.GetSkippedVersionAsync(ct) ? latest : null;
        }
        catch
        {
            // Offline, most likely. There is always a next time.
        }
    }

    [RelayCommand]
    private async Task SkipAsync()
    {
        if (Available is not { } release)
            return;

        Available = null;
        await settingsStore.SetSkippedVersionAsync(release.Version.ToString(), CancellationToken.None);
    }
}
