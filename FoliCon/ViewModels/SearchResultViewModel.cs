using FoliCon.Modules.Connectors;
using DelegateCommand = Prism.Commands.DelegateCommand;

namespace FoliCon.ViewModels;

[Localizable(false)]
public class SearchResultViewModel : BindableBase, IDialogAware
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan LiveSearchDelay = TimeSpan.FromMilliseconds(350);
    private int _searchVersion;
    private CancellationTokenSource _searchCancellation;
    private CancellationTokenSource _overviewCancellation;
    private ListItem _overviewSelection;


    #region Variables

    private string _fullFolderPath;
    private readonly IDialogService _dialogService;
    public DialogCloseListener RequestClose { get; }

    private ConnectorRegistry _connectors;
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
        set => SetProperty(ref field, value);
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

    #endregion Properties

    #region Commands

    public DelegateCommand<MouseButtonEventArgs> PickCommand { get; }
    public DelegateCommand SkipCommand { get; }
    public DelegateCommand SkipAllCommand { get; }
    public DelegateCommand SearchAgainCommand { get; }
    public DelegateCommand ResetPosterCommand { get; }
    public DelegateCommand<string> SortCommand { get; }

    #endregion Commands

    public SearchResultViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        SearchAgainCommand = new DelegateCommand(() => _ = SearchAgainAsync());
        SkipCommand = new DelegateCommand(delegate { CloseDialog("false"); });
        ResultListViewData = new ListViewData { Data = new ObservableCollection<ListItem>(), SelectedItem = null };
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
        _searchVersion++;
        _searchCancellation?.Cancel();
        _overviewCancellation?.Cancel();
        _overviewSelection = null;
    }
    public virtual void OnDialogOpened(IDialogParameters parameters)
    {
        SearchTitle = parameters.GetValue<string>("query");
        var result = parameters.GetValue<ConnectorSearchResult>("result");
        SearchMode = parameters.GetValue<string>("searchmode");
        _connectors = parameters.GetValue<ConnectorRegistry>("connectors");
        _pickPoster = parameters.GetValue<Action<ListItem, string>>("pickPoster");
        _fullFolderPath = parameters.GetValue<string>("folderpath");
        var parent = Directory.GetParent(_fullFolderPath);
        if (parent != null)
        {
            SkipAllText = Lang.SkipThisPlaceholderParent.Format(parent.Name);
        }
        SearchAgainTitle = SearchTitle;
        FileList = FileUtils.GetFileNamesFromFolder(_fullFolderPath);
        if (result.Items.Count > 0)
        {
            LoadData(result);
        }
        else if (result.Status == ConnectorSearchStatus.Empty &&
                 parameters.GetValue<bool>("allowAutomaticRetry") && !string.IsNullOrWhiteSpace(SearchTitle))
        {
            _ = ExecuteFallbackSearchAsync(SearchTitle);
        }
        else
        {
            IsSearchFocused = true;
        }
    }

    private async Task<ConnectorSearchResult> FindResultsAsync(string title, CancellationToken cancellationToken)
    {
        var searchTitle = title.Replace(@"\", " ");
        return await _connectors.SearchAsync(SearchMode, new ParsedTitle(searchTitle, IdType.None, "", 0), cancellationToken);
    }
    private void LoadData(ConnectorSearchResult result)
    {
        ResultListViewData.Data = new ObservableCollection<ListItem>(result.Items.Select(item => new ListItem
        {
            ConnectorMedia = item,
            ConnectorMediaKindLabel = _connectors.MediaKindName(item.Reference.Kind),
            Id = item.Reference.ItemId,
            Title = item.Title,
            Year = item.Year?.ToString(CultureInfo.InvariantCulture) ?? "",
            Rating = item.Rating?.ToString(CultureInfo.CurrentCulture) ?? "",
            Overview = item.Overview,
            Poster = item.Poster?.ThumbnailUrl,
            MediaType = item.Reference.Kind switch
            {
                MediaTypes.movie => MediaType.Movie,
                MediaTypes.tv => MediaType.Tv,
                _ => MediaType.Unknown
            }
        }));
        ResultListViewData.SelectedItem = ResultListViewData.Data[0];
        CurrentSort = defaultSortKey;
        PerformSelectionChanged();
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

            if (result.Items.Count > 0)
            {
                LoadData(result);
            }
            else
            {
                IsSearchFocused = true;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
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
        if (ResultListViewData?.Data == null || ResultListViewData.Data.Count == 0)
        {
            return;
        }

        var view = CollectionViewSource.GetDefaultView(ResultListViewData.Data);
        if (view == null)
        {
            return;
        }

        if (sortKey == defaultSortKey)
        {
            view.SortDescriptions.Clear();
            CurrentSort = defaultSortKey;
            view.Refresh();
            return;
        }

        if (CurrentSort == sortKey)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortDescending = sortKey != "Title";
        }

        CurrentSort = sortKey;
        var direction = _sortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending;

        view.SortDescriptions.Clear();
        var propName = sortKey switch
        {
            "Rating" => nameof(ListItem.NumericRating),
            "Year" => nameof(ListItem.NumericYear),
            _ => nameof(ListItem.Title)
        };
        view.SortDescriptions.Add(new SortDescription(propName, direction));
        view.Refresh();

        if (ResultListViewData.SelectedItem == null && ResultListViewData.Data.Count > 0)
        {
            ResultListViewData.SelectedItem = ResultListViewData.Data[0];
        }
    }

    internal async Task SearchAgainAsync()
    {
        var version = ++_searchVersion;
        _searchCancellation?.Cancel();
        using var request = new CancellationTokenSource();
        _searchCancellation = request;
        try
        {
            await Task.Delay(LiveSearchDelay, request.Token);
            var title = SearchAgainTitle;
            if (version != _searchVersion || string.IsNullOrWhiteSpace(title))
            {
                return;
            }

            var result = await FindResultsAsync(title, request.Token);
            if (version == _searchVersion && result.Items.Count > 0)
            {
                LoadData(result);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Search again failed");
        }
        finally
        {
            if (ReferenceEquals(_searchCancellation, request))
            {
                _searchCancellation = null;
            }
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

        _overviewCancellation?.Cancel();
        _overviewSelection = selected;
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
