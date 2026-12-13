#nullable enable
using FoliCon.Models.Themes;
using FoliCon.Modules.Connectors;
using FoliCon.Modules.Themes;
using Microsoft.Win32;
using Prism.Events;

namespace FoliCon.ViewModels;

/// <summary>
/// Unified Store ViewModel for community themes, icon overlays, and connectors.
/// Supports transient live theme previews with automatic Memento rollback on exit/cancel.
/// </summary>
public class FoliConStoreViewModel : BindableBase, IDialogAware
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly IOverlayRepositoryService _overlayRepositoryService;
    private readonly IThemeRepositoryService _themeRepositoryService;
    private readonly IThemeStorageService _themeStorageService;
    private readonly IThemeParser _themeParser;
    private readonly SubscriptionToken? _connectorStoreSubscription;

    // Theme Preview Memento Snapshot
    private ThemeStateSnapshot? _previewSnapshot;

    public FoliConStoreViewModel(
        DialogCloseListener requestClose,
        IOverlayRepositoryService overlayRepositoryService,
        IThemeRepositoryService themeRepositoryService,
        IThemeStorageService themeStorageService,
        IThemeParser themeParser,
        IDialogService dialogService,
        IEventAggregator? events = null)
    {
        RequestClose = requestClose;
        _overlayRepositoryService = overlayRepositoryService ?? throw new ArgumentNullException(nameof(overlayRepositoryService));
        _themeRepositoryService = themeRepositoryService ?? throw new ArgumentNullException(nameof(themeRepositoryService));
        _themeStorageService = themeStorageService ?? throw new ArgumentNullException(nameof(themeStorageService));
        _themeParser = themeParser ?? throw new ArgumentNullException(nameof(themeParser));

        // Dedicated Child ViewModel for full Overlays catalog experience
        OverlaysViewModel = new OverlayStoreViewModel(_overlayRepositoryService, dialogService);
        OverlaysViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OverlayStoreViewModel.StatusMessage) && SelectedTabIndex == 1)
            {
                RaisePropertyChanged(nameof(StatusMessage));
            }
        };
        ConnectorsViewModel = new ConnectorStoreViewModel(ConnectorRepository.ForCurrentApp(), ConnectorStore.ForCurrentUser(),
            id => events?.GetEvent<ConnectorStoreChangedEvent>().Publish(id));
        _connectorStoreSubscription = events?.GetEvent<ConnectorStoreChangedEvent>()
            .Subscribe(_ => ConnectorsViewModel.RefreshEntries());
        IconPacksViewModel = new IconPackStoreViewModel(IconPackStore.ForCurrentUser());
        RepositoriesViewModel = new StoreRepositoriesViewModel(Services.Settings,
            new ExternalStoreCatalog(new DeclarativeConnectorTransport(), typeof(FoliConStoreViewModel).Assembly.GetName().Version!),
            dialogService);
        RepositoriesViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(StoreRepositoriesViewModel.ShowOfficial))
            {
                LoadSelectedOfficialCatalog();
                RaisePropertyChanged(nameof(StatusMessage));
            }
        };
        IconPacksViewModel.PropertyChanged += (_, e) =>
        {
            if (IsIconPacksTabSelected && e.PropertyName == nameof(IconPackStoreViewModel.StatusMessage))
            {
                RaisePropertyChanged(nameof(StatusMessage));
            }
        };
        ConnectorsViewModel.PropertyChanged += (_, e) =>
        {
            if (IsConnectorsTabSelected && e.PropertyName == nameof(ConnectorStoreViewModel.StatusMessage))
            {
                RaisePropertyChanged(nameof(StatusMessage));
            }
        };

        VisibleThemes = CollectionViewSource.GetDefaultView(Themes);
        VisibleThemes.Filter = FilterTheme;

        // Theme Commands
        PreviewThemeCommand = new DelegateCommand<ThemeCardViewModel>(ExecutePreviewTheme);
        RevertPreviewCommand = new DelegateCommand(ExecuteRevertPreview, () => IsPreviewing)
            .ObservesProperty(() => IsPreviewing);
        ApplyThemeCommand = new DelegateCommand<ThemeCardViewModel>(async t => await ExecuteApplyThemeAsync(t));
        InstallThemeCommand = new DelegateCommand<ThemeCardViewModel>(async t => await ExecuteInstallThemeAsync(t));
        UpdateThemeCommand = new DelegateCommand<ThemeCardViewModel>(async t => await ExecuteUpdateThemeAsync(t));
        UninstallThemeCommand = new DelegateCommand<ThemeCardViewModel>(
            ExecuteUninstallTheme,
            card => card?.CanUninstall == true);
        ExportThemeCommand = new DelegateCommand<ThemeCardViewModel>(async t => await ExecuteExportThemeAsync(t));
        OpenThemesFolderCommand = new DelegateCommand(ExecuteOpenThemesFolder);

        // Overlay Commands (delegated to OverlaysViewModel for full capability and compatibility)
        InstallOverlayCommand = OverlaysViewModel.InstallCommand;
        UpdateOverlayCommand = OverlaysViewModel.UpdateCommand;
        UninstallOverlayCommand = OverlaysViewModel.UninstallCommand;

        RefreshCommand = new DelegateCommand(async () =>
        {
            if (IsRepositoriesTabSelected)
            {
                return;
            }
            var externalRefresh = RepositoriesViewModel.RefreshAsync();
            if (RepositoriesViewModel.ShowOfficial)
            {
                await RefreshOfficialCatalogAsync();
            }
            await externalRefresh;
        });
        CloseCommand = new DelegateCommand(ExecuteClose);
    }

    private async Task RefreshOfficialCatalogAsync()
    {
        if (IsIconPacksTabSelected)
        {
            await IconPacksViewModel.LoadAsync();
            return;
        }
        if (IsConnectorsTabSelected)
        {
            await ConnectorsViewModel.LoadAsync();
            return;
        }

        await LoadAllCatalogsAsync(forceRefresh: true);
    }

    private void LoadSelectedOfficialCatalog()
    {
        if (!RepositoriesViewModel.ShowOfficial)
        {
            return;
        }
        if (IsConnectorsTabSelected && !ConnectorsViewModel.HasLoaded)
        {
            _ = ConnectorsViewModel.LoadAsync();
        }
        if (IsIconPacksTabSelected && !IconPacksViewModel.HasLoaded)
        {
            _ = IconPacksViewModel.LoadAsync();
        }
    }

    private void UpdateRepositoryCategory() => RepositoriesViewModel.SetCategory(SelectedTabIndex switch
    {
        0 => StorePackageKind.Theme,
        1 => StorePackageKind.Overlay,
        2 => StorePackageKind.Connector,
        3 => StorePackageKind.IconPack,
        _ => null
    });

    #region Tab & Navigation Properties

    public int SelectedTabIndex
    {
        get;
        set
        {
            if (!SetProperty(ref field, value))
            {
                return;
            }
            ApplyFilter();
            RaisePropertyChanged(nameof(IsThemesTabSelected));
            RaisePropertyChanged(nameof(IsOverlaysTabSelected));
            RaisePropertyChanged(nameof(IsConnectorsTabSelected));
            RaisePropertyChanged(nameof(IsIconPacksTabSelected));
            RaisePropertyChanged(nameof(IsRepositoryFilterVisible));
            RaisePropertyChanged(nameof(StatusMessage));
            UpdateRepositoryCategory();
            LoadSelectedOfficialCatalog();
        }
    }

    public bool IsThemesTabSelected => SelectedTabIndex == 0;
    public bool IsOverlaysTabSelected => SelectedTabIndex == 1;
    public bool IsConnectorsTabSelected => SelectedTabIndex == 2;
    public bool IsIconPacksTabSelected => SelectedTabIndex == 3;
    private bool IsRepositoriesTabSelected => SelectedTabIndex == 4;
    public bool IsRepositoryFilterVisible => !IsRepositoriesTabSelected;
    public ConnectorStoreViewModel ConnectorsViewModel { get; }
    internal IconPackStoreViewModel IconPacksViewModel { get; }
    public object IconPacks => IconPacksViewModel;
    internal StoreRepositoriesViewModel RepositoriesViewModel { get; }
    public object RepositoryBrowser => RepositoriesViewModel;

    public string SearchQuery
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                ApplyFilter();
                RepositoriesViewModel.ThemeSearch = value;
            }
        }
    } = string.Empty;

    public string StatusMessage
    {
        get
        {
            if (IsRepositoriesTabSelected || !RepositoriesViewModel.ShowOfficial)
            {
                return "";
            }
            if (IsOverlaysTabSelected)
            {
                return OverlaysViewModel.StatusMessage;
            }
            if (IsConnectorsTabSelected)
            {
                return ConnectorsViewModel.StatusMessage;
            }
            if (IsIconPacksTabSelected)
            {
                return IconPacksViewModel.StatusMessage;
            }
            return string.IsNullOrEmpty(field)
                ? string.Format(Lang.ThemeStoreThemesAvailable, Themes.Count)
                : field;
        }
        set => SetProperty(ref field, value);
    } = string.Empty;

    public bool IsLoading
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public bool IsPreviewing
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public string? PreviewingThemeName
    {
        get;
        private set => SetProperty(ref field, value);
    }

    #endregion

    #region Themes Collections & Commands

    private ThemeCardViewModel? _selectedTheme;
    public ThemeCardViewModel? SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (SetProperty(ref _selectedTheme, value) && value != null)
            {
                if (!value.IsInstalled)
                {
                    ClearPreviewHintMessages(value);
                    value.OperationMessage = Lang.ThemeStoreInstallToPreview;
                }
                else if (value.IsActive)
                {
                    ClearPreviewHintMessages();
                    if (IsPreviewing)
                    {
                        ExecuteRevertPreview();
                    }
                }
                else
                {
                    ClearPreviewHintMessages();
                    // Live preview as user navigates through installed non-active themes (IntelliJ style)
                    ExecutePreviewTheme(value);
                }
            }
        }
    }

    public ObservableCollection<ThemeCardViewModel> Themes { get; } = [];
    public ICollectionView VisibleThemes { get; }

    public DelegateCommand<ThemeCardViewModel> PreviewThemeCommand { get; }
    public DelegateCommand RevertPreviewCommand { get; }
    public DelegateCommand<ThemeCardViewModel> ApplyThemeCommand { get; }
    public DelegateCommand<ThemeCardViewModel> InstallThemeCommand { get; }
    public DelegateCommand<ThemeCardViewModel> UpdateThemeCommand { get; }
    public DelegateCommand<ThemeCardViewModel> UninstallThemeCommand { get; }
    public DelegateCommand<ThemeCardViewModel> ExportThemeCommand { get; }
    public DelegateCommand OpenThemesFolderCommand { get; }

    #endregion

    #region Overlays Child ViewModel & Delegations

    public OverlayStoreViewModel OverlaysViewModel { get; }

    public ObservableCollection<OverlayCardViewModel> Overlays => OverlaysViewModel.Overlays;
    public ICollectionView VisibleOverlays => OverlaysViewModel.VisibleOverlays;

    public DelegateCommand<OverlayCardViewModel> InstallOverlayCommand { get; }
    public DelegateCommand<OverlayCardViewModel> UpdateOverlayCommand { get; }
    public DelegateCommand<OverlayCardViewModel> UninstallOverlayCommand { get; }

    #endregion

    #region Shared Commands & Dialog Lifecycle

    public DelegateCommand RefreshCommand { get; }
    public DelegateCommand CloseCommand { get; }
    public DialogCloseListener RequestClose { get; }

    public string Title { get; private set; } = Lang.ThemeStoreTitle;

    public bool CanCloseDialog() => true;

    public void OnDialogClosed()
    {
        ConnectorsViewModel.Close();
        _connectorStoreSubscription?.Dispose();
        IconPacksViewModel.Close();
        RepositoriesViewModel.Close();
        // UI-01: Auto-revert transient preview if user closes dialog without applying
        if (IsPreviewing && _previewSnapshot != null)
        {
            Logger.Info("Reverting live theme preview on FoliConStore dialog close.");
            var snapshot = _previewSnapshot;
            ApplyTransient(() => MainWindowViewModel.RestoreThemeSnapshot(snapshot, _themeParser));
            _previewSnapshot = null;
            IsPreviewing = false;
            PreviewingThemeName = null;
            if (_selectedTheme != null)
            {
                _selectedTheme.IsPreviewing = false;
            }
            foreach (var t in Themes)
            {
                t.IsPreviewing = false;
            }
        }

        OverlaysViewModel.OnDialogClosed();
    }

    public async void OnDialogOpened(IDialogParameters parameters)
    {
        parameters.TryGetValue<string>("tab", out var tabName);
        var tabIndex = tabName?.ToLowerInvariant() switch
        {
            "overlays" => 1,
            "connectors" => 2,
            "icon-packs" => 3,
            "repositories" => 4,
            _ => 0
        };
        if (tabIndex == SelectedTabIndex)
        {
            UpdateRepositoryCategory();
        }
        else
        {
            SelectedTabIndex = tabIndex;
        }

        if (parameters.TryGetValue<string>("search", out var search))
        {
            SearchQuery = search;
            if (SelectedTabIndex == 1)
            {
                OverlaysViewModel.SearchQuery = search;
            }
        }

        OverlaysViewModel.OnDialogOpened(parameters);
        if (!IconPacksViewModel.HasLoaded)
        {
            _ = IconPacksViewModel.LoadAsync();
        }
        await LoadAllCatalogsAsync();
    }

    #endregion

    #region Catalog Loading & Merging

    public async Task LoadAllCatalogsAsync(bool forceRefresh = false)
    {
        IsLoading = true;
        try
        {
            if (forceRefresh)
            {
                _themeRepositoryService.InvalidateCache();
                _overlayRepositoryService.InvalidateCache();
            }

            // Load Themes
            await LoadThemesAsync();

            // Load Overlays with full previews, tag chips, and categories
            await OverlaysViewModel.LoadCatalogAsync(forceRefresh);
            RaisePropertyChanged(nameof(StatusMessage));
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to load store catalogs");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task LoadThemesAsync()
    {
        // 1. Immediately populate installed themes (built-in + local custom) so the store is NEVER blank
        PopulateInstalledThemes();

        // 2. Asynchronously fetch remote catalog with a 5-second timeout
        ThemeCatalog remoteCatalog;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            remoteCatalog = await _themeRepositoryService.FetchCatalogAsync(cts.Token);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to fetch remote theme catalog; keeping installed themes.");
            remoteCatalog = new ThemeCatalog();
        }

        // 3. Merge remote catalog themes & updates
        MergeRemoteThemes(remoteCatalog);
        RaisePropertyChanged(nameof(StatusMessage));
    }

    private void PopulateInstalledThemes()
    {
        Themes.Clear();
        var installedThemes = _themeStorageService.GetInstalledThemes();
        var activeId = MainWindowViewModel.ActiveThemeId;

        foreach (var local in installedThemes)
        {
            var isUpdate = _themeRepositoryService.IsUpdateAvailable(local.Id);
            var card = new ThemeCardViewModel(local, isInstalled: true, isUpdateAvailable: isUpdate)
            {
                IsActive = string.Equals(activeId, local.Id, StringComparison.OrdinalIgnoreCase)
            };
            Themes.Add(card);
        }

        VisibleThemes.Refresh();
    }

    private void MergeRemoteThemes(ThemeCatalog remoteCatalog)
    {
        if (remoteCatalog == null || remoteCatalog.Themes.Count == 0)
        {
            return;
        }

        var installedThemes = _themeStorageService.GetInstalledThemes();
        var installedDict = installedThemes.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var activeId = MainWindowViewModel.ActiveThemeId;
        var existingMap = Themes.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);

        // Process remote themes: update existing cards or insert new ones at top
        foreach (var entry in remoteCatalog.Themes)
        {
            // Resolve relative preview URLs against the catalog source so uninstalled themes show thumbnails.
            var resolvedPreview = ThemeRepositoryService.ResolveCatalogUrl(_themeRepositoryService.BaseUrl, entry.PreviewUrl);
            if (resolvedPreview != null)
            {
                entry.PreviewUrl = resolvedPreview;
            }

            var isInstalled = installedDict.TryGetValue(entry.Id, out var localManifest);
            var isUpdate = _themeRepositoryService.IsUpdateAvailable(entry.Id);

            if (existingMap.TryGetValue(entry.Id, out var existingCard))
            {
                existingCard.CatalogEntry = entry;
                existingCard.SizeBytes = entry.SizeBytes;
                existingCard.IsInstalled = isInstalled;
                existingCard.IsUpdateAvailable = isUpdate;
                existingCard.AvailableVersion = isUpdate ? _themeRepositoryService.GetAvailableVersion(entry.Id) : null;
            }
            else
            {
                var card = new ThemeCardViewModel(entry, isInstalled, isUpdate, localManifest?.Version)
                {
                    IsActive = string.Equals(activeId, entry.Id, StringComparison.OrdinalIgnoreCase)
                };
                Themes.Insert(0, card);
            }
        }

        VisibleThemes.Refresh();
    }

    #endregion

    #region Theme Operations

    private void ExecutePreviewTheme(ThemeCardViewModel? card)
    {
        if (card == null)
        {
            return;
        }
        if (!card.IsInstalled)
        {
            ClearPreviewHintMessages(card);
            card.OperationMessage = Lang.ThemeStoreInstallToPreview;
            return;
        }
        if (card.IsActive)
        {
            ClearPreviewHintMessages();
            if (IsPreviewing)
            {
                ExecuteRevertPreview();
            }
            return;
        }

        ClearPreviewHintMessages();
        ThemeManifest? manifest = card.InstalledManifest ?? _themeStorageService.GetThemeById(card.Id);
        if (manifest == null)
        {
            return;
        }

        // Capture snapshot if this is the start of a preview session
        _previewSnapshot ??= MainWindowViewModel.CaptureThemeSnapshot();

        ApplyTransient(() => MainWindowViewModel.ApplyThemeManifest(manifest, _themeParser));
        IsPreviewing = true;
        PreviewingThemeName = card.Name;

        card.IsPreviewing = true;
        foreach (var t in Themes.Where(t => !ReferenceEquals(t, card)))
        {
            t.IsPreviewing = false;
        }

        if (!ReferenceEquals(_selectedTheme, card))
        {
            _selectedTheme = card;
            RaisePropertyChanged(nameof(SelectedTheme));
        }

        Logger.Info("Live previewing theme '{Id}'", card.Id);
    }

    /// <summary>
    /// Runs a theme change without persisting it to user settings (live preview / rollback).
    /// </summary>
    private static void ApplyTransient(Action action)
    {
        var previous = MainWindowViewModel.SuppressThemePersistence;
        MainWindowViewModel.SuppressThemePersistence = true;
        try
        {
            action();
        }
        finally
        {
            MainWindowViewModel.SuppressThemePersistence = previous;
        }
    }

    private void ClearPreviewHintMessages(ThemeCardViewModel? except = null)
    {
        var previewHint = Lang.ThemeStoreInstallToPreview;
        foreach (var t in Themes.Where(t => !ReferenceEquals(t, except) && string.Equals(t.OperationMessage, previewHint, StringComparison.Ordinal)))
        {
            t.OperationMessage = string.Empty;
        }
    }

    private void ExecuteRevertPreview()
    {
        if (_previewSnapshot != null)
        {
            var snapshot = _previewSnapshot;
            ApplyTransient(() => MainWindowViewModel.RestoreThemeSnapshot(snapshot, _themeParser));
            _previewSnapshot = null;
        }
        IsPreviewing = false;
        PreviewingThemeName = null;
        if (_selectedTheme != null)
        {
            _selectedTheme.IsPreviewing = false;
        }
        foreach (var t in Themes)
        {
            t.IsPreviewing = false;
        }
    }

    private async Task ExecuteApplyThemeAsync(ThemeCardViewModel? card)
    {
        if (card == null)
        {
            return;
        }

        var manifest = card.InstalledManifest ?? _themeStorageService.GetThemeById(card.Id);
        if (manifest == null)
        {
            await ExecuteInstallThemeAsync(card);
            manifest = _themeStorageService.GetThemeById(card.Id);
        }

        if (manifest != null)
        {
            MainWindowViewModel.ApplyThemeManifest(manifest, _themeParser);

            // Confirm active choice (clear rollback snapshot)
            _previewSnapshot = null;
            IsPreviewing = false;
            PreviewingThemeName = null;

            card.IsPreviewing = false;
            card.IsActive = true;
            if (_selectedTheme != null && !ReferenceEquals(_selectedTheme, card))
            {
                _selectedTheme.IsPreviewing = false;
            }

            foreach (var t in Themes)
            {
                t.IsPreviewing = false;
                t.IsActive = string.Equals(t.Id, card.Id, StringComparison.OrdinalIgnoreCase);
            }

            PreviewThemeCommand.RaiseCanExecuteChanged();
            UninstallThemeCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task ExecuteInstallThemeAsync(ThemeCardViewModel? card)
    {
        if (card?.CatalogEntry == null)
        {
            return;
        }

        card.IsLoading = true;
        card.OperationMessage = Lang.ThemeStoreInstalling;

        var progress = new Progress<(int Percent, string Status)>(p =>
        {
            card.ProgressPercentage = p.Percent;
            card.OperationMessage = p.Status;
        });

        try
        {
            var manifest = await _themeRepositoryService.InstallThemeAsync(card.CatalogEntry, progress);
            card.InstalledManifest = manifest;
            card.IsInstalled = true;
            card.IsUpdateAvailable = false;
            card.InstalledVersion = manifest.Version;
            card.OperationMessage = Lang.ThemeStoreInstalled;
            PreviewThemeCommand.RaiseCanExecuteChanged();
            UninstallThemeCommand.RaiseCanExecuteChanged();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to install theme '{Id}'", card.Id);
            card.OperationMessage = string.Format(Lang.ThemeStoreErrorFormat, ex.Message);
        }
        finally
        {
            card.IsLoading = false;
        }
    }

    private async Task ExecuteUpdateThemeAsync(ThemeCardViewModel? card)
    {
        if (card == null)
        {
            return;
        }

        card.IsLoading = true;
        card.OperationMessage = Lang.ThemeStoreUpdating;

        var progress = new Progress<(int Percent, string Status)>(p =>
        {
            card.ProgressPercentage = p.Percent;
            card.OperationMessage = p.Status;
        });

        try
        {
            var manifest = await _themeRepositoryService.UpdateThemeAsync(card.Id, progress);
            // Replace the cached manifest so preview/apply use the new version.
            card.InstalledManifest = manifest;
            card.IsUpdateAvailable = false;
            card.InstalledVersion = manifest.Version;
            card.OperationMessage = Lang.ThemeStoreUpdated;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to update theme '{Id}'", card.Id);
            card.OperationMessage = string.Format(Lang.ThemeStoreErrorFormat, ex.Message);
        }
        finally
        {
            card.IsLoading = false;
        }
    }

    private void ExecuteUninstallTheme(ThemeCardViewModel? card)
    {
        if (card == null || !card.CanUninstall)
        {
            return;
        }

        var wasActive = card.IsActive ||
                        string.Equals(MainWindowViewModel.ActiveThemeId, card.Id, StringComparison.OrdinalIgnoreCase);
        var wasPreviewing = card.IsPreviewing;

        if (_themeStorageService.DeleteTheme(card.Id))
        {
            card.InstalledManifest = null;
            card.IsInstalled = false;
            card.IsActive = false;
            card.IsPreviewing = false;
            card.IsUpdateAvailable = false;
            card.OperationMessage = Lang.ThemeStoreUninstalled;

            if (wasPreviewing)
            {
                ExecuteRevertPreview();
            }

            if (wasActive)
            {
                _previewSnapshot = null;
                IsPreviewing = false;
                PreviewingThemeName = null;
                MainWindowViewModel.ApplyAppTheme(FoliconThemes.TheButterfly);
                foreach (var t in Themes)
                {
                    t.IsPreviewing = false;
                    t.IsActive = string.Equals(t.Id, MainWindowViewModel.ActiveThemeId, StringComparison.OrdinalIgnoreCase);
                }
            }

            if (card.CatalogEntry == null)
            {
                Themes.Remove(card);
            }
            VisibleThemes.Refresh();
            PreviewThemeCommand.RaiseCanExecuteChanged();
            UninstallThemeCommand.RaiseCanExecuteChanged();
            RaisePropertyChanged(nameof(StatusMessage));
        }
    }

    private async Task ExecuteExportThemeAsync(ThemeCardViewModel? card)
    {
        if (card == null)
        {
            return;
        }

        var saveDialog = new SaveFileDialog
        {
            Title = "Export FoliCon Theme",
            Filter = "FoliCon Theme Package (*.folicontheme)|*.folicontheme",
            FileName = $"{card.Id}.folicontheme"
        };

        if (saveDialog.ShowDialog() == true)
        {
            try
            {
                await _themeStorageService.ExportThemePackageAsync(card.Id, saveDialog.FileName);
                card.OperationMessage = Lang.ThemeStoreExported;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to export theme {Id}", card.Id);
                card.OperationMessage = Lang.ThemeStoreExportFailed;
            }
        }
    }

    private void ExecuteOpenThemesFolder()
    {
        try
        {
            var dir = _themeStorageService.ThemesDirectory;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to open themes directory");
        }
    }

    #endregion

    #region Filtering

    private void ApplyFilter()
    {
        VisibleThemes.Refresh();
    }

    private bool FilterTheme(object item)
    {
        if (item is not ThemeCardViewModel card)
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            return true;
        }

        var q = SearchQuery.Trim();
        return card.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               card.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               card.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               card.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void ExecuteClose()
    {
        RequestClose.Invoke(ButtonResult.OK);
    }

    #endregion
}
