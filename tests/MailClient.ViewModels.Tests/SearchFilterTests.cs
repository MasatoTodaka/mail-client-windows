using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Search;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class SearchFilterTests
{
    private readonly List<(string Query, SearchFilter Filter, int Limit)> _searches = [];
    private readonly SearchViewModel _viewModel;
    private readonly List<SearchResult> _found = Enumerable.Range(0, 250).Select(i => new SearchResult(new MailMessage
    {
        Id = Guid.NewGuid(), AccountId = Guid.Empty, FolderId = Guid.Empty, Uid = (uint)i, Subject = "", FromDisplay = "",
        FromAddress = "", ToRecipients = "", Date = DateTimeOffset.UnixEpoch,
    }, "")).ToList();
    private readonly MailFolder _folder = new() { Id = Guid.NewGuid(), AccountId = Guid.NewGuid(), DisplayName = "INBOX", ImapFullName = "INBOX" };

    public SearchFilterTests()
    {
        var index = Stub.Of<ISearchIndex>((_, args) =>
        {
            _searches.Add(((string)args[0]!, (SearchFilter)args[1]!, (int)args[2]!));
            return Task.FromResult<IReadOnlyList<SearchResult>>(_found.Take((int)args[2]!).ToList());
        });
        var account = new Account
        {
            Id = _folder.AccountId, DisplayName = "A", EmailAddress = "",
            ImapHost = "", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "",
            SmtpHost = "", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "",
        };
        _viewModel = new SearchViewModel(index,
            Stub.Of<IAccountStore>((_, _) => Task.FromResult<IReadOnlyList<Account>>([account])),
            Stub.Of<IFolderStore>((_, _) => Task.FromResult<IReadOnlyList<MailFolder>>([_folder])));
    }

    [Fact]
    public async Task FilterAlone_IsASearch_AndPagesOn()
    {
        await _viewModel.LoadPlacesAsync();
        _viewModel.Place = _viewModel.Places.Single(p => p.FolderId == _folder.Id);
        _viewModel.Sender = " a ";
        _viewModel.FromDate = _viewModel.ToDate = new DateTimeOffset(new DateTime(2026, 3, 4, 15, 0, 0));
        await WaitAsync(() => _viewModel.IsSearchActive);

        var (query, filter, limit) = Assert.Single(_searches);
        Assert.Equal(("", "a", _folder.Id, 101), (query, filter.Sender, filter.FolderId, limit));
        Assert.Equal(new DateTime(2026, 3, 4), filter.From!.Value.LocalDateTime);
        Assert.Equal(new DateTime(2026, 3, 5), filter.Before!.Value.LocalDateTime);
        Assert.Equal((100, true), (_viewModel.Results.Count, _viewModel.CanLoadMore));

        var first = _viewModel.Results[0];
        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        await _viewModel.LoadMoreCommand.ExecuteAsync(null);
        Assert.Same(first, _viewModel.Results[0]);
        Assert.Equal((250, false), (_viewModel.Results.Count, _viewModel.CanLoadMore));

        await _viewModel.LoadPlacesAsync();
        Assert.Equal(_folder.Id, _viewModel.Place?.FolderId);

        _viewModel.Close();
        Assert.False(_viewModel.IsSearchActive || _viewModel.IsFiltered);
        Assert.Empty(_viewModel.Results);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(50);
        Assert.True(condition());
    }
}
