using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Common;

namespace MailClient.ViewModels.Search;

// A folder, or a whole account, to search in; neither = everywhere.
public sealed record SearchPlace(string Name, Guid? AccountId, Guid? FolderId);

// M9: debounced cross-folder full-text search over the FTS5 index. Results replace the
// message list while a query or filter is active; clearing both returns to the folder view.
public sealed partial class SearchViewModel(ISearchIndex searchIndex, IAccountStore accountStore, IFolderStore folderStore) : ViewModelBase
{
    private const int DebounceMilliseconds = 300;
    private const int PageSize = 100;

    private static readonly SearchPlace Everywhere = new("すべてのフォルダ", null, null);

    private CancellationTokenSource? _debounceCts;
    private int _limit = PageSize;
    private bool _isClearing;

    public ObservableCollection<SearchResult> Results { get; } = [];

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _sender = string.Empty;

    // Whole days.
    [ObservableProperty]
    private DateTimeOffset? _fromDate;

    [ObservableProperty]
    private DateTimeOffset? _toDate;

    [ObservableProperty]
    private bool _withAttachments;

    public ObservableCollection<SearchPlace> Places { get; } = [Everywhere];

    [ObservableProperty]
    private SearchPlace? _place = Everywhere;

    [ObservableProperty]
    private bool _isFiltered;

    [ObservableProperty]
    private bool _canLoadMore;

    // True while a non-empty query or a filter is active — the view uses this to swap the folder
    // list out for the results list.
    [ObservableProperty]
    private bool _isSearchActive;

    private SearchFilter Filter => new()
    {
        AccountId = Place?.AccountId,
        FolderId = Place?.FolderId,
        Sender = string.IsNullOrWhiteSpace(Sender) ? null : Sender.Trim(),
        From = Midnight(FromDate),
        Before = Midnight(ToDate?.AddDays(1)),
        WithAttachments = WithAttachments,
    };

    private static DateTimeOffset? Midnight(DateTimeOffset? day) => day is { } d ? new DateTimeOffset(d.LocalDateTime.Date) : null;

    // When the filter is about to be shown: folders come and go.
    public async Task LoadPlacesAsync()
    {
        try
        {
            var folders = await folderStore.GetAllAsync(CancellationToken.None);
            var accounts = await accountStore.GetAllAsync(CancellationToken.None);
            var places = new List<SearchPlace>();
            foreach (var account in accounts)
            {
                var prefix = accounts.Count > 1 ? account.DisplayName + " / " : string.Empty;
                if (accounts.Count > 1)
                    places.Add(new SearchPlace(account.DisplayName, account.Id, null));
                places.AddRange(folders.Where(f => f.AccountId == account.Id && f.ImapFullName is not null)
                    .Select(f => new SearchPlace(prefix + f.DisplayName, null, f.Id)));
            }

            // The first one stays, so that a selection of it does too; others are found again.
            var selected = Place;
            for (var i = Places.Count - 1; i > 0; i--)
            {
                if (!places.Remove(Places[i]))
                    Places.RemoveAt(i);
            }
            foreach (var place in places)
                Places.Add(place);
            Place = selected is not null && Places.Contains(selected) ? selected : Everywhere;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"フォルダの一覧を読み込めませんでした: {ex.Message}";
        }
    }

    // For messages that were deleted or moved from the results.
    public void Remove(IReadOnlyCollection<Guid> messageIds)
    {
        foreach (var result in Results.Where(r => messageIds.Contains(r.Message.Id)).ToList())
            Results.Remove(result);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_isClearing && e.PropertyName is nameof(SearchText) or nameof(Sender) or nameof(FromDate) or nameof(ToDate) or nameof(WithAttachments) or nameof(Place))
            StartSearch(DebounceMilliseconds);
    }

    private void StartSearch(int delay)
    {
        _debounceCts?.Cancel();
        _debounceCts = new CancellationTokenSource();
        _limit = PageSize;
        _ = SearchAsync(delay, _debounceCts.Token);
    }

    [RelayCommand]
    private void ClearFilter() => Clear(string.IsNullOrWhiteSpace(SearchText) ? string.Empty : SearchText);

    // Back to the folder.
    [RelayCommand]
    public void Close() => Clear(string.Empty);

    private void Clear(string searchText)
    {
        _isClearing = true;
        (SearchText, Sender, FromDate, ToDate, WithAttachments, Place) = (searchText, string.Empty, null, null, false, Everywhere);
        _isClearing = false;
        StartSearch(0);
    }

    [RelayCommand]
    private Task LoadMoreAsync()
    {
        _limit = Results.Count + PageSize;
        return RefreshAsync();
    }

    public Task RefreshAsync()
    {
        if (!IsSearchActive)
            return Task.CompletedTask;

        _debounceCts?.Cancel();
        _debounceCts = new CancellationTokenSource();
        return SearchAsync(0, _debounceCts.Token);
    }

    private async Task SearchAsync(int delay, CancellationToken ct)
    {
        try
        {
            if (delay > 0)
                await Task.Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
            return; // superseded by more typing
        }

        var filter = Filter;
        IsFiltered = !filter.IsEmpty;
        if (string.IsNullOrWhiteSpace(SearchText) && !IsFiltered)
        {
            Results.Clear();
            IsSearchActive = CanLoadMore = IsBusy = false;
            ErrorMessage = null;
            return;
        }

        IsSearchActive = true;
        IsBusy = true;
        try
        {
            var limit = _limit;
            var results = await searchIndex.SearchAsync(SearchText, filter, limit + 1, ct); // one more, to know whether there are any
            if (ct.IsCancellationRequested)
                return; // a newer query took over while we were searching

            // What is there already stays, together with its selection.
            CanLoadMore = results.Count > limit;
            var shown = results.Take(limit).ToList();
            var isContinued = Results.Count <= shown.Count && Results.Zip(shown).All(p => p.First.Message.Id == p.Second.Message.Id && p.First.Snippet == p.Second.Snippet);
            if (!isContinued)
                Results.Clear();
            foreach (var result in shown.Skip(Results.Count))
                Results.Add(result);
            ErrorMessage = null;
        }
        catch (OperationCanceledException)
        {
            // superseded — the newer query's pass will update the list
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                ErrorMessage = $"検索に失敗しました: {ex.Message}";
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                IsBusy = false;
        }
    }
}
