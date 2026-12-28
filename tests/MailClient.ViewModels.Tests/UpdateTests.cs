using MailClient.Core.Abstractions;
using MailClient.ViewModels.Common;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class UpdateTests
{
    private string? _skipped;
    private bool _isEnabled = true;

    private async Task<UpdateViewModel> CheckAsync(string current, string latest)
    {
        var settings = Stub.Of<ISettingsStore>((method, args) =>
        {
            if (method == "GetUpdateCheckEnabledAsync")
                return Task.FromResult(_isEnabled);
            if (method == "GetSkippedVersionAsync")
                return Task.FromResult(_skipped);
            _skipped = (string)args[0]!;
            return Task.CompletedTask;
        });
        var feed = Stub.Of<IReleaseFeed>((_, _) => Task.FromResult<AppRelease?>(new AppRelease(Version.Parse(latest), new Uri("https://x/"))));
        var viewModel = new UpdateViewModel(feed, settings);
        await viewModel.CheckAsync(Version.Parse(current), default);
        return viewModel;
    }

    [Fact]
    public async Task OnlyANewerVersion_IsOffered_UntilItIsSkipped()
    {
        Assert.Null((await CheckAsync("0.1.107.0", "0.1.107.0")).Available);
        Assert.Null((await CheckAsync("0.1.107.0", "0.1.99.0")).Available);

        var update = await CheckAsync("0.1.107.0", "0.1.108.0");
        Assert.Contains("0.1.108.0", update.Text);
        await update.SkipCommand.ExecuteAsync(null);
        Assert.Null(update.Available);
        Assert.Null((await CheckAsync("0.1.107.0", "0.1.108.0")).Available);
        Assert.NotNull((await CheckAsync("0.1.107.0", "0.1.109.0")).Available);

        _isEnabled = false;
        Assert.Null((await CheckAsync("0.1.107.0", "0.1.109.0")).Available);
    }
}
