using FoliCon.Modules.Connectors;
using DelegateCommand = Prism.Commands.DelegateCommand;

namespace FoliCon.ViewModels;

[Localizable(false)]
public class SearchResultViewModel : BindableBase, IDialogAware
{
    private const int ResultPageSize = 12;
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan LiveSearchDelay = TimeSpan.FromMilliseconds(220);
    private int _searchVersion;
    private CancellationTokenSource _searchCancellation;
    private string _inFlightLiveSearchTitle;
    private bool _liveSearchSubmitted;
    private CancellationTokenSource _providerPageCancellation;
    private Func<CancellationToken, Task<ConnectorSearchResult>> _nextProviderPage;
    private int? _autoFilledAtResultCount;
    private CancellationTokenSource _overviewCancellation;
    private readonly SemaphoreSlim _previewSlots = new(4);
    private readonly Dictionary<ListItem, CancellationTokenSource> _pendingResultPreviews = [];
    private readonly HashSet<ListItem> _failedResultPreviews = [];
    private ListItem[] _rankedResults = [];
    private ListItem[] _orderedResults = [];
    private ListItem _overviewSelection;
    private bool _acceptLiveSearch;
    private bool _allowEmptySearch;


    #region Variables

    private readonly IDialogService _dialogService;
    public DialogCloseListener RequestClose { get; }

    private ConnectorRegistry _connectors;
    private string _searchProviderId;
    private string _publisherId;
    private Action<ListItem, string> _pickPoster;

    #endregion Variables

    #region Properties

    public string Title
    {
        get;
        set => SetProperty(ref field, value);
    } = Lang.SearchResult;

    public string SearchTitle
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string BusyContent
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool IsBusy
    {
        get;
        set => SetProperty(ref field, value);
    }

    public double CustomRating
    {
        get;
        set => SetProperty(ref field, value);
    }

    public ListViewData ResultListViewData
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string SearchAgainTitle
    {
        get;
        set
        {
            if (SetProperty(ref field, value) && _acceptLiveSearch)
            {
                _ = SearchAgainAsync();
            }
        }
    }

    public string SkipAllText
    {
        get;
        set => SetProperty(ref field, value);
    } = Lang.SkipThisPlaceholder;

    public List<string> FileList
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string SearchMode
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool IsSearchFocused
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool ShowSubfolderProcessing { get; private set; }

    public bool SubfolderProcessingEnabled
    {
        get;
        set
        {
            SetProperty(ref field, value);
            Services.Settings.SubfolderProcessingEnabled = value;
            Services.Settings.Save();
        }
    } = Services.Settings.SubfolderProcessingEnabled;

    private const string defaultSortKey = "Default";
    private bool _sortDescending = true;


    public string CurrentSort
    {
        get;
        set => SetProperty(ref field, value);
    } = defaultSortKey;

    public string ResultPageCount => _orderedResults.Length > ResultPageSize
        ? $"{ResultListViewData.Data.Count} / {_orderedResults.Length}"
        : "";
    public int AvailableResultCount => _orderedResults.Length;
    internal bool HasNextProviderPage => _nextProviderPage != null;
    private string _loadedSearchTitle;
    private string _pageError;
    private string _submissionError;
    public string ProviderPageError => _submissionError ?? _pageError;

    private void SetPageError(string error) => SetProperty(ref _pageError, error, nameof(ProviderPageError));
    private void SetSubmissionError(string error) => SetProperty(ref _submissionError, error, nameof(ProviderPageError));

    #endregion Properties

    #region Commands

    public DelegateCommand<MouseButtonEventArgs> PickCommand { get; }
    public DelegateCommand SkipCommand { get; }
    public DelegateCommand SkipAllCommand { get; }
    public bool ShowSkipAll { get; private set; } = true;
    public DelegateCommand SearchAgainCommand { get; }
    public DelegateCommand ResetPosterCommand { get; }
    public DelegateCommand<string> SortCommand { get; }

    #endregion Commands

    public SearchResultViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        SearchAgainCommand = new DelegateCommand(() => _ = SearchAgainAsync(immediate: true));
        SkipCommand = new DelegateCommand(delegate { CloseDialog("false"); });
        ResultListViewData = new ListViewData { Data =
        [
        ], SelectedItem = null };
        PickCommand = new DelegateCommand<MouseButtonEventArgs>(PickMethod);
        ResetPosterCommand = new DelegateCommand(ResetPoster);
        SortCommand = new DelegateCommand<string>(SortMethod);
        SkipAllCommand = new DelegateCommand(delegate
        {
            CloseDialog("false", true);
        });
    }

    protected virtual void CloseDialog(string parameter) => CloseDialog(parameter, false);

    protected virtual void CloseDialog(string parameter, bool skipAll)
    {
        var result = parameter?.ToLower(CultureInfo.InvariantCulture) switch
        {
            "true" => ButtonResult.OK,
            "false" => ButtonResult.Cancel,
            _ => ButtonResult.None
        };
        var parameters = new DialogParameters
        {
            { "skipAll", skipAll }
        };
        RequestClose.Invoke(parameters, result);
    }

    public virtual bool CanCloseDialog() => true;

    public virtual void OnDialogClosed()
    {
        _acceptLiveSearch = false;
        _searchVersion++;
        _searchCancellation?.Cancel();
        _providerPageCancellation?.Cancel();
        _overviewCancellation?.Cancel();
        CancelResultPreviews();
        _overviewSelection = null;
    }
    public virtual void OnDialogOpened(IDialogParameters parameters)
    {
        SearchTitle = parameters.GetValue<string>("query");
        var result = parameters.GetValue<ConnectorSearchResult>("result");
        _searchProviderId = parameters.GetValue<string>("searchProviderId");
        _publisherId = parameters.GetValue<string>("publisherId");
        SearchMode = parameters.GetValue<string>("searchmode");
        var isAssignmentPicker = parameters.GetValue<bool>("isAssignmentPicker");
        _allowEmptySearch = isAssignmentPicker;
        ShowSkipAll = !isAssignmentPicker;
        RaisePropertyChanged(nameof(ShowSkipAll));
        ShowSubfolderProcessing = !isAssignmentPicker && !parameters.GetValue<bool>("isHierarchySearch");
        RaisePropertyChanged(nameof(ShowSubfolderProcessing));
        _connectors = parameters.GetValue<ConnectorRegistry>("connectors");
        _pickPoster = parameters.GetValue<Action<ListItem, string>>("pickPoster");
        var fullFolderPath = parameters.GetValue<string>("folderpath");
        var parent = Directory.GetParent(fullFolderPath);
        if (parent != null)
        {
            SkipAllText = Lang.SkipThisPlaceholderParent.Format(parent.Name);
        }
        SearchAgainTitle = parameters.GetValue<string>("initialSearchText") ?? SearchTitle;
        _acceptLiveSearch = true;
        FileList = FileUtils.GetFileNamesFromFolder(fullFolderPath);
        if (result.Items.Count > 0 || result.NextPage != null)
        {
            LoadData(result, SearchAgainTitle);
            if (isAssignmentPicker && string.IsNullOrEmpty(SearchAgainTitle))
            {
                IsSearchFocused = true;
            }
        }
        else if (result.Status == ConnectorSearchStatus.Empty &&
                 parameters.GetValue<bool>("allowAutomaticRetry") && !string.IsNullOrWhiteSpace(SearchTitle))
        {
            _ = ExecuteFallbackSearchAsync(SearchTitle);
        }
        else
        {
            IsSearchFocused = true;
            if ((isAssignmentPicker || SearchMode == IconPackConnector.Kind) && result.Status != ConnectorSearchStatus.Empty)
            {
                SetSubmissionError(PosterSearchStatusMessage.Get(result, SearchTitle, _connectors));
            }
        }
    }

    private async Task<ConnectorSearchResult> FindResultsAsync(string title, CancellationToken cancellationToken)
    {
        var query = new ParsedTitle(title.Replace(@"\", " "), IdType.None, "", 0);
        return _publisherId == null
            ? await _connectors.SearchAsync(SearchMode, query, _searchProviderId, cancellationToken)
            : (await _connectors.SearchOperationAsync(SearchMode, query, _searchProviderId, cancellationToken))
                .RestrictToPublisher(_publisherId);
    }
    private void LoadData(ConnectorSearchResult result, string title)
    {
        CancelResultPreviews();
        _failedResultPreviews.Clear();
        _nextProviderPage = result.NextPage;
        _loadedSearchTitle = title;
        SetSubmissionError(null);
        _autoFilledAtResultCount = null;
        SetPageError(null);
        _rankedResults =
        [
            .. result.Items.Select(CreateResultItem)
        ];
        _orderedResults = _rankedResults;
        CurrentSort = defaultSortKey;
        ResetResultPage();
        RaisePropertyChanged(nameof(AvailableResultCount));
    }

    private ListItem CreateResultItem(ConnectorMedia item) => new()
    {
        ConnectorMedia = item,
        CanBrowseArtwork = _connectors.CanBrowseArtwork(item),
        SearchProviderName = _connectors.ProviderName(item.Reference.ConnectorId),
        ConnectorMediaKindLabel = _connectors.MediaKindName(item.Reference.Kind),
        Id = item.Reference.ItemId,
        Title = item.Title,
        Year = item.Year?.ToString(CultureInfo.InvariantCulture) ?? "",
        Rating = item.Rating?.ToString(CultureInfo.CurrentCulture) ?? "",
        Overview = item.Overview,
        Poster = string.IsNullOrEmpty(item.Poster?.ThumbnailUrl) ? null : item.Poster.ThumbnailUrl,
        MediaType = item.Reference.Kind switch
        {
            MediaTypes.movie => MediaType.Movie,
            MediaTypes.tv => MediaType.Tv,
            _ => MediaType.Unknown
        }
    };

    private void ResetResultPage(ListItem selected = null, int visibleCount = ResultPageSize)
    {
        visibleCount = Math.Max(visibleCount, Array.IndexOf(_orderedResults, selected) + 1);
        var page = new ObservableCollection<ListItem>(_orderedResults.Take(visibleCount));
        ResultListViewData.Data = page;
        ResultListViewData.SelectedItem = page.Contains(selected) ? selected : page.FirstOrDefault();
        RaisePropertyChanged(nameof(ResultPageCount));
        PerformSelectionChanged();
    }

    internal void AppendResultPage()
    {
        if (!_acceptLiveSearch)
        {
            return;
        }

        var shown = ResultListViewData.Data.Count;
        var end = Math.Min(shown + ResultPageSize, _orderedResults.Length);
        for (var index = shown; index < end; index++)
        {
            ResultListViewData.Data.Add(_orderedResults[index]);
        }

        if (end > shown)
        {
            RaisePropertyChanged(nameof(ResultPageCount));
        }
    }

    internal async Task LoadNextProviderPageAsync(bool fromScroll = true)
    {
        if (!_acceptLiveSearch || _nextProviderPage == null || _providerPageCancellation != null ||
            _searchCancellation != null || ResultListViewData.Data.Count < _orderedResults.Length ||
            !fromScroll && (ProviderPageError != null || _autoFilledAtResultCount == AvailableResultCount))
        {
            return;
        }

        if (!fromScroll)
        {
            _autoFilledAtResultCount = AvailableResultCount;
        }

        var version = _searchVersion;
        using var request = new CancellationTokenSource();
        _providerPageCancellation = request;
        SetPageError(null);
        try
        {
            var page = await _nextProviderPage(request.Token);
            if (request.IsCancellationRequested || version != _searchVersion)
            {
                return;
            }

            if (page.Status is not (ConnectorSearchStatus.Empty or ConnectorSearchStatus.Found))
            {
                SetPageError(PosterSearchStatusMessage.Get(page, _loadedSearchTitle, _connectors));
                return;
            }

            ApplyProviderPage(page);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Cancellation belongs to the superseded or closed dialog operation.
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Could not load the next connector search page");
            if (version == _searchVersion)
            {
                SetPageError(Lang.NetworkError);
            }
        }
        finally
        {
            _providerPageCancellation = null;
        }
    }

    private void ApplyProviderPage(ConnectorSearchResult page)
    {
        var seen = _rankedResults.Select(item => item.ConnectorMedia.Reference).ToHashSet();
        var added = page.Items.Where(item => seen.Add(item.Reference)).Select(CreateResultItem).ToArray();
        _nextProviderPage = page.NextPage;
        if (added.Length > 0)
        {
            var selected = ResultListViewData.SelectedItem;
            _rankedResults = [.. _rankedResults, .. added];
            _orderedResults = SortLoadedResults(CurrentSort);
            if (CurrentSort == defaultSortKey)
            {
                AppendResultPage();
                if (selected == null)
                {
                    ResultListViewData.SelectedItem = ResultListViewData.Data.FirstOrDefault();
                }
            }
            else
            {
                var visibleCount = Math.Max(ResultListViewData.Data.Count + ResultPageSize,
                    Array.IndexOf(_orderedResults, selected) + 1);
                ResetResultPage(selected, visibleCount);
            }

            RaisePropertyChanged(nameof(AvailableResultCount));
        }
    }

    internal void UpdateVisibleResultPreviews(IEnumerable<ListItem> visible)
    {
        if (!_acceptLiveSearch)
        {
            return;
        }

        var ordered = visible.Prepend(ResultListViewData.SelectedItem)
            .Where(item => item?.InitialPosterPreview == null && item?.ConnectorMedia?.Poster?.PreviewSourceUrl != null)
            .Distinct().ToArray();
        var wanted = ordered.ToHashSet();

        foreach (var item in _pendingResultPreviews.Keys.Where(item => !wanted.Contains(item)).ToArray())
        {
            var request = _pendingResultPreviews[item];
            _pendingResultPreviews.Remove(item);
            item.IsPosterPreviewLoading = false;
            request.Cancel();
        }

        foreach (var item in ordered.Where(item => !_pendingResultPreviews.ContainsKey(item) && !_failedResultPreviews.Contains(item)))
        {
            _ = FetchResultPreviewAsync(item);
        }
    }

    private void CancelResultPreviews()
    {
        var pending = _pendingResultPreviews.ToArray();
        _pendingResultPreviews.Clear();
        foreach (var (item, request) in pending)
        {
            item.IsPosterPreviewLoading = false;
            request.Cancel();
        }
    }

    private async Task FetchResultPreviewAsync(ListItem item)
    {
        using var request = new CancellationTokenSource();
        _pendingResultPreviews.Add(item, request);
        item.IsPosterPreviewLoading = true;
        try
        {
            await _previewSlots.WaitAsync(request.Token);
            try
            {
                request.Token.ThrowIfCancellationRequested();
                var media = item.ConnectorMedia;
                var path = await _connectors.PreviewPosterAsync(media.Reference.ConnectorId, media.Poster.PreviewSourceUrl, request.Token);
                if (!request.IsCancellationRequested)
                {
                    item.SetInitialPosterPreview(path);
                }
            }
            finally
            {
                _previewSlots.Release();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Cancellation belongs to the superseded or closed dialog operation.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                      or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            if (!request.IsCancellationRequested)
            {
                _failedResultPreviews.Add(item);
                Logger.Debug(ex, "Could not load search thumbnail for {Title}", item.Title);
            }
        }
        finally
        {
            if (_pendingResultPreviews.TryGetValue(item, out var active) && ReferenceEquals(active, request))
            {
                _pendingResultPreviews.Remove(item);
                item.IsPosterPreviewLoading = false;
            }
        }
    }

    internal async Task ExecuteFallbackSearchAsync(string searchTitle)
    {
        var version = ++_searchVersion;
        using var request = new CancellationTokenSource();
        _searchCancellation = request;
        IsBusy = true;
        BusyContent = Lang.SearchingWithName.Format(searchTitle);
        try
        {
            var result = await FindResultsAsync(searchTitle, request.Token);
            if (version != _searchVersion)
            {
                return;
            }

            if (result.Items.Count > 0 || result.NextPage != null)
            {
                LoadData(result, searchTitle);
            }
            else
            {
                IsSearchFocused = true;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Cancellation belongs to the superseded or closed dialog operation.
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Fallback search failed for {SearchTitle}", searchTitle);
            if (version == _searchVersion)
            {
                IsSearchFocused = true;
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCancellation, request))
            {
                _searchCancellation = null;
            }

            IsBusy = false;
        }
    }
    private void SortMethod(string sortKey)
    {
        if (_rankedResults.Length == 0)
        {
            return;
        }

        _sortDescending = CurrentSort == sortKey ? !_sortDescending : sortKey != "Title";
        CurrentSort = sortKey;
        _orderedResults = SortLoadedResults(sortKey);
        ResetResultPage(ResultListViewData.SelectedItem);
    }

    private ListItem[] SortLoadedResults(string sortKey) => sortKey switch
    {
        "Rating" => SortResults(item => item.NumericRating),
        "Year" => SortResults(item => item.NumericYear),
        "Title" => SortResults(item => item.Title),
        _ => _rankedResults
    };

    private ListItem[] SortResults<TKey>(Func<ListItem, TKey> key) =>
    [
        .. _sortDescending
            ? _rankedResults.OrderByDescending(key)
            : _rankedResults.OrderBy(key)
    ];

    internal async Task SearchAgainAsync(bool immediate = false)
    {
        var title = SearchAgainTitle?.Trim() ?? "";
        var canSearch = _allowEmptySearch || title.Length > 0;
        if (immediate && canSearch && title == _inFlightLiveSearchTitle)
        {
            _liveSearchSubmitted = true;
            return;
        }

        var version = ++_searchVersion;
        var cancelSearch = _searchCancellation?.CancelAsync() ?? Task.CompletedTask;
        var cancelPage = _providerPageCancellation?.CancelAsync() ?? Task.CompletedTask;
        using var request = new CancellationTokenSource();
        _searchCancellation = request;
        _inFlightLiveSearchTitle = immediate ? title : null;
        _liveSearchSubmitted = immediate;
        try
        {
            if (!immediate)
            {
                await Task.Delay(LiveSearchDelay, request.Token);
            }

            if (version != _searchVersion || !canSearch)
            {
                return;
            }

            _inFlightLiveSearchTitle = title;
            SetSubmissionError(null);
            if (_overviewCancellation is { IsCancellationRequested: false } overview)
            {
                _overviewSelection = null;
                await overview.CancelAsync();
            }

            var result = await FindResultsAsync(title, request.Token);
            if (version != _searchVersion)
            {
                return;
            }

            ApplyLiveSearchResult(result, title);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Cancellation belongs to the superseded or closed dialog operation.
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Search again failed");
            if (version == _searchVersion && _liveSearchSubmitted)
            {
                SetSubmissionError(Lang.NetworkError);
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCancellation, request))
            {
                _searchCancellation = null;
                _inFlightLiveSearchTitle = null;
            }
            await Task.WhenAll(cancelSearch, cancelPage);
        }
    }

    private void ApplyLiveSearchResult(ConnectorSearchResult result, string title)
    {
        if (result.Items.Count > 0 || result.NextPage != null ||
            _liveSearchSubmitted && result.Status == ConnectorSearchStatus.Empty)
        {
            LoadData(result, title);
        }

        if (result.Items.Count == 0 && result.NextPage == null)
        {
            if (_liveSearchSubmitted)
            {
                SetSubmissionError(PosterSearchStatusMessage.Get(result, title, _connectors));
            }

            _ = LoadSelectedOverviewAsync(ResultListViewData.SelectedItem);
        }
    }

    private void PickMethod(MouseButtonEventArgs eventArgs)
    {
        Logger.Trace("PickMethod called with {@EventArgs}", eventArgs);
        if (eventArgs is not null)
        {
            var dataContext = ((FrameworkElement)eventArgs.OriginalSource).DataContext;
            if (dataContext is not ListItem)
            {
                return;
            }
        }

        if (ResultListViewData.SelectedItem == null)
        {
            Logger.Warn("No Item selected");
            return;
        }
        var rating = CustomRating == 0 ? "" : CustomRating.ToString(CultureInfo.CurrentCulture);
        try
        {
            _pickPoster(ResultListViewData.SelectedItem, rating);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Could not select poster for {SearchTitle}", SearchTitle);
            MessageBox.Show(ex.Message == "NoPoster"
                ? CustomMessageBox.Warning(Lang.NoPosterFound, SearchTitle)
                : CustomMessageBox.Error(ex.Message, SearchTitle));
            return;
        }

        CloseDialog("true");
    }

    private DelegateCommand _mouseDoubleClickCommand;
    public ICommand MouseDoubleClickCommand => _mouseDoubleClickCommand ??= new DelegateCommand(MouseDoubleClick);


    private void MouseDoubleClick()
    {
        Logger.Debug("MouseDoubleClick called with {@SelectedItem}", ResultListViewData.SelectedItem);
        if (ResultListViewData.SelectedItem == null)
        {
            return;
        }

        _dialogService.ShowPosterPicker(new PosterPickerDialogParams
        {
            Item = ResultListViewData.SelectedItem,
            Connectors = _connectors
        });
    }

    private DelegateCommand _selectionChanged;
    public ICommand SelectionChanged => _selectionChanged ??= new DelegateCommand(PerformSelectionChanged);

    private async void PerformSelectionChanged()
    {
        var selected = ResultListViewData.SelectedItem;
        _ = LoadSelectedOverviewAsync(selected);
        if (selected?.ConnectorMedia is not { } media)
        {
            return;
        }

        CustomRating = selected.NumericRating;
        if (selected.Videos != null)
        {
            return;
        }

        try
        {
            selected.Videos = [];
            selected.Videos = await _connectors.GetVideosAsync(media.Reference);
        }
        catch (Exception ex)
        {
            selected.Videos = null;
            Logger.Warn(ex, "Could not load videos for {Title}", selected.Title);
        }
    }

    private async Task LoadSelectedOverviewAsync(ListItem selected)
    {
        if (ReferenceEquals(_overviewSelection, selected))
        {
            return;
        }

        var cancellation = _overviewCancellation?.CancelAsync() ?? Task.CompletedTask;
        _overviewSelection = selected;
        await cancellation;
        if (!ReferenceEquals(_overviewSelection, selected))
        {
            return;
        }
        if (selected?.ConnectorMedia is not { } item || !string.IsNullOrWhiteSpace(selected.Overview) ||
            !_connectors.IsCommunity(item.Reference.ConnectorId))
        {
            return;
        }

        using var request = new CancellationTokenSource();
        _overviewCancellation = request;
        try
        {
            var overview = await _connectors.GetOverviewAsync(item.Reference, request.Token);
            if (!request.IsCancellationRequested && ReferenceEquals(_overviewSelection, selected) && overview != null)
            {
                selected.Overview = overview;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Cancellation belongs to the superseded or closed dialog operation.
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not load synopsis for connector {ConnectorId}", item.Reference.ConnectorId);
        }
        finally
        {
            if (ReferenceEquals(_overviewCancellation, request))
            {
                _overviewCancellation = null;
            }
        }
    }

    private void ResetPoster()
    {
        if (ResultListViewData.SelectedItem == null)
        {
            Logger.Warn("ResetPoster called with null SelectedItem");
            return;
        }
        ResultListViewData.SelectedItem.ResetInitialPoster();
    }

}
