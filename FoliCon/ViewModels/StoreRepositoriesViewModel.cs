#nullable enable
using FoliCon.Modules.Protocol;

namespace FoliCon.ViewModels;

internal sealed class StoreSourceChoice(string repository, string name, bool selected) : BindableBase
{
    public string Repository { get; } = repository;
    public string Name { get; } = name;
    public bool IsSelected { get => field; set => SetProperty(ref field, value); } = selected;
}

internal sealed class StoreRepositoriesViewModel : BindableBase
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly AppConfig _settings;
    private readonly ExternalStoreCatalog _catalog;
    private readonly IDialogService _dialogs;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _closed;
    private CancellationTokenSource? _load;
    private string? _editingRepository;
    private bool _updatingSources;
    private StorePackageKind? _category;

    internal StoreRepositoriesViewModel(AppConfig settings, ExternalStoreCatalog catalog, IDialogService dialogs)
    {
        _settings = settings;
        _closed = _lifetime.Token;
        _catalog = catalog;
        _dialogs = dialogs;
        Repositories = new ObservableCollection<string>(settings.ReadStoreRepositories());
        Sources = new ObservableCollection<StoreSourceChoice>(
            Repositories.Prepend(StoreRepositories.Official).Select(repository => NewSource(repository, true)));
        SaveCommand = new DelegateCommand(SaveRepository);
        EditCommand = new DelegateCommand(EditRepository, () => SelectedRepository != null)
            .ObservesProperty(() => SelectedRepository);
        CancelEditCommand = new DelegateCommand(ClearEditor);
        RemoveCommand = new DelegateCommand(RemoveRepository, () => SelectedRepository != null)
            .ObservesProperty(() => SelectedRepository);
        OpenPackageCommand = new DelegateCommand<ExternalStorePackage>(
            async package => await OpenPackageAsync(package), package => package != null && !IsDownloading)
            .ObservesProperty(() => IsDownloading);
    }

    public ObservableCollection<string> Repositories { get; }
    public ObservableCollection<StoreSourceChoice> Sources { get; }
    public string RepositoryInput { get; set => SetProperty(ref field, value); } = "";
    public IReadOnlyList<ExternalStorePackage> Packages
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(ShowExternalPane));
                FilterPackages();
            }
        }
    } = [];
    public IReadOnlyList<ExternalStorePackage> VisiblePackages { get; private set => SetProperty(ref field, value); } = [];

    internal string ThemeSearch
    {
        get;
        set
        {
            if (SetProperty(ref field, value.Trim()))
            {
                FilterPackages();
            }
        }
    } = "";

    private void FilterPackages() =>
        VisiblePackages = _category == StorePackageKind.Theme && !string.IsNullOrWhiteSpace(ThemeSearch)
            ? Packages.Where(PackageMatchesThemeSearch).ToArray()
            : Packages;

    private bool PackageMatchesThemeSearch(ExternalStorePackage package) =>
        package.Name.Contains(ThemeSearch, StringComparison.CurrentCultureIgnoreCase) ||
        package.Author?.Contains(ThemeSearch, StringComparison.CurrentCultureIgnoreCase) == true ||
        package.Description?.Contains(ThemeSearch, StringComparison.CurrentCultureIgnoreCase) == true;
    public string Status { get; private set => SetProperty(ref field, value); } = "";
    public string SettingsStatus { get; private set => SetProperty(ref field, value); } = "";
    public bool IsDownloading
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(CanChangeSource));
            }
        }
    }
    public bool CanChangeSource => !IsDownloading;
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand EditCommand { get; }
    public DelegateCommand CancelEditCommand { get; }
    public DelegateCommand RemoveCommand { get; }
    public DelegateCommand<ExternalStorePackage> OpenPackageCommand { get; }
    public string? SelectedRepository { get; set => SetProperty(ref field, value); }
    public bool IsEditing => _editingRepository != null;
    public string SaveLabel => LangProvider.GetLang(IsEditing ? "StoreRepositoriesSaveEdit" : "StoreRepositoriesAdd");
    public bool ShowOfficial => Sources[0].IsSelected;
    public bool ShowExternal => Sources.Skip(1).Any(source => source.IsSelected);
    public bool ShowExternalPane => ShowExternal && (!ShowOfficial || Packages.Count > 0 || CatalogLoadFailed);
    private bool CatalogLoadFailed
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(ShowExternalPane));
            }
        }
    }
    public bool AllSources
    {
        get => Sources.All(source => source.IsSelected);
        set
        {
            _updatingSources = true;
            try
            {
                foreach (var source in Sources)
                {
                    source.IsSelected = value;
                }
            }
            finally
            {
                _updatingSources = false;
            }
            SourcesChanged();
        }
    }
    public string SourceSummary
    {
        get
        {
            if (AllSources)
            {
                return LangProvider.GetLang("StoreRepositoriesAll");
            }
            var selected = Sources.Where(source => source.IsSelected).ToArray();
            return selected.Length switch
            {
                0 => LangProvider.GetLang("StoreRepositoriesNone"),
                1 => selected[0].Name,
                _ => string.Format(LangProvider.Culture, LangProvider.GetLang("StoreRepositoriesSelected"), selected.Length)
            };
        }
    }
    public string PackageActionLabel => LangProvider.GetLang(_category == StorePackageKind.IconPack
        ? "StoreRepositoriesDownload" : "StoreRepositoriesReviewInstall");

    internal void SetCategory(StorePackageKind? category)
    {
        _category = category;
        RaisePropertyChanged(nameof(PackageActionLabel));
        _ = RefreshAsync();
    }

    private StoreSourceChoice NewSource(string repository, bool selected)
    {
        var source = new StoreSourceChoice(repository, repository == StoreRepositories.Official
            ? LangProvider.GetLang("StoreRepositoriesOfficialName") : repository, selected);
        source.PropertyChanged += SourceChanged;
        return source;
    }

    private void SourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_updatingSources)
        {
            SourcesChanged();
        }
    }

    private void SourcesChanged()
    {
        RaisePropertyChanged(nameof(AllSources));
        RaisePropertyChanged(nameof(ShowOfficial));
        RaisePropertyChanged(nameof(ShowExternal));
        RaisePropertyChanged(nameof(ShowExternalPane));
        RaisePropertyChanged(nameof(SourceSummary));
        _ = RefreshAsync();
    }

    private void EditRepository()
    {
        _editingRepository = SelectedRepository;
        RepositoryInput = _editingRepository ?? "";
        SettingsStatus = "";
        RaisePropertyChanged(nameof(IsEditing));
        RaisePropertyChanged(nameof(SaveLabel));
    }

    private void ClearEditor()
    {
        _editingRepository = null;
        RepositoryInput = "";
        SettingsStatus = "";
        RaisePropertyChanged(nameof(IsEditing));
        RaisePropertyChanged(nameof(SaveLabel));
    }

    private void SaveRepository()
    {
        var repository = StoreRepositories.Parse(RepositoryInput);
        if (repository == null)
        {
            SettingsStatus = LangProvider.GetLang("StoreRepositoriesInvalid");
            return;
        }
        if (string.Equals(repository, StoreRepositories.Official, StringComparison.OrdinalIgnoreCase))
        {
            SettingsStatus = LangProvider.GetLang("StoreRepositoriesOfficial");
            return;
        }
        var existing = Repositories.FirstOrDefault(item => string.Equals(item, repository, StringComparison.OrdinalIgnoreCase));
        if (existing != null && existing != _editingRepository)
        {
            SettingsStatus = LangProvider.GetLang("StoreRepositoriesDuplicate");
            return;
        }
        if (_editingRepository == null && Repositories.Count >= StoreRepositories.Limit)
        {
            SettingsStatus = string.Format(LangProvider.Culture, LangProvider.GetLang("StoreRepositoriesLimit"), StoreRepositories.Limit);
            return;
        }
        var index = _editingRepository == null ? -1 : Repositories.IndexOf(_editingRepository);
        var updated = Repositories.ToList();
        if (index < 0)
        {
            updated.Add(repository);
        }
        else
        {
            updated[index] = repository;
        }
        if (!TrySave(updated))
        {
            return;
        }

        if (index < 0)
        {
            var include = AllSources;
            Repositories.Add(repository);
            Sources.Add(NewSource(repository, include));
        }
        else
        {
            Repositories[index] = repository;
            var previous = Sources[index + 1];
            previous.PropertyChanged -= SourceChanged;
            Sources[index + 1] = NewSource(repository, previous.IsSelected);
        }
        SelectedRepository = repository;
        ClearEditor();
        SourcesChanged();
    }

    private void RemoveRepository()
    {
        if (SelectedRepository is not { } repository || !TrySave(Repositories.Where(item => item != repository)))
        {
            return;
        }

        var index = Repositories.IndexOf(repository);
        Repositories.RemoveAt(index);
        Sources[index + 1].PropertyChanged -= SourceChanged;
        Sources.RemoveAt(index + 1);
        SelectedRepository = Repositories.FirstOrDefault();
        ClearEditor();
        SourcesChanged();
    }

    private bool TrySave(IEnumerable<string> repositories)
    {
        try
        {
            _settings.SaveStoreRepositories(repositories);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not save additional Store repositories");
            SettingsStatus = LangProvider.GetLang("StoreRepositoriesSaveFailed");
            return false;
        }
    }

    internal async Task RefreshAsync()
    {
        var cancelPrevious = _load?.CancelAsync() ?? Task.CompletedTask;
        CatalogLoadFailed = false;
        Packages = [];
        var sources = Sources.Skip(1).Where(source => source.IsSelected).ToArray();
        if (_category is not { } category || sources.Length == 0 || _closed.IsCancellationRequested)
        {
            Status = "";
            await cancelPrevious;
            return;
        }

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_closed);
        _load = request;
        Status = LangProvider.GetLang("PackageLoading");
        try
        {
            await cancelPrevious;
            request.Token.ThrowIfCancellationRequested();
            var pending = sources.Select(source => ReadSourceAsync(source.Repository, category, request.Token)).ToList();
            var unavailable = new List<string>();
            while (pending.Count != 0)
            {
                var completed = await Task.WhenAny(pending);
                pending.Remove(completed);
                var (repository, packages) = await completed;
                request.Token.ThrowIfCancellationRequested();
                if (packages == null)
                {
                    unavailable.Add(repository);
                }
                else if (packages.Length > 0)
                {
                    Packages = Packages.Concat(packages).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(item => item.Repository, StringComparer.OrdinalIgnoreCase).ToArray();
                }
            }
            CatalogLoadFailed = unavailable.Count > 0;
            var emptyStatus = Packages.Count == 0 ? LangProvider.GetLang("StoreRepositoriesNoPackages") : "";
            Status = CatalogLoadFailed
                ? string.Format(LangProvider.Culture, LangProvider.GetLang("StoreRepositoriesPartialFailure"), string.Join(", ", unavailable))
                : emptyStatus;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // A newer selection or closing the Store superseded this catalog request.
        }
        finally
        {
            if (_load == request)
            {
                _load = null;
            }
        }
    }

    private async Task<(string Repository, ExternalStorePackage[]? Packages)> ReadSourceAsync(
        string repository, StorePackageKind category, CancellationToken token)
    {
        try
        {
            return (repository, await _catalog.ReadAsync(repository, category, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return (repository, null);
        }
        catch (Exception ex) when (IconPackStore.Recoverable(ex, token))
        {
            Logger.Warn(ex, "Could not load the Store catalog for {Repository}", repository);
            return (repository, null);
        }
    }

    private async Task OpenPackageAsync(ExternalStorePackage? package)
    {
        if (package == null || IsDownloading || _closed.IsCancellationRequested || !Packages.Contains(package))
        {
            return;
        }

        if (package.IconPack is not { } iconPack)
        {
            var dispatcher = new DeepLinkDispatcher();
            await dispatcher.DispatchAsync(dispatcher.Parse(package.InstallLink), _dialogs);
            return;
        }

        IsDownloading = true;
        Status = LangProvider.GetLang("StoreRepositoriesDownloading");
        try
        {
            await IconPackStore.ForGitHubRepository(package.Repository).DownloadOfflineAsync(iconPack, _closed);
            if (Packages.Contains(package))
            {
                Status = LangProvider.GetLang("StoreRepositoriesDownloaded");
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // Closing the Store cancels the pending offline download.
        }
        catch (Exception ex) when (IconPackStore.Recoverable(ex, _closed))
        {
            Logger.Warn(ex, "Could not download icon pack {Pack} from {Repository}", package.Id, package.Repository);
            if (Packages.Contains(package))
            {
                Status = LangProvider.GetLang("StoreRepositoriesDownloadFailed");
            }
        }
        finally
        {
            IsDownloading = false;
        }
    }

    internal void Close()
    {
        if (!_closed.IsCancellationRequested)
        {
            try { _lifetime.Cancel(); }
            finally { _lifetime.Dispose(); }
        }
    }
}
