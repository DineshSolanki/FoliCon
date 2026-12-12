#nullable enable
using System.IO;
using FoliCon.Models.Constants;
using FoliCon.Models.Data;
using FoliCon.Modules.Connectors;
using FoliCon.ViewModels;

namespace FoliconTest;

public class SearchResultViewModelTests
{
    private static readonly string[] ExpectedPagedTitles = ["Original", "New edition"];

    [Fact]
    public void InitialState_IsCorrect()
    {
        var vm = new SearchResultViewModel(null!);

        Assert.False(vm.IsBusy);
        Assert.False(vm.IsSearchFocused);
        Assert.Equal("Default", vm.CurrentSort);
        Assert.NotNull(vm.ResultListViewData);
        Assert.NotNull(vm.ResultListViewData.Data);
        Assert.Empty(vm.ResultListViewData.Data);
        Assert.NotNull(vm.SearchAgainCommand);
        Assert.NotNull(vm.SkipCommand);
        Assert.NotNull(vm.SkipAllCommand);
        Assert.NotNull(vm.PickCommand);
        Assert.NotNull(vm.SortCommand);
    }

    [Fact]
    public async Task ExecuteFallbackSearchAsync_WhenExceptionOccurs_CatchesAndFocusesSearchInput()
    {
        var vm = new SearchResultViewModel(null!);
        Assert.False(vm.IsSearchFocused);

        // StartSearch will throw NullReferenceException because the dialog has not supplied a connector registry.
        // ExecuteFallbackSearchAsync should catch, log, and surface by setting IsSearchFocused = true.
        var ex = await Record.ExceptionAsync(() => vm.ExecuteFallbackSearchAsync("Inception"));

        Assert.Null(ex);
        Assert.True(vm.IsSearchFocused);
    }

    [Fact]
    public async Task TypingQuicklySearchesOnlyTheCompleteTitleAndLeavesDialogInteractive()
    {
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ConnectorSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        var vm = OpenDialog(new SearchConnector(title =>
        {
            Interlocked.Increment(ref requestCount);
            started.TrySetResult(title);
            return response.Task;
        }));

        vm.SearchAgainTitle = "I";
        vm.SearchAgainTitle = "In";
        vm.SearchAgainTitle = "Inception";

        Assert.Equal("Inception", await started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsSearchFocused);
        response.SetResult(ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty));

        Assert.Equal(1, requestCount);

        Assert.False(vm.IsSearchFocused);
        Assert.Equal("Original", vm.ResultListViewData.SelectedItem.Title);
        vm.OnDialogClosed();
    }

    [Fact]
    public async Task OlderSearchCannotReplaceTheCurrentResults()
    {
        var olderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderResponse = new TaskCompletionSource<ConnectorSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = OpenDialog(new SearchConnector(title =>
        {
            if (title == "Older")
            {
                olderStarted.SetResult();
                return olderResponse.Task;
            }

            return Task.FromResult(MakeResults(title));
        }));

        vm.SearchAgainTitle = "Older";
        var older = vm.SearchAgainAsync();
        await olderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.SearchAgainTitle = "Newer";
        await vm.SearchAgainAsync();

        olderResponse.SetResult(MakeResults("Older"));
        await older;

        Assert.Equal("Newer", vm.ResultListViewData.SelectedItem.Title);
    }

    [Fact]
    public async Task SubmittingAnInFlightTitleReusesTheRequestAndReplacesTheResults()
    {
        var response = new TaskCompletionSource<ConnectorSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var titles = new List<string>();
        var vm = OpenDialog(new SearchConnector(title =>
        {
            titles.Add(title);
            return response.Task;
        }));
        vm.SearchAgainTitle = "New album";

        var pending = vm.SearchAgainAsync(immediate: true);
        await vm.SearchAgainAsync(immediate: true);
        Assert.Equal("New album", Assert.Single(titles));
        Assert.Equal("Original", Assert.Single(vm.ResultListViewData.Data).Title);

        response.SetResult(MakeResults("New album"));
        await pending;

        Assert.Equal("New album", Assert.Single(vm.ResultListViewData.Data).Title);
        Assert.False(vm.IsBusy);
        vm.OnDialogClosed();
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task SubmittedSearchReportsEmptyResultsOrProviderFailure(bool failed, int remaining)
    {
        var status = failed ? ConnectorSearchStatus.Failed : ConnectorSearchStatus.Empty;
        var vm = OpenDialog(new SearchConnector(_ => Task.FromResult(ConnectorSearchResult.WithoutItems(status))));
        vm.SearchAgainTitle = "New album";

        await vm.SearchAgainAsync(immediate: true);

        Assert.Equal(remaining, vm.ResultListViewData.Data.Count);
        Assert.False(string.IsNullOrWhiteSpace(vm.ProviderPageError));
        vm.OnDialogClosed();
    }

    [Fact]
    public async Task NextProviderPageAppendsUniqueMatchesAndKeepsTheSelection()
    {
        var first = MakeResults("Original");
        var next = MakeResults("New edition").Items[0];
        next = next with { Reference = next.Reference with { ItemId = "43" } };
        var requests = 0;
        first = first with
        {
            NextPage = _ =>
            {
                requests++;
                return Task.FromResult(ConnectorSearchResult.FromItems([first.Items[0], next]));
            }
        };
        var vm = OpenDialog(new SearchConnector(_ => Task.FromResult(first)), first);
        var selected = vm.ResultListViewData.SelectedItem;
        Assert.Equal(0, requests);

        await vm.LoadNextProviderPageAsync();

        Assert.Equal(1, requests);
        Assert.Same(selected, vm.ResultListViewData.SelectedItem);
        Assert.Equal(ExpectedPagedTitles, vm.ResultListViewData.Data.Select(item => item.Title));
        Assert.False(vm.HasNextProviderPage);
        vm.OnDialogClosed();
    }

    [Fact]
    public async Task ShortViewportStopsAutoPagingWhenTheProviderPageAddsNoRows()
    {
        var first = MakeResults("Original");
        var later = MakeResults("New edition").Items[0];
        later = later with { Reference = later.Reference with { ItemId = "43" } };
        var requests = 0;
        first = first with
        {
            NextPage = _ =>
            {
                requests++;
                return Task.FromResult(ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty) with
                {
                    NextPage = _ =>
                    {
                        requests++;
                        return Task.FromResult(ConnectorSearchResult.FromItems([later]));
                    }
                });
            }
        };
        var vm = OpenDialog(new SearchConnector(_ => Task.FromResult(first)), first);

        await vm.LoadNextProviderPageAsync(fromScroll: false);
        await vm.LoadNextProviderPageAsync(fromScroll: false);
        Assert.Equal(1, requests);

        await vm.LoadNextProviderPageAsync(fromScroll: true);
        Assert.Equal(2, requests);
        Assert.Equal(ExpectedPagedTitles, vm.ResultListViewData.Data.Select(item => item.Title));
        vm.OnDialogClosed();
    }

    [Fact]
    public async Task TypingANewTitleCancelsAnOutstandingProviderPage()
    {
        var page = new TaskCompletionSource<ConnectorSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pageToken = default;
        var first = MakeResults("Original") with
        {
            NextPage = token =>
            {
                pageToken = token;
                return page.Task;
            }
        };
        var vm = OpenDialog(new SearchConnector(title => Task.FromResult(MakeResults(title))), first);
        var pending = vm.LoadNextProviderPageAsync();

        vm.SearchAgainTitle = "New title";
        await vm.SearchAgainAsync(immediate: true);
        page.SetResult(MakeResults("Stale page"));
        await pending;

        Assert.True(pageToken.IsCancellationRequested);
        Assert.Equal("New title", Assert.Single(vm.ResultListViewData.Data).Title);
        Assert.False(vm.HasNextProviderPage);
        vm.OnDialogClosed();
    }

    [Fact]
    public void AppendingResultPagesKeepsSelectionAndGlobalSortOrder()
    {
        var candidates = ConnectorSearchResult.FromItems(Enumerable.Range(1, 32).Select(index =>
            new ConnectorMedia(new MediaReference(ConnectorRegistry.TmdbId, MediaTypes.movie, index.ToString()),
                $"Candidate {index:00}", 1980 + index, null, null, null)).ToArray());
        var vm = OpenDialog(new SearchConnector(_ => Task.FromResult(candidates)), candidates);

        Assert.Equal(32, vm.AvailableResultCount);
        Assert.Equal(12, vm.ResultListViewData.Data.Count);
        var visible = vm.ResultListViewData.Data;
        var selected = visible[5];
        vm.ResultListViewData.SelectedItem = selected;
        vm.AppendResultPage();
        Assert.Same(visible, vm.ResultListViewData.Data);
        Assert.Same(selected, vm.ResultListViewData.SelectedItem);
        Assert.Equal(24, visible.Count);
        vm.AppendResultPage();
        vm.AppendResultPage();
        Assert.Equal(32, visible.Count);

        vm.SortCommand.Execute("Year");
        Assert.Equal("Candidate 32", vm.ResultListViewData.Data[0].Title);
        Assert.Same(selected, vm.ResultListViewData.SelectedItem);
        Assert.Equal(27, vm.ResultListViewData.Data.Count);
        vm.AppendResultPage();
        Assert.Equal("Candidate 01", vm.ResultListViewData.Data[^1].Title);
        vm.OnDialogClosed();
    }

    [Fact]
    public async Task AssignmentPickerKeepsFolderTitleAndClearingTheSearchBrowsesAgain()
    {
        var vm = OpenDialog(new SearchConnector(title => Task.FromResult(MakeResults(title.Length == 0 ? "Browse" : title))),
            MakeResults("Browse"), assignmentPicker: true);

        Assert.Equal("Original", vm.SearchTitle);
        Assert.Equal("", vm.SearchAgainTitle);
        Assert.True(vm.IsSearchFocused);
        vm.SearchAgainTitle = "Books";
        await vm.SearchAgainAsync(immediate: true);
        Assert.Equal("Books", vm.ResultListViewData.SelectedItem.Title);

        vm.SearchAgainTitle = "";
        await vm.SearchAgainAsync(immediate: true);
        Assert.Equal("Browse", vm.ResultListViewData.SelectedItem.Title);
        vm.OnDialogClosed();
    }

    [Fact]
    public void RegularFolderIconDialogShowsAnInitialProviderFailure()
    {
        var response = ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.RateLimited);
        var vm = OpenDialog(new SearchConnector(_ => Task.FromResult(response)), response,
            searchMode: IconPackConnector.Kind);

        Assert.Contains("HTTP 429", vm.ProviderPageError);
        vm.OnDialogClosed();
    }

    private static SearchResultViewModel OpenDialog(IMediaConnector connector, ConnectorSearchResult? initial = null,
        bool assignmentPicker = false, string searchMode = MediaTypes.movie)
    {
        var vm = new SearchResultViewModel(null!);
        var folder = Directory.CreateTempSubdirectory("folicon-live-search-");
        try
        {
            var parameters = new DialogParameters
            {
                { "query", "Original" },
                { "isAssignmentPicker", assignmentPicker },
                { "searchmode", searchMode },
                { "folderpath", folder.FullName },
                { "result", initial ?? MakeResults("Original") },
                { "connectors", new ConnectorRegistry { Tmdb = connector } }
            };
            if (assignmentPicker)
            {
                parameters.Add("initialSearchText", "");
            }
            vm.OnDialogOpened(parameters);
            return vm;
        }
        finally
        {
            folder.Delete();
        }
    }

    private static ConnectorSearchResult MakeResults(string title) => ConnectorSearchResult.FromItems(
        [new ConnectorMedia(new MediaReference(ConnectorRegistry.TmdbId, MediaTypes.movie, "42"),
            title, null, null, null, null)]);

    private sealed class SearchConnector(Func<string, Task<ConnectorSearchResult>> search) : IMediaConnector
    {
        Task<ConnectorSearchResult> IMediaConnector.SearchAsync(string mode, ParsedTitle title)
        {
            Assert.Equal(MediaTypes.movie, mode);
            return search(title.Title);
        }

        Task<ConnectorSearchResult> IMediaConnector.LookupAsync(MediaReference reference) =>
            throw new NotSupportedException($"Unexpected item lookup for {reference}.");

        Task<IReadOnlyList<ConnectorArtwork>> IMediaConnector.GetArtworkAsync(ConnectorMedia item) =>
            throw new NotSupportedException($"Unexpected artwork lookup for {item.Reference}.");

        Task<List<MediaVideo>> IMediaConnector.GetVideosAsync(MediaReference reference)
        {
            Assert.Equal(ConnectorRegistry.TmdbId, reference.ConnectorId);
            return Task.FromResult<List<MediaVideo>>([]);
        }
    }
}
