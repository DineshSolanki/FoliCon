#nullable enable
using System.IO;
using FoliCon.Models.Constants;
using FoliCon.Models.Data;
using FoliCon.Modules.Connectors;
using FoliCon.ViewModels;

namespace FoliconTest;

public class SearchResultViewModelTests
{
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
        var first = vm.SearchAgainAsync();
        vm.SearchAgainTitle = "In";
        var second = vm.SearchAgainAsync();
        vm.SearchAgainTitle = "Inception";
        var final = vm.SearchAgainAsync();

        Assert.Equal("Inception", await started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(vm.IsBusy);
        Assert.False(vm.IsSearchFocused);
        response.SetResult(ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty));
        await Task.WhenAll(first, second, final);

        Assert.Equal(1, requestCount);

        Assert.False(vm.IsSearchFocused);
        Assert.Equal("Original", vm.ResultListViewData.SelectedItem.Title);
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

    private static SearchResultViewModel OpenDialog(IMediaConnector connector)
    {
        var vm = new SearchResultViewModel(null!);
        var folder = Directory.CreateTempSubdirectory("folicon-live-search-");
        try
        {
            vm.OnDialogOpened(new DialogParameters
            {
                { "query", "Original" },
                { "searchmode", MediaTypes.movie },
                { "folderpath", folder.FullName },
                { "result", MakeResults("Original") },
                { "connectors", new ConnectorRegistry { Tmdb = connector } }
            });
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
        public Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title) => search(title.Title);

        public Task<ConnectorSearchResult> LookupAsync(MediaReference reference) => throw new NotSupportedException();

        public Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item) =>
            throw new NotSupportedException();

        public Task<List<MediaVideo>> GetVideosAsync(MediaReference reference) =>
            Task.FromResult<List<MediaVideo>>([]);
    }
}
