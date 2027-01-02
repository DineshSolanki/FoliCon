#nullable enable annotations
using Windows.Networking.Connectivity;
using FoliCon.Models.Configs;
using FoliCon.Models.Localization;
using FoliCon.Models.Themes;
using FoliCon.Modules.Connectors;
using FoliCon.Modules.Convertor;
using FoliCon.Modules.Themes;
using HandyControl.Themes;
using Prism.Events;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using DropShadowEffect = System.Windows.Media.Effects.DropShadowEffect;

namespace FoliCon.ViewModels;

public sealed class MainWindowViewModel : BindableBase, IFileDragDropTarget, IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private const string PosterMode = "Poster";

    static MainWindowViewModel()
    {
        try
        {
            LightBackdropBrush.Freeze();
            DarkBackdropBrush.Freeze();
            LightHeroCardBg.Freeze();
            DarkHeroCardBg.Freeze();
            LightHeroCardBorder.Freeze();
            DarkHeroCardBorder.Freeze();
            LightHeaderGradient.Freeze();
            DarkHeaderGradient.Freeze();
            PrimaryActionBrush.Freeze();

            static void AttachThemeListener()
            {
                ThemeManager.Current.SystemThemeChanged += (_, _) =>
                {
                    if (ThemeManager.Current.UsingSystemTheme)
                    {
                        bool isDark = IsSystemThemeDark();
                        UpdateThemeBrushes(isDark, null);
                        WindowBackdropHelper.UpdateAllOpenWindows(isDark);
                    }
                };
            }

            if (Application.Current != null && !Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.Invoke(AttachThemeListener);
            }
            else
            {
                AttachThemeListener();
            }
        }
        catch
        {
            // Fail safely in headless/test environments
        }
    }

    private const string professionalMode = "Professional";

    #region Variables

    private TMDbClient _tmdbClient;
    private readonly ConnectorRegistry _posterConnectors = new();
    private PosterWorkflow? _posterWorkflow;

    private sealed record PosterWorkflow(ConnectorRegistry Connectors, string Mode, string? Provider, bool IsHierarchy);
    private bool _refreshingSearchProviderChoices;
    private CancellationTokenSource? _connectorSearchCancellation;
    private DArt _dArtObject;

    private readonly List<ImageToDownload> _imgDownloadList = [];
    private readonly List<PickedListItem> _pickedListDataTable = [];
    private bool IsObjectsInitialized { get; set; }

    public bool IsPosterWindowShown
    {
        get;
        set
        {
            IsSkipAmbiguousEnabled = !value;
            SetProperty(ref field, value);
        }
    }

    public bool IsSkipAmbiguousEnabled
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool EnableErrorReporting
    {
        get;
        set
        {
            LogManager.Configuration.SentryConfig(value);
            SetProperty(ref field, value);
        }
    }

    public bool IsSearchModeVisible
    {
        get;
        set => SetProperty(ref field, value);
    } = true;

    public ListViewData FinalListViewData
    {
        get;
        private set => SetProperty(ref field, value);
    }

    private readonly IDialogService _dialogService;
    private static IThemeStorageService? _activeThemeStorageService;
    private readonly IThemeStorageService? _themeStorageService;
    private readonly IThemeParser? _themeParser;
    public StatusBarData StatusBarProperties { get; set; }

    public ProgressBarData BusyIndicatorProperties
    {
        get;
        set => SetProperty(ref field, value);
    }

    private List<string> Fnames { get; set; } = [];

    public bool IsMakeEnabled
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool IsSkipAmbiguous
    {
        get;
        set => SetProperty(ref field, value);
    }

    private bool StopIconDownload
    {
        get;
        set => SetProperty(ref field, value);
    }

    private string IconMode
    {
        get;
        set
        {
            SetProperty(ref field, value);
            IsSearchModeVisible = value != professionalMode;
        }
    } = PosterMode;

    public string SearchMode
    {
        get;
        set
        {
            if (value != null && SetProperty(ref field, value))
            {
                RefreshFindOptions();
                RefreshSearchModes();
                RefreshSearchProviderChoices();
            }
        }
    } = MediaTypes.movie;

    private IReadOnlyList<ConnectorMode>? _searchModes;

    public IReadOnlyList<ConnectorMode> SearchModes => _searchModes ??=
    [
        new(MediaTypes.movie, Lang.Movie),
        new(MediaTypes.tv, Lang.TV),
        new(MediaTypes.game, Lang.Game),
        new(MediaTypes.mtv, Lang.Auto),
        .. _posterConnectors.CommunitySearchModes
            .OrderBy(mode => mode.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(DescribeSearchMode)
    ];

    private readonly Dictionary<string, string> _selectedFindKinds = new(StringComparer.Ordinal);
    private IReadOnlyList<ConnectorFindOption> _findOptions = [];
    private string? _selectedFindKind;

    private static CultureInfo FindCulture => LangProvider.Culture ?? CultureInfo.CurrentUICulture;

    public IReadOnlyList<FindOptionChoice> FindOptions { get; private set; } = [];

    public sealed class FindOptionChoice(string id, string displayName) : BindableBase
    {
        public string Id { get; } = id;

        public string DisplayName
        {
            get;
            internal set => SetProperty(ref field, value);
        } = displayName;

        public override string ToString() => DisplayName;
    }

    public bool ShowFindOptions => _findOptions.Count > 1;

    public string? SelectedFindKind
    {
        get => _selectedFindKind;
        set
        {
            if (value != null && _findOptions.Any(option => option.Kind == value) && SetProperty(ref _selectedFindKind, value))
            {
                _selectedFindKinds[SearchMode] = value;
                RefreshSearchModes();
                RaisePropertyChanged(nameof(SearchMode));
                RefreshSearchProviderChoices();
            }
        }
    }

    private void RefreshFindOptions()
    {
        _findOptions = _posterConnectors.GetFindOptions(SearchMode);
        var culture = FindCulture;
        FindOptions =
        [
            .. _findOptions.Select(option =>
                new FindOptionChoice(option.Kind, option.Localize(culture).DisplayName ?? option.DisplayName))
        ];
        RaisePropertyChanged(nameof(FindOptions));
        RaisePropertyChanged(nameof(ShowFindOptions));
        var selected = _selectedFindKinds.GetValueOrDefault(SearchMode);
        if (!_findOptions.Any(option => option.Kind == selected))
        {
            selected = (_findOptions.Count > 0 ? _findOptions[0].Kind : null);
        }

        _selectedFindKind = selected;
        RaisePropertyChanged(nameof(SelectedFindKind));
    }

    private void RefreshFindLabels()
    {
        var culture = FindCulture;
        for (var i = 0; i < FindOptions.Count; i++)
        {
            var option = _findOptions[i];
            FindOptions[i].DisplayName = option.Localize(culture).DisplayName ?? option.DisplayName;
        }
    }

    private ConnectorFindOption? ActiveFindOption => _findOptions.FirstOrDefault(option => option.Kind == SelectedFindKind)
        ?? (_findOptions.Count > 0 ? _findOptions[0] : null);

    private string EffectiveSearchMode => ActiveFindOption?.Kind ?? SearchMode;

    public bool IsComicHierarchy => IconMode != professionalMode && ActiveFindOption?.SeriesKind != null;

    public ICollectionView SearchProviderChoices
    {
        get;
        private set => SetProperty(ref field, value);
    } = CollectionViewSource.GetDefaultView(Array.Empty<SearchProviderChoice>());

    public bool ShowSearchProviderPicker => SearchProviderChoices.Cast<SearchProviderChoice>().Skip(2).Any() ||
        EffectiveSearchMode == IconPackConnector.Kind &&
        (_posterConnectors.HasFolderIconConnectors || PreferredSearchProviderId != null);

    public SearchProviderChoice? SelectedSearchProvider => SearchProviderChoices.CurrentItem as SearchProviderChoice;

    private void SearchProviderChoiceChanged(object? sender, EventArgs args)
    {
        if (_refreshingSearchProviderChoices || SelectedSearchProvider is not { } selected ||
            selected.Id == (PreferredSearchProviderId ?? ""))
        {
            return;
        }

        try
        {
            Services.Settings.SavePreferredSearchProvider(EffectiveSearchMode, selected.Id.Length == 0 ? null : selected.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                      System.Security.Cryptography.CryptographicException)
        {
            Logger.Warn(ex, "Could not save the search provider for {SearchMode}", SearchMode);
            MessageBox.Show(CustomMessageBox.Warning("The search provider choice could not be saved.", Lang.Configuration));
        }

        RefreshSearchProviderChoices();
    }

    private string? PreferredSearchProviderId => Services.Settings.ReadPreferredSearchProvider(EffectiveSearchMode);

    private string? ActiveSearchProviderId => _posterConnectors.GetSearchConnectorId(EffectiveSearchMode, PreferredSearchProviderId);

    public string SearchProviderName => _posterConnectors.ProviderName(ActiveSearchProviderId);

    public string SearchProviderLabelText => LangProvider.GetLang(LangKeys.ConnectorProviderLabel).Format(SearchProviderName);

    public string? FindOptionDescription => ActiveSearchProviderId is { } provider
        ? _posterConnectors.GetFindOption(EffectiveSearchMode, provider)?.Localize(FindCulture).Description
        : null;

    public bool HasFindOptionDescription => FindOptionDescription != null;

    public sealed record SearchProviderChoice(string Id, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private void RefreshSearchModes()
    {
        _searchModes = null;
        RaisePropertyChanged(nameof(SearchModes));
    }

    private ConnectorMode DescribeSearchMode(ConnectorMode mode)
    {
        var options = _posterConnectors.GetFindOptions(mode.Id);
        var defaultKind = options.Count > 0 ? options[0].Kind : mode.Id;
        var kind = mode.Id == SearchMode ? EffectiveSearchMode : defaultKind;
        var count = _posterConnectors.GetSearchProviders(kind).Count;
        return count > 1
            ? mode with { DisplayName = LangProvider.GetLang(LangKeys.ConnectorProviderCount).Format(mode.DisplayName, count) }
            : mode;
    }

    private void RefreshSearchProviderChoices()
    {
        var providers = _posterConnectors.GetSearchProviders(EffectiveSearchMode);
        var first = providers.FirstOrDefault(provider => provider.IsConfigured);
        List<SearchProviderChoice> choices =
        [

            new("", first == null ? LangProvider.GetLang(LangKeys.ConnectorAutomaticSetup) : LangProvider.GetLang(LangKeys.ConnectorAutomaticFirst).Format(first.Name)),

            .. providers.Select(provider => new SearchProviderChoice(provider.Id,
                provider.IsConfigured ? provider.Name : LangProvider.GetLang(LangKeys.ConnectorProviderNeedsKey).Format(provider.Name)))
        ];
        if (PreferredSearchProviderId is { } saved && providers.All(provider => provider.Id != saved))
        {
            choices.Add(new SearchProviderChoice(saved, LangProvider.GetLang(LangKeys.ConnectorProviderUnavailable).Format(saved)));
        }

        _refreshingSearchProviderChoices = true;
        try
        {
            var selectedId = PreferredSearchProviderId ?? "";
            if (!SearchProviderChoices.Cast<SearchProviderChoice>().SequenceEqual(choices))
            {
                SearchProviderChoices.CurrentChanged -= SearchProviderChoiceChanged;
                var view = CollectionViewSource.GetDefaultView(choices);
                view.MoveCurrentTo(choices.First(choice => choice.Id == selectedId));
                SearchProviderChoices = view;
                view.CurrentChanged += SearchProviderChoiceChanged;
            }
            else
            {
                SearchProviderChoices.MoveCurrentTo(choices.First(choice => choice.Id == selectedId));
            }

            RaisePropertyChanged(nameof(SelectedSearchProvider));
            RaisePropertyChanged(nameof(ShowSearchProviderPicker));
            RaisePropertyChanged(nameof(IsComicHierarchy));
            RaisePropertyChanged(nameof(SearchProviderName));
            RaisePropertyChanged(nameof(SearchProviderLabelText));
            RaisePropertyChanged(nameof(FindOptionDescription));
            RaisePropertyChanged(nameof(HasFindOptionDescription));
        }
        finally
        {
            _refreshingSearchProviderChoices = false;
        }
    }

    #endregion Variables

    #region GetterSetters

    public string SelectedFolder
    {
        get;
        set
        {
            SetProperty(ref field, value);
            if (value != null)
            {
                DirectoryPermissionsResult = FileUtils.CheckDirectoryPermissions(value);
            }
        }
    }

    public DirectoryPermissionsResult DirectoryPermissionsResult
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string Title
    {
        get;
        set => SetProperty(ref field, value);
    } = "FoliCon";

    public bool IsRatingVisible
    {
        get;
        set => SetProperty(ref field, value);
    } = true;

    public bool IsPosterMockupUsed
    {
        get;
        set => SetProperty(ref field, value);
    } = true;

    public bool IsBusy
    {
        get;
        set => SetProperty(ref field, value);
    }

    private Languages _appLanguage = Languages.English;
    public Languages AppLanguage
    {
        get => _appLanguage;
        set
        {
            if (SetProperty(ref _appLanguage, value))
            {
                SetCultureInfo();
                SyncSelectedLanguageOption();
            }
        }
    }

    public ObservableCollection<LanguageOption> AvailableLanguages { get; } = [];

    private LanguageOption? _selectedLanguageOption;
    public LanguageOption? SelectedLanguageOption
    {
        get => _selectedLanguageOption;
        set
        {
            if (SetProperty(ref _selectedLanguageOption, value) && value != null && AppLanguage != value.Language)
            {
                AppLanguage = value.Language;
            }
        }
    }

    public void SyncSelectedLanguageOption()
    {
        var match = AvailableLanguages.FirstOrDefault(l => l.Language == AppLanguage)
                    ?? LanguageOption.All.FirstOrDefault(l => l.Language == AppLanguage);
        if (match != null && _selectedLanguageOption?.Language != match.Language)
        {
            _selectedLanguageOption = match;
            RaisePropertyChanged(nameof(SelectedLanguageOption));
        }
    }

    private void InitializeLanguages()
    {
        AvailableLanguages.Clear();
        foreach (var lang in LanguageOption.All)
        {
            AvailableLanguages.Add(lang);
        }
        SyncSelectedLanguageOption();
    }

    public ObservableCollection<ThemeOption> AvailableThemes { get; } = [];

    public bool IsPreviewingTheme { get; set; }

    private ThemeOption? _selectedThemeOption;
    public ThemeOption? SelectedThemeOption
    {
        get => _selectedThemeOption;
        set
        {
            if (SetProperty(ref _selectedThemeOption, value) && value != null)
            {
                ApplyThemeOption(value, isPreview: IsPreviewingTheme);
            }
        }
    }

    private string _customThemeId = string.Empty;
    public string CustomThemeId
    {
        get => _customThemeId;
        set => SetProperty(ref _customThemeId, value);
    }

    private bool _isSynchronizingTheme;

    private FoliconThemes _theme = FoliconThemes.System;
    public FoliconThemes Theme
    {
        get => _theme;
        set
        {
            if (SetProperty(ref _theme, value) && !_isSynchronizingTheme)
            {
                ApplyAppTheme(value);
            }
        }
    }

    public bool IncludeAlreadyProcessed
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool ProcessSelectedFolder
    {
        get;
        set => SetProperty(ref field, value);
    }

    #endregion GetterSetters

    #region DelegateCommands

    #region MenuItem Commands

    #region SettingMenu

    public DelegateCommand SetupWizardCommand { get; set; }
    public DelegateCommand ConnectorCredentialsCommand { get; private set; }
    public bool HasConnectorCredentials => _posterConnectors.GetCredentialOptions().Count > 0;
    public DelegateCommand PosterIconConfigCommand { get; set; }
    public DelegateCommand SubfolderProcessingConfigCommand { get; set; }

    #endregion SettingMenu

    public DelegateCommand RestartExCommand { get; } = new(delegate
    {
        if (MessageBox.Show(CustomMessageBox.Ask(Lang.RestartExplorerConfirmation,
                Lang.ConfirmExplorerRestart)) != MessageBoxResult.Yes)
        {
            return;
        }

        Task.Run(async () => await RefreshAndRestart());

    });

    private static async Task RefreshAndRestart()
    {
        await ProcessUtils.RefreshIconCacheAsync();
        ProcessUtils.RestartExplorer();
    }

    public DelegateCommand CustomIconsCommand { get; private set; }
    public DelegateCommand DeleteIconsCommand { get; private set; }
    public DelegateCommand DeleteMediaInfoCommand { get; private set; }

    public DelegateCommand<string> ExploreIntegrationCommand { get; private set; }

    public DelegateCommand AboutCommand { get; private set; }
    public DelegateCommand ShowPreviewer { get; private set; }
    public DelegateCommand StoreCommand { get; private set; }
    public DelegateCommand OverlayStoreCommand { get; private set; }
    public DelegateCommand OverlayDesignerCommand { get; private set; }
    public DelegateCommand UpdateCommand { get; } = new(async void () =>
    {
        try
        {
            await FileUtils.CheckForUpdate();
        }
        catch (Exception e)
        {
            Logger.ForErrorEvent().Message("UpdateCommand: Exception Occurred. message: {Message}", e.Message)
                .Exception(e).Log();
            MessageBox.Show(CustomMessageBox.Error(e.Message, Lang.ExceptionOccurred));
        }
    });

    #endregion MenuItem Commands

    public DelegateCommand LoadCommand { get; private set; }
    public DelegateCommand SearchAndMakeCommand { get; private set; }
    public DelegateCommand<object> IconModeChangedCommand { get; private set; }
    public DelegateCommand ListViewDoubleClickCommand { get; private set; }
    public DelegateCommand SelectedFolderDClickCommand { get; private set; }
    public DelegateCommand DownloadCancelCommand { get; private set; }
    public DelegateCommand<ListItem> RemoveListItemCommand { get; private set; }
    public DelegateCommand<string> CopyFolderCommand { get; private set; }
    public DelegateCommand ClearListCommand { get; private set; }
    public DelegateCommand<object> OpenFolderInExplorerCommand { get; private set; }

    #endregion DelegateCommands

    public MainWindowViewModel(
        IDialogService dialogService,
        IThemeStorageService? themeStorageService = null,
        IThemeParser? themeParser = null,
        IEventAggregator? events = null)
    {
        _dialogService = dialogService;
        _themeStorageService = themeStorageService;
        SetActiveThemeStorageService(themeStorageService);
        _themeParser = themeParser;

        ActiveThemeChanged += OnActiveThemeChanged;

        Logger.Info("Application Started, Initializing MainWindowViewModel.");
        try
        {
            ProcessUtils.CheckWebView2();
            TrackProperties();
            InitializeLanguages();
            RefreshAvailableThemes();
            ApplyInitialTheme();
            SetCultureInfo();
            InitializeDelegates();
            _posterConnectors.LoadLocalDefinitions();
            events?.GetEvent<ConnectorStoreChangedEvent>().Subscribe(RefreshInstalledConnector);
            RefreshSearchModes();
            RaisePropertyChanged(nameof(HasConnectorCredentials));
            RefreshSearchProviderChoices();
            InitializeProperties();
            InitializeNetworkMonitoring();
            ProcessCommandLineArgs();
        }
        catch (Exception ex)
        {
            Logger.Fatal(ex, "Fatal error during MainWindowViewModel initialization");
        }
    }

    private void RefreshInstalledConnector(string id)
    {
        _posterConnectors.LoadInstalledDefinitions(ConnectorStore.ForCurrentUser(), id);
        RefreshFindOptions();
        if (!_posterConnectors.KnowsSearchMode(EffectiveSearchMode))
        {
            SearchMode = MediaTypes.movie;
        }

        RefreshSearchModes();
        RaisePropertyChanged(nameof(SearchMode));
        RefreshSearchProviderChoices();
        RaisePropertyChanged(nameof(HasConnectorCredentials));
    }

    private void ApplyInitialTheme()
    {
        if (!string.IsNullOrEmpty(CustomThemeId))
        {
            var manifest = _themeStorageService?.GetThemeById(CustomThemeId);
            if (manifest != null)
            {
                ApplyThemeManifest(manifest, _themeParser ?? new HybridThemeParser());
                SyncSelectedThemeOptionWithActive(CustomThemeId);
                return;
            }
        }
        ApplyAppTheme(Theme);
        SyncSelectedThemeOptionWithActive();
    }

    private DispatcherTimer? _networkCheckTimer;
    private int _isCheckingNetwork;

    private void InitializeNetworkMonitoring()
    {
        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to register .NET NetworkChange handlers.");
        }

        try
        {
            NetworkInformation.NetworkStatusChanged += OnWinRtNetworkStatusChanged;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to register WinRT NetworkStatusChanged handler.");
        }

        _networkCheckTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _networkCheckTimer.Tick += async (_, _) => await UpdateNetworkStatusAsync();
        _networkCheckTimer.Start();
    }

    private void OnWinRtNetworkStatusChanged(object sender)
    {
        Logger.Trace("WinRT network status changed (senderPresent={Present})", sender != null);
        _ = UpdateNetworkStatusAsync();
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        _ = UpdateNetworkStatusAsync();
    }

    private async Task UpdateNetworkStatusAsync()
    {
        if (Interlocked.CompareExchange(ref _isCheckingNetwork, 1, 0) != 0)
        {
            return;
        }

        try
        {
            bool isAvailable = await Task.Run(NetworkUtils.IsNetworkAvailable, CancellationToken.None);
            var iconPath = isAvailable ? @"\Resources\icons\Strong-WiFi.png" : @"\Resources\icons\No-WiFi.png";

            if (StatusBarProperties != null && StatusBarProperties.NetIcon != iconPath)
            {
                Logger.Info("Network connectivity changed. Online: {IsAvailable}", isAvailable);
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        StatusBarProperties.NetIcon = iconPath;
                    });
                }
                else
                {
                    StatusBarProperties.NetIcon = iconPath;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Error while updating network status indicator.");
        }
        finally
        {
            Interlocked.Exchange(ref _isCheckingNetwork, 0);
        }
    }

    private void LoadMethod()
    {
        var folderBrowserDialog = DialogUtils.NewFolderBrowserDialog(Lang.SelectFolder);
        if (!SelectedFolder.IsNullOrEmpty())
        {
            folderBrowserDialog.SelectedPath = SelectedFolder;
            Logger.Debug("LoadMethod:Already Selected Folder: {SelectedFolder}", SelectedFolder);
        }
        var dialogResult = folderBrowserDialog.ShowDialog();
        if (dialogResult != null && (bool)!dialogResult)
        {
            return;
        }

        SelectedFolder = folderBrowserDialog.SelectedPath;
        Logger.Debug("LoadMethod:Selected Folder: {SelectedFolder}", SelectedFolder);
        StatusBarProperties.ResetData();
        IsMakeEnabled = true;
    }

    #region SearchAndMake

    private async void SearchAndMakeMethod()
    {
        Logger.Debug("SearchAndMakeMethod Called.");
        if (IsBusy || _posterWorkflow != null)
        {
            Logger.Debug("SearchAndMakeMethod: Already busy, ignoring.");
            return;
        }

        try
        {
            if (!ValidateFolder())
            {
                return;
            }

            var useIconPacks = IconMode == PosterMode && EffectiveSearchMode == IconPackConnector.Kind;
            if (!await PrepareSearchModeAsync(useIconPacks))
            {
                return;
            }

            if (!useIconPacks)
            {
                await InitializeClientIfRequired();
            }

            PrepareForSearchOperations();

            StopIconDownload = false;
            IsBusy = true;
            BusyIndicatorProperties.Title = Lang.Searching;
            BusyIndicatorProperties.Text = Lang.Searching;
            BusyIndicatorProperties.Value = 0;
            StatusBarProperties.AppStatus = Lang.Searching;
            StatusBarProperties.AppStatusAdditional = "";

            if (IconMode == PosterMode)
            {
                _posterWorkflow = new PosterWorkflow(_posterConnectors.CaptureWorkflow(), EffectiveSearchMode,
                    PreferredSearchProviderId, IsComicHierarchy);
                await ProcessPosterModeAsync();
            }
            else
            {
                ProcessProfessionalMode(SelectedFolder);
            }

            if (StopIconDownload)
            {
                Logger.Debug("Search cancelled by user; proceeding to download and make icons. Total Icons: {ImgTotalIcons}",
                    _imgDownloadList.Count);
            }
            else
            {
                Logger.Debug("Search completed. Total Icons: {ImgTotalIcons}",
                    _imgDownloadList.Count);
            }

            await DownloadIconsOrEnableMake();
        }
        catch (Exception e)
        {
            HandleException(e);
        }
        finally
        {
            _posterWorkflow = null;
        }
    }

    private async Task<bool> PrepareSearchModeAsync(bool useIconPacks)
    {
        if (!useIconPacks)
        {
            return ValidateNetwork() && IsServiceAvailableForCurrentMode();
        }

        if (!_posterConnectors.IsCommunity(PreferredSearchProviderId))
        {
            using var refresh = new CancellationTokenSource();
            _connectorSearchCancellation = refresh;
            IsBusy = true;
            try
            {
                await _posterConnectors.LoadIconPacksAsync(IconPackStore.ForCurrentUser(), refresh.Token,
                    Services.Settings.ReadStoreRepositories());
                refresh.Token.ThrowIfCancellationRequested();
                RefreshSearchModes();
                RefreshSearchProviderChoices();
            }
            catch (OperationCanceledException) when (refresh.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                _connectorSearchCancellation = null;
                IsBusy = false;
            }
        }

        return IsServiceAvailableForCurrentMode();
    }

    /// <summary>
    /// Checks whether the required API service is configured for the current search mode.
    /// Shows a warning if the service is not available and returns false.
    /// </summary>
    private bool IsServiceAvailableForCurrentMode()
    {
        if (IconMode == "Professional")
        {
            if (_dArtObject != null)
            {
                return true;
            }
            Logger.Warn("DeviantArt not configured. Professional mode unavailable.");
            MessageBox.Show(CustomMessageBox.Warning(
                Lang.ServiceNotConfigured.Format("DeviantArt"),
                Lang.Configuration));
            return false;
        }

        var preferred = PreferredSearchProviderId;
        if (_posterConnectors.IsSelectedIconPackUnavailable(EffectiveSearchMode, preferred))
        {
            MessageBox.Show(CustomMessageBox.Warning(
                LangProvider.GetLang(LangKeys.ConnectorProviderUnavailable).Format(_posterConnectors.ProviderName(preferred)),
                Lang.Configuration));
            return false;
        }
        if (_posterConnectors.IsConfigured(EffectiveSearchMode, preferred))
        {
            return true;
        }

        var connectorId = _posterConnectors.GetSearchConnectorId(EffectiveSearchMode, preferred);
        if (_posterConnectors.GetCredentialOptions().Any(option => option.Scope.Id == connectorId))
        {
            ShowConnectorCredentials(connectorId);
            return _posterConnectors.IsConfigured(EffectiveSearchMode, preferred);
        }

        var provider = _posterConnectors.ProviderName(connectorId ?? preferred) ?? SearchMode;
        Logger.Warn("Connector {Connector} is not configured", provider);
        MessageBox.Show(CustomMessageBox.Warning(Lang.ServiceNotConfigured.Format(provider), Lang.Configuration));
        return false;
    }
    private void ShowConnectorCredentials(string? connectorId = null)
    {
        var options = _posterConnectors.GetCredentialOptions();
        if (options.Count == 0)
        {
            return;
        }

        var dialog = new ConnectorCredentialsWindow(options, connectorId ?? "");
        if (Application.Current?.MainWindow is { IsLoaded: true } owner)
        {
            dialog.Owner = owner;
        }

        dialog.ShowDialog();
        RefreshSearchProviderChoices();
    }

    private bool ValidateFolder()
    {
        if (Directory.Exists(SelectedFolder))
        {
            if (IsComicHierarchy)
            {
                var publisher = new DirectoryInfo(SelectedFolder);
                if (publisher.Parent != null && !IsLinkedDirectory(publisher))
                {
                    return true;
                }

                MessageBox.Show(CustomMessageBox.Warning("Select an existing publisher folder.", Lang.InvalidPath));
                return false;
            }

            Fnames = FileUtils.GetFolderNames(SelectedFolder, IncludeAlreadyProcessed);
            var isProcessSelectedFolderEffective = ProcessSelectedFolder
                && (IncludeAlreadyProcessed || !FileUtils.FileExists(Path.Combine(SelectedFolder, $"{IconUtils.GetImageName()}.ico")));
            if (Fnames.Count != 0 || Services.Settings.SubfolderProcessingEnabled || isProcessSelectedFolderEffective)
            {
                return true;
            }

            Logger.Warn("SearchAndMakeMethod: Folder is empty: {SelectedFolder}", SelectedFolder);
            MessageBox.Show(CustomMessageBox.Warning(Lang.IconsAlready,
                Lang.FolderError));
            return false;
        }

        Logger.Error("Folder does not exist: {SelectedFolder}", SelectedFolder);
        MessageBox.Show(CustomMessageBox.Error(Lang.FolderDoesNotExist,
            Lang.InvalidPath));
        return false;
    }

    private static bool ValidateNetwork()
    {
        if (NetworkUtils.IsNetworkAvailable())
        {
            return true;
        }

        MessageBox.Show(CustomMessageBox.Error(Lang.NoInternet,
            Lang.NetworkError));
        return false;

    }

    private async Task InitializeClientIfRequired()
    {
        if (!IsObjectsInitialized)
        {
            Logger.Warn("SearchAndMakeMethod: Client Objects not initialized, Initializing now.");
            await InitializeClientObjects();
            IsObjectsInitialized = true;
            Logger.Info("SearchAndMakeMethod: Client Objects Initialized.");
        }
    }

    private void PrepareForSearchOperations()
    {
        StatusBarProperties.ResetData();
        FinalListViewData.Data.Clear();
        PrepareForSearch();
    }

    private async Task DownloadIconsOrEnableMake()
    {
        StatusBarProperties.TotalIcons = BusyIndicatorProperties.Max =
            StatusBarProperties.ProgressBarData.Max = _imgDownloadList.Count;
        BusyIndicatorProperties.Text =
            Lang.DownloadingIconWithCount.Format(1, _imgDownloadList.Count);

        if (_imgDownloadList.Count > 0)
        {
            await StartDownloadingAsync();
        }
        else
        {
            IsBusy = false;
            IsMakeEnabled = true;
            StatusBarProperties.AppStatus = Lang.Idle;
            StatusBarProperties.AppStatusAdditional = "";
            StatusBarProperties.ProgressBarData.Value = 0;
        }
    }

    private void HandleException(Exception e)
    {
        Logger.ForErrorEvent().Message("SearchAndMakeMethod: Exception Occurred. message: {Message}", e.Message)
            .Exception(e).Log();
        MessageBox.Show(CustomMessageBox.Error(e.Message, Lang.ExceptionOccurred));
        StatusBarProperties.ResetData();
        IsMakeEnabled = true;
        IsBusy = false;
    }

    #endregion
    private async Task ProcessPosterModeAsync()
    {
        Logger.Debug("Entered ProcessPosterModeAsync method");
        IsMakeEnabled = false;
        using var search = new CancellationTokenSource();
        _connectorSearchCancellation = search;
        try
        {
            if (_posterWorkflow.IsHierarchy)
            {
                await ProcessComicHierarchyAsync(new DirectoryInfo(SelectedFolder), search.Token);
            }
            else
            {
                await ProcessPosterFolderAsync(SelectedFolder);
            }
        }
        catch (OperationCanceledException ex) when (search.IsCancellationRequested)
        {
            Logger.Debug(ex, "Connector search cancelled by user.");
        }
        finally
        {
            _connectorSearchCancellation = null;
        }
    }

    private static bool IsLinkedDirectory(DirectoryInfo folder) =>
        (folder.Attributes & FileAttributes.ReparsePoint) != 0;

    private bool NeedsComicArtwork(DirectoryInfo folder) => IncludeAlreadyProcessed ||
        !FileUtils.FileExists(Path.Combine(folder.FullName, $"{IconUtils.GetImageName()}.ico"));

    private async Task ProcessComicHierarchyAsync(DirectoryInfo publisher, CancellationToken token)
    {
        var workflow = _posterWorkflow;
        var publisherKind = workflow.Mode;
        var needsPublisherArtwork = NeedsComicArtwork(publisher);
        var series = publisher.EnumerateDirectories()
            .Where(folder => !IsLinkedDirectory(folder) && NeedsComicArtwork(folder)).ToArray();
        if (!needsPublisherArtwork && series.Length == 0)
        {
            MessageBox.Show(CustomMessageBox.Info(Lang.IconsAlready, Lang.FolderError));
            return;
        }

        var preferred = workflow.Provider;
        StatusBarProperties.TotalFolders = 1;
        var (_, publisherReference) = await PickComicFolderArtworkAsync(publisher, publisherKind, preferred, null, (item, rating) =>
        {
            if (needsPublisherArtwork)
            {
                QueuePoster(item.ConnectorMedia, item.SelectedArtworkUrl, item.Poster, publisher.FullName, rating);
                AddToFinalList(publisher.Name);
            }
        }, token);
        if (publisherReference == null ||
            workflow.Connectors.GetFindOption(publisherKind, publisherReference.ConnectorId) is not { SeriesKind: { } seriesKind } option)
        {
            return;
        }

        var seriesFolders = series.Where(folder => !workflow.Connectors.MatchesExcludedTitle(
            publisherReference.ConnectorId, option, folder.Name)).ToArray();
        StatusBarProperties.TotalFolders += seriesFolders.Length;
        foreach (var folder in seriesFolders)
        {
            token.ThrowIfCancellationRequested();
            var (skipAll, _) = await PickComicFolderArtworkAsync(folder, seriesKind,
                publisherReference.ConnectorId, publisherReference.ItemId, (item, rating) =>
                {
                    QueuePoster(item.ConnectorMedia, item.SelectedArtworkUrl, item.Poster, folder.FullName, rating);
                    AddToFinalList(folder.Name);
                }, token);
            if (skipAll)
            {
                break;
            }
        }
    }

    private async Task<(bool SkipAll, MediaReference? Selection)> PickComicFolderArtworkAsync(DirectoryInfo folder, string kind, string? provider,
        string? publisherId, Action<ListItem, string> onPick, CancellationToken token)
    {
        StatusBarProperties.AppStatus = Lang.Searching;
        StatusBarProperties.AppStatusAdditional = folder.Name;
        var connectors = _posterWorkflow.Connectors;
        var saved = ConnectorFolderMetadata.Read(folder.FullName).Reference;
        var response = saved != null && saved.Kind == kind && (provider == null || provider == saved.ConnectorId) &&
            (publisherId != null || connectors.GetFindOption(kind, saved.ConnectorId)?.SeriesKind != null)
            ? (await connectors.LookupAsync(saved, token)).RestrictToPublisher(publisherId)
            : ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty);
        if (response.Status == ConnectorSearchStatus.Empty)
        {
            var title = new ParsedTitle(folder.Name, IdType.None, "", 0);
            response = publisherId == null
                ? await connectors.SearchAsync(kind, title, provider, token)
                : (await connectors.SearchOperationAsync(kind, title, provider, token)).RestrictToPublisher(publisherId);
        }

        token.ThrowIfCancellationRequested();
        MediaReference? selection = null;
        var (_, skipAll) = await ShowSearchResultDialog(new SearchResultDialogParams
        {
            SearchMode = kind,
            SearchProviderId = provider,
            PublisherId = publisherId,
            IsHierarchySearch = true,
            Query = folder.Name,
            FolderPath = folder.FullName,
            SearchResult = response,
            Connectors = connectors,
            PickPoster = (item, rating) =>
            {
                onPick(item, rating);
                selection = item.ConnectorMedia.Reference;
            }
        });
        StatusBarProperties.ProcessedFolder++;
        return (skipAll, selection);
    }

    private async Task ProcessPosterFolderAsync(string rootFolderPath)
    {
        var folderQueue = new Queue<(string path, int depth)>();
        folderQueue.Enqueue((rootFolderPath, 0));
        var maxDepth = Services.Settings.SubfolderDepthLimit;
        var isRootProcessed = false;

        while (folderQueue.Count > 0)
        {
            if (StopIconDownload)
            {
                Logger.Debug("Search cancelled by user.");
                break;
            }

            var (folderPath, depth) = folderQueue.Dequeue();
            var subfolderNames = FileUtils.GetFolderNames(folderPath, IncludeAlreadyProcessed);

            var (skipAll, processed) = await TryProcessSelectedFolder(rootFolderPath, folderPath, isRootProcessed);
            isRootProcessed |= processed;
            if (skipAll)
            {
                break;
            }

            if (subfolderNames.Count == 0)
            {
                continue;
            }

            StatusBarProperties.TotalFolders += subfolderNames.Count;
            skipAll = await ProcessFolderItems(folderPath, subfolderNames);
            if (skipAll)
            {
                break;
            }

            if (Services.Settings.SubfolderProcessingEnabled && (maxDepth == 0 || depth + 1 < maxDepth))
            {
                ProcessSubfolders(folderPath, folderQueue, depth + 1);
            }
        }
    }

    private async Task<(bool skipAll, bool rootProcessed)> TryProcessSelectedFolder(string rootFolderPath, string folderPath, bool isRootProcessed)
    {
        if (isRootProcessed || !ProcessSelectedFolder || folderPath != rootFolderPath)
        {
            return (false, false);
        }
        if (!IncludeAlreadyProcessed && FileUtils.FileExists(Path.Combine(folderPath, $"{IconUtils.GetImageName()}.ico")))
        {
            return (false, true);
        }

        var folderName = Path.GetFileName(folderPath);
        var parentPath = Path.GetDirectoryName(folderPath);
        if (string.IsNullOrEmpty(folderName) || string.IsNullOrEmpty(parentPath))
        {
            return (false, true);
        }

        StatusBarProperties.TotalFolders++;
        var skipAll = await ProcessItemAsync(parentPath, folderName);
        return (skipAll, true);
    }

    private async Task<bool> ProcessFolderItems(string folderPath, List<string> subfolderNames)
    {
        foreach (var itemTitle in subfolderNames)
        {
            if (StopIconDownload)
            {
                return true;
            }

            if (await ProcessItemAsync(folderPath, itemTitle))
            {
                return true;
            }
        }
        return false;
    }

    private async Task<bool> ProcessItemAsync(string folderPath, string itemTitle)
    {
        var fullFolderPath = Path.Combine(folderPath, itemTitle);
        Logger.Debug("Processing Folder: {FullFolderPath}", fullFolderPath);

        BusyIndicatorProperties.Text = $"{StatusBarProperties.ProcessedFolder + 1}/{StatusBarProperties.TotalFolders}: {itemTitle}";
        BusyIndicatorProperties.Value = StatusBarProperties.ProcessedFolder;
        BusyIndicatorProperties.Max = StatusBarProperties.TotalFolders;

        var (response, parsedTitle, savedSelection) = await PerformPreprocessing(itemTitle, fullFolderPath);
        Logger.Info("Poster search returned {Status} with {Count} results", response.Status, response.TotalCount);
        var (dialogResult, skipAll) = await ProcessResultsAsync(itemTitle, response, fullFolderPath,
            parsedTitle.Title, savedSelection);
        if (dialogResult)
        {
            AddToFinalList(itemTitle);
        }

        StatusBarProperties.ProcessedFolder++;
        return skipAll;
    }

    private async Task<(bool dialogResult, bool skipAll)> ProcessResultsAsync(string itemTitle,
        ConnectorSearchResult response, string fullFolderPath, string parsedTitle, bool savedSelection)
    {
        var iconPackMode = _posterWorkflow.Mode == IconPackConnector.Kind;
        if (!IsPosterWindowShown && iconPackMode && !savedSelection)
        {
            var key = IconPackConnector.Normalize(itemTitle);
            var exact = response.Items.Where(item => IconPackConnector.IsExact(item, key)).Take(2).ToArray();
            if (exact.Length == 1 && response.NextPage == null)
            {
                return (await ProcessSingleResultCaseAsync(itemTitle, exact[0], fullFolderPath), false);
            }
        }
        else if (response.TotalCount == 1 && response.NextPage == null && !IsPosterWindowShown)
        {
            return (await ProcessSingleResultCaseAsync(itemTitle, response.Items[0], fullFolderPath), false);
        }

        if (!IsPosterWindowShown && IsSkipAmbiguous)
        {
            return (false, false);
        }

        if (!iconPackMode && response.TotalCount == 0 && response.NextPage == null)
        {
            MessageBox.Show(CustomMessageBox.Info(PosterSearchStatusMessage.Get(response, itemTitle, _posterWorkflow.Connectors),
                Lang.NoResultFound));
        }

        return await ShowSearchResultDialog(parsedTitle, fullFolderPath, response, !savedSelection);
    }

    private void AddToFinalList(string itemTitle)
    {
        Logger.Debug("Adding to final list for {ItemTitle}", itemTitle);
        if (_pickedListDataTable is not null && _pickedListDataTable.Count != 0)
        {
            FinalListViewData.Data.Add(_pickedListDataTable[^1]);
        }
    }

    private static void ProcessSubfolders(string folderPath, Queue<(string path, int depth)> folderQueue, int depth)
    {
        Logger.Trace("Subfolder Processing Enabled, Processing Subfolders.");
        var folders = FileUtils.GetAllSubFolders(folderPath, Services.Settings.Patterns);
        foreach (var folder in folders)
        {
            folderQueue.Enqueue((folder, depth));
        }
    }

    private async Task<(ConnectorSearchResult Response, ParsedTitle Title, bool SavedSelection)> PerformPreprocessing(
        string itemTitle, string fullFolderPath)
    {
        StatusBarProperties.AppStatus = Lang.Searching;
        StatusBarProperties.AppStatusAdditional = itemTitle;
        var workflow = _posterWorkflow;
        var (connectors, mode, preferred, _) = workflow;
        var title = mode == IconPackConnector.Kind || connectors.IsCommunity(connectors.GetSearchConnectorId(mode, preferred))
            ? new ParsedTitle(itemTitle.Trim(), IdType.None, "", 0)
            : TitleCleaner.CleanAndParse(itemTitle, mode);
        var token = _connectorSearchCancellation?.Token ?? CancellationToken.None;
        var saved = ConnectorFolderMetadata.Read(fullFolderPath);
        var savedPack = saved.Reference?.Kind == IconPackConnector.Kind;
        if (!saved.Exists || (mode == IconPackConnector.Kind) != savedPack ||
            preferred != null && preferred != saved.Reference?.ConnectorId)
        {
            return (await connectors.SearchAsync(mode, title, preferred, token), title, false);
        }

        var result = saved.Reference == null
            ? ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Unavailable)
            : await connectors.LookupAsync(saved.Reference, token);
        if (mode == IconPackConnector.Kind && result.Status != ConnectorSearchStatus.Found)
        {
            return (await connectors.SearchAsync(mode, title, preferred, token), title, false);
        }
        return (result, title, true);
    }

    private async Task<bool> ProcessSingleResultCaseAsync(string itemTitle, ConnectorMedia result, string fullFolderPath)
    {
        var preview = result.Poster?.ThumbnailUrl;
        if (string.IsNullOrEmpty(preview) && result.Poster?.PreviewSourceUrl is { } source)
        {
            try
            {
                preview = await _posterWorkflow.Connectors.PreviewPosterAsync(result.Reference.ConnectorId, source,
                    _connectorSearchCancellation?.Token ?? CancellationToken.None);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                          or UnauthorizedAccessException or FormatException or NotSupportedException)
            {
                Logger.Debug(ex, "Could not load the selected poster thumbnail for {Title}", result.Title);
            }
        }

        try
        {
            QueuePoster(result, null, preview, fullFolderPath, "");
            return true;
        }
        catch (InvalidDataException ex)
        {
            Logger.Warn(ex, "No usable poster for {Title}", itemTitle);
            MessageBox.Show(CustomMessageBox.Warning(Lang.NoPosterFound, itemTitle));
            return false;
        }
    }

    private void QueuePoster(ConnectorMedia result, string selectedPoster, string selectedPreview, string folder, string rating)
    {
        var poster = selectedPoster ?? result.Poster?.FullUrl;
        if (!Uri.TryCreate(poster, UriKind.Absolute, out var posterUri))
        {
            throw new InvalidDataException("NoPoster");
        }

        var year = result.Year?.ToString(CultureInfo.InvariantCulture) ?? "";
        if (string.IsNullOrWhiteSpace(rating))
        {
            rating = result.Rating?.ToString(CultureInfo.CurrentCulture) ?? "";
        }

        var connectorId = result.Reference.ConnectorId;
        var managedArtwork = _posterWorkflow.Connectors.IsCommunity(connectorId) ||
            _posterWorkflow.Connectors.IsIconPack(connectorId);
        var displayPoster = managedArtwork ? selectedPreview ?? result.Poster?.ThumbnailUrl : poster;
        FileUtils.AddToPickedListDataTable(_pickedListDataTable, displayPoster, result.Title, rating, folder,
            Path.GetFileName(folder), year);
        _pickedListDataTable[^1].MediaReference = result.Reference;
        _imgDownloadList.Add(new ImageToDownload
        {
            LocalPath = Path.Combine(folder, $"{IconUtils.GetImageName()}.png"),
            RemotePath = posterUri,
            ArtworkConnectorId = managedArtwork ? connectorId : null
        });
    }

    private Task<(bool dialogResult, bool skipAll)> ShowSearchResultDialog(
        string parsedTitle, string fullFolderPath, ConnectorSearchResult response, bool allowAutomaticRetry)
    {
        return ShowSearchResultDialog(new SearchResultDialogParams
        {
            SearchMode = _posterWorkflow.Mode,
            SearchProviderId = _posterWorkflow.Provider,
            Query = parsedTitle,
            FolderPath = fullFolderPath,
            SearchResult = response,
            AllowAutomaticRetry = allowAutomaticRetry,
            Connectors = _posterWorkflow.Connectors,
            PickPoster = (item, rating) => QueuePoster(item.ConnectorMedia,
                item.SelectedArtworkUrl, item.Poster, fullFolderPath, rating)
        });
    }

    private Task<(bool dialogResult, bool skipAll)> ShowSearchResultDialog(SearchResultDialogParams dialogParams)
    {
        var taskCompletionSource = new TaskCompletionSource<(bool dialogResult, bool skipAll)>();
        dialogParams.CallBack = dialog =>
        {
            dialog.Parameters.TryGetValue<bool>("skipAll", out var skipAll);
            taskCompletionSource.SetResult((dialog.Result == ButtonResult.OK, skipAll));
        };
        _dialogService.ShowSearchResult(dialogParams);
        return taskCompletionSource.Task;
    }

    private void ProcessProfessionalMode(string initialFolderPath)
    {
        Logger.Debug("Entered ProcessProfessionalMode method");
        var foldersQueue = new Queue<(string path, int depth)>();
        foldersQueue.Enqueue((initialFolderPath, 0));
        var maxDepth = Services.Settings.SubfolderDepthLimit;
        var isRootProcessed = false;

        while (foldersQueue.Count > 0)
        {
            if (StopIconDownload)
            {
                Logger.Debug("Professional search cancelled by user.");
                break;
            }

            var (folderPath, depth) = foldersQueue.Dequeue();
            Logger.Trace($"Processing Folder: {folderPath}");
            var subfolderNames = FileUtils.GetFolderNames(folderPath, IncludeAlreadyProcessed);

            TryIncludeSelectedFolder(subfolderNames, initialFolderPath, folderPath, ref isRootProcessed);

            if (subfolderNames.Count == 0)
            {
                continue;
            }

            ProcessProfessionalFolder(folderPath, subfolderNames);
            EnqueueSubfoldersIfEnabled(folderPath, depth, maxDepth, foldersQueue);
        }
    }

    private void TryIncludeSelectedFolder(List<string> subfolderNames, string initialFolderPath, string folderPath, ref bool isRootProcessed)
    {
        if (isRootProcessed || !ProcessSelectedFolder || folderPath != initialFolderPath)
        {
            return;
        }
        if (!IncludeAlreadyProcessed && FileUtils.FileExists(Path.Combine(folderPath, $"{IconUtils.GetImageName()}.ico")))
        {
            isRootProcessed = true;
            return;
        }
        isRootProcessed = true;
        var folderName = Path.GetFileName(folderPath);
        if (!string.IsNullOrEmpty(folderName))
        {
            subfolderNames.Add(folderName);
        }
    }

    private void ProcessProfessionalFolder(string folderPath, List<string> subfolderNames)
    {
        StatusBarProperties.TotalFolders += subfolderNames.Count;
        StatusBarProperties.AppStatus = Lang.Searching;
        _dialogService.ShowProSearchResult(folderPath, subfolderNames, _pickedListDataTable, _imgDownloadList,
            _dArtObject, _ => { });
        Logger.Debug("ProcessProfessionalMode: found {ResultCount} results, adding to final list", _pickedListDataTable.Count);
        FinalListViewData.Data.AddRange(_pickedListDataTable);
        StatusBarProperties.ProcessedFolder = _pickedListDataTable.Count;
    }

    private static void EnqueueSubfoldersIfEnabled(string folderPath, int depth, int maxDepth, Queue<(string path, int depth)> foldersQueue)
    {
        if (!Services.Settings.SubfolderProcessingEnabled || (maxDepth != 0 && depth + 1 >= maxDepth))
        {
            return;
        }
        Logger.Trace("Subfolder Processing Enabled, Adding Subfolders.");
        var subFolders = FileUtils.GetAllSubFolders(folderPath, Services.Settings.Patterns);
        foreach (var subFolder in subFolders)
        {
            foldersQueue.Enqueue((subFolder, depth + 1));
        }
    }

    private void InitializeDelegates()
    {
        Logger.Debug("Initializing Delegates for MainWindow.");
        SetupWizardCommand = new DelegateCommand(ShowOnboardingWizard);
        ConnectorCredentialsCommand = new DelegateCommand(() => ShowConnectorCredentials());
        PosterIconConfigCommand = new DelegateCommand(() => _dialogService.ShowPosterIconConfig(_ => { }));
        SubfolderProcessingConfigCommand = new DelegateCommand(() => _dialogService.ShowSubfolderProcessingConfig(_ => { }));
        AboutCommand = new DelegateCommand(AboutMethod);
        DeleteIconsCommand = new DelegateCommand(DeleteIconsMethod);
        DeleteMediaInfoCommand = new DelegateCommand(DeleteMediaInfo);
        ExploreIntegrationCommand = new DelegateCommand<string>(ExplorerIntegrationMethod);
        CustomIconsCommand = new DelegateCommand(() => _dialogService.ShowCustomIconWindow(_ => { }));
        LoadCommand = new DelegateCommand(LoadMethod);
        SearchAndMakeCommand = new DelegateCommand(SearchAndMakeMethod);
        IconModeChangedCommand = new DelegateCommand<object>(parameter => IconMode = (string)parameter);
        ListViewDoubleClickCommand = new DelegateCommand(ListViewDoubleClickMethod);
        DownloadCancelCommand = new DelegateCommand(() =>
        {
            StopIconDownload = true;
            _connectorSearchCancellation?.Cancel();
        });
        SelectedFolderDClickCommand = new DelegateCommand(OpenSelectedFolder);
        RemoveListItemCommand = new DelegateCommand<ListItem>(RemoveListItem);
        CopyFolderCommand = new DelegateCommand<string>(CopyFolderPath);
        ClearListCommand = new DelegateCommand(() => FinalListViewData.Data.Clear());
        OpenFolderInExplorerCommand = new DelegateCommand<object>(OpenFolderInExplorer);
        ShowPreviewer = new DelegateCommand(() => _dialogService.ShowPreviewer(_ => { }));

        // Store discovery: unified community themes & icon overlays
        StoreCommand = new DelegateCommand(() =>
        {
            _dialogService.ShowFoliConStore(_ => OverlayPreviewCache.InvalidateAll(), tab: "themes");
        });
        OverlayStoreCommand = StoreCommand;
        OverlayDesignerCommand = new DelegateCommand(() =>
        {
            _dialogService.ShowOverlayDesigner(_ => OverlayPreviewCache.InvalidateAll());
        });

        Logger.ForDebugEvent().Message("Delegates Initialized for MainWindow").Log();
    }

    private void ShowOnboardingWizard()
    {
        _dialogService.ShowOnboardingWizard(async _ =>
        {
            // Always reinitialize after wizard closes — keys are already persisted
            // and the user may have validated them without clicking Finish.
            ReinitializeTmdbAndIgdb();
            await ReinitializeDeviantArtAsync();
        });
    }

    private void OpenSelectedFolder()
    {
        if (Directory.Exists(SelectedFolder))
        {
            ProcessUtils.StartProcess(SelectedFolder + Path.DirectorySeparatorChar);
        }
    }

    private void RemoveListItem(ListItem item)
    {
        var target = item ?? FinalListViewData.SelectedItem;
        if (target != null && FinalListViewData.Data.Contains(target))
        {
            FinalListViewData.Data.Remove(target);
        }
    }

    private void CopyFolderPath(string folder)
    {
        var path = !string.IsNullOrEmpty(folder) ? folder : FinalListViewData.SelectedItem?.Folder;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            Clipboard.SetText(path);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to copy folder path to clipboard.");
        }
    }

    private void OpenFolderInExplorer(object param)
    {
        var folder = param switch
        {
            string s when !string.IsNullOrEmpty(s) => s,
            ListItem item => item.Folder,
            _ => FinalListViewData.SelectedItem?.Folder
        };

        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
        {
            ProcessUtils.StartProcess(folder + Path.DirectorySeparatorChar);
        }
    }

    private static void ExplorerIntegrationMethod(string isIntegrationEnabled)
    {
        var value = Convert.ToBoolean(isIntegrationEnabled);
        if (value)
        {
            ProcessUtils.AddToContextMenu();
        }
        else
        {
            ProcessUtils.RemoveFromContextMenu();
        }
    }

    private void DeleteMediaInfo()
    {
        Logger.Debug("DeleteMediaInfoMethod Called.");
        try
        {
            if (Directory.Exists(SelectedFolder))
            {
                if (MessageBox.Show(CustomMessageBox.Ask(Lang.DeleteMediaInfoConfirmation,
                        Lang.ConfirmMediaInfoDeletion)) == MessageBoxResult.Yes)
                {
                    FileUtils.DeleteMediaInfoFromSubfolders(SelectedFolder);
                }
            }
            else
            {
                Logger.Debug("DeleteMediaInfoMethod: Directory does not exist: {SelectedFolder}", SelectedFolder);
                MessageBox.Show(CustomMessageBox.Error(Lang.DirectoryIsEmpty,
                    Lang.EmptyDirectory));
            }
        }
        catch (Exception e)
        {
            Logger.ForErrorEvent().Message("DeleteMediaInfoMethod: Exception Occurred. message: {Message}", e.Message)
                .Exception(e).Log();
            MessageBox.Show(CustomMessageBox.Error(e.Message, Lang.ExceptionOccurred));
        }

    }

    private async Task InitializeProperties()
    {
        Logger.Debug("Initializing Properties for MainWindow.");
        BusyIndicatorProperties = new ProgressBarData
        {
            Max = 100,
            Value = 0,
            Text = Lang.DownloadIt
        };
        StatusBarProperties = new StatusBarData
        {
            NetIcon = NetworkUtils.IsNetworkAvailable() ? @"\Resources\icons\Strong-WiFi.png" : @"\Resources\icons\No-WiFi.png",
            TotalIcons = 0,
            AppStatus = Lang.Idle,
            AppStatusAdditional = "",
            ProgressBarData =
            {
                Max = 100,
                Value = 0
            }
        };
        FinalListViewData = new ListViewData
        {
            Data = [],
            SelectedItem = new ListItem(),
            SelectedCount = 0
        };
        try
        {
            if (NetworkUtils.IsNetworkAvailable())
            {
                await InitializeClientObjects();
                IsObjectsInitialized = true;
            }
            else
            {
                IsObjectsInitialized = false;
            }
        }
        catch (Exception ex)
        {
            Logger.ForErrorEvent().Message("Failed to initialize client objects").Exception(ex).Log();
            IsObjectsInitialized = false;
        }
    }

    private void PrepareForSearch()
    {
        _imgDownloadList.Clear();
        InitPickedListDataTable();
    }

    public void InitPickedListDataTable()
    {
        Logger.Debug("Initializing PickedListDataTable.");
        _pickedListDataTable.Clear();
        Logger.Debug("PickedListDataTable Initialized.");
    }

    private async void DeleteIconsMethod()
    {
        Logger.Debug("DeleteIconsMethod Called.");
        try
        {
            if (Directory.Exists(SelectedFolder))
            {
                if (MessageBox.Show(CustomMessageBox.Ask(Lang.DeleteIconsConfirmation,
                        Lang.ConfirmIconDeletion)) == MessageBoxResult.Yes)
                {
                    await FileUtils.DeleteIconsFromSubfoldersAsync(SelectedFolder);
                }
            }
            else
            {
                Logger.Debug("DeleteIconsMethod: Directory does not exist: {SelectedFolder}", SelectedFolder);
                MessageBox.Show(CustomMessageBox.Error(Lang.DirectoryIsEmpty,
                    Lang.EmptyDirectory));
            }
        }
        catch (Exception e)
        {
            Logger.ForErrorEvent().Message("DeleteIconsMethod: Exception Occurred. message: {Message}", e.Message)
                .Exception(e).Log();
            MessageBox.Show(CustomMessageBox.Error(e.Message, Lang.ExceptionOccurred));
        }

    }

    private void ListViewDoubleClickMethod()
    {
        var selectedItem = FinalListViewData.SelectedItem;

        if (selectedItem == null)
        {
            Logger.Warn("No item was selected in the ListView.");
            return;
        }

        var folder = selectedItem.Folder;
        Logger.Info("Double Clicked on ListView, selected folder: {SelectedFolder}",SelectedFolder);
        if (folder == null)
        {
            return;
        }

        if (Directory.Exists(folder))
        {
            ProcessUtils.StartProcess(folder + Path.DirectorySeparatorChar);
        }
    }

    private async Task StartDownloadingAsync()
    {
        IsMakeEnabled = false;
        BusyIndicatorProperties.Title = Lang.DownloadingIcons;
        StatusBarProperties.AppStatus = Lang.DownloadingIcons;
        StatusBarProperties.AppStatusAdditional = $"0 / {_imgDownloadList.Count}";
        await DownloadAndMakeIconsAsync();
        StatusBarProperties.AppStatus = Lang.Idle;
        StatusBarProperties.AppStatusAdditional = "";
        StatusBarProperties.ProgressBarData.Value = 0;
    }

    private async Task DownloadAndMakeIconsAsync()
    {
        var connectors = _posterWorkflow?.Connectors;
        StopIconDownload = false;
        var completedCount = 0;
        var totalCount = _imgDownloadList.Count;
        var downloadedPosters = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(
            StringComparer.OrdinalIgnoreCase);
        Logger.Debug("Start Downloading Icons. Total Icons: {ImgDownloadCount}", totalCount);

        await Parallel.ForEachAsync(_imgDownloadList,
            new ParallelOptions { MaxDegreeOfParallelism = 4 },
            async (img, cancellationToken) =>
            {
                if (StopIconDownload)
                {
                    return;
                }

                if (!await DownloadIconArtworkAsync(img, connectors, cancellationToken))
                {
                    return;
                }

                if (IconMode != professionalMode)
                {
                    downloadedPosters.TryAdd(img.LocalPath, 0);
                }

                var current = Interlocked.Increment(ref completedCount);
                BusyIndicatorProperties.Text = Lang.DownloadingIconWithCount
                    .Format(current, totalCount);
                BusyIndicatorProperties.Value = current;
                StatusBarProperties.ProgressBarData.Value = current;
                StatusBarProperties.ProgressBarData.Max = totalCount;
                StatusBarProperties.AppStatusAdditional = $"{current} / {totalCount}";
            });

        IsBusy = false;
        if (completedCount > 0)
        {
            if (completedCount < totalCount)
            {
                var failedCount = totalCount - completedCount;
                Logger.Warn("Only {Completed} of {Total} images downloaded successfully.", completedCount, totalCount);
                Growl.WarningGlobal(new GrowlInfo
                {
                    Message = Lang.DownloadFailedWithCount.Format(failedCount, totalCount),
                    ShowDateTime = false,
                    StaysOpen = false,
                    ConfirmStr = Lang.Confirm
                });
            }
            Logger.Debug("Making Icons from {Count} downloaded images.", completedCount);
            IsBusy = true;
            var pickedItems = IconMode == professionalMode
                ? _pickedListDataTable
                :
                [
                    .. _pickedListDataTable.Where(item => downloadedPosters.ContainsKey(
                        Path.Combine(item.Folder, $"{IconUtils.GetImageName()}.png")))
                ];
            await MakeIcons(pickedItems);
        }
        else if (StopIconDownload)
        {
            Logger.Debug("StopIconDownload is true before any downloads completed.");
            StatusBarProperties.AppStatus = Lang.Idle;
            StatusBarProperties.AppStatusAdditional = "";
            StatusBarProperties.ProgressBarData.Value = 0;
        }
        else
        {
            Growl.WarningGlobal(new GrowlInfo
            {
                Message = Lang.DownloadFailedWithCount.Format(totalCount, totalCount),
                ShowDateTime = false,
                StaysOpen = false,
                ConfirmStr = Lang.Confirm
            });
            StatusBarProperties.AppStatus = Lang.Idle;
            StatusBarProperties.AppStatusAdditional = "";
            StatusBarProperties.ProgressBarData.Value = 0;
        }

        IsMakeEnabled = true;
    }

    private static async Task<bool> DownloadIconArtworkAsync(ImageToDownload img, ConnectorRegistry? connectors,
        CancellationToken cancellationToken)
    {
        try
        {
            if (img.ArtworkConnectorId is { } connectorId)
            {
                await connectors.DownloadPosterAsync(connectorId, img.RemotePath, img.LocalPath,
                    cancellationToken);
            }
            else if (img.RemotePath.IsFile)
            {
                File.Move(img.RemotePath.LocalPath, img.LocalPath, true);
            }
            else
            {
                await NetworkUtils.DownloadImageFromUrlAsync(img.RemotePath, img.LocalPath);
            }
        }
        catch (UnauthorizedAccessException e)
        {
            Logger.ForExceptionEvent(e)
                .Message("UnauthorizedAccessException Occurred while downloading image from url. message: {Message}", e.Message)
                .Property("Image", img)
                .Log();
            MessageBox.Show(CustomMessageBox.Error(
                Lang.FailedFileAccessAt.Format(Directory.GetParent(img.LocalPath)),
                Lang.UnauthorizedAccess));
            return false;
        }
        catch (Exception e) when (e is HttpRequestException ||
            img.ArtworkConnectorId != null && e is (IOException or InvalidDataException or FormatException or NotSupportedException))
        {
            Logger.Warn(e, "Failed to download image from {Url}", img.RemotePath);
            return false;
        }

        return true;
    }

    private async Task MakeIcons(List<PickedListItem> pickedItems)
    {
        IsBusy = true;
        BusyIndicatorProperties.Title = Lang.CreatingIcons;
        StatusBarProperties.AppStatus = Lang.CreatingIcons;
        StatusBarProperties.AppStatusAdditional = "";
        var metadataWriteFailures = new Progress<string>(folder =>
        {
            Growl.WarningGlobal(Lang.FailedToSaveMediaInfoAt.Format(folder));
        });
        var iconProcessedCount = await Task.Run(()=>IconUtils.MakeIco(IconMode,
            SelectedFolder,
            pickedItems,
            new IconUtils.AppearanceOptions(IsRatingVisible, IsPosterMockupUsed),
            new Progress<ProgressBarData>(value =>
            {
                value.Title = Lang.CreatingIcons;
                BusyIndicatorProperties = value;
                StatusBarProperties.ProgressBarData.Value = value.Value;
                StatusBarProperties.ProgressBarData.Max = value.Max;
                StatusBarProperties.AppStatusAdditional = $"{value.Value} / {value.Max}";
            }),
            IncludeAlreadyProcessed, metadataWriteFailures), CancellationToken.None);
        StatusBarProperties.ProcessedIcon = iconProcessedCount;
        IsBusy = false;
        StatusBarProperties.AppStatus = Lang.Idle;
        StatusBarProperties.AppStatusAdditional = "";
        StatusBarProperties.ProgressBarData.Value = 0;
        var info = new GrowlInfo
        {
            Message = Lang.IconCreatedWithCount.Format(iconProcessedCount),
            ShowDateTime = false,
            StaysOpen = false,
            ConfirmStr = Lang.Confirm
        };
        Growl.SuccessGlobal(info);
        if (MessageBox.Show(
                CustomMessageBox.Ask(
                    $"{Lang.IconReloadMayTakeTime} {Environment.NewLine}{Lang.ToForceReload} {Environment.NewLine}{Lang.ConfirmToOpenFolder}",
                    Lang.IconCreated)) == MessageBoxResult.Yes)
        {
            ProcessUtils.StartProcess(SelectedFolder + Path.DirectorySeparatorChar);
        }
    }

    private async Task InitializeClientObjects()
    {
        Logger.Debug("Initializing Client Objects.");

        if (!Services.Settings.OnboardingCompleted)
        {
            Logger.Info("Onboarding not completed, showing Setup Wizard.");
            _dialogService.ShowOnboardingWizard(_ => { });
            // Re-read config after wizard (user may have entered keys)
        }

        var (tmdbapiKey, igdbClientId, igdbClientSecret) = FileUtils.ReadApiConfiguration();

        // Initialize TMDB (optional)
        if (!string.IsNullOrEmpty(tmdbapiKey))
        {
            try
            {
                _tmdbClient = new TMDbClient(tmdbapiKey);
                _posterConnectors.Tmdb = new TmdbMediaConnector(_tmdbClient);
                Logger.Info("TMDB client initialized successfully.");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to initialize TMDB client. Movie/TV search will be unavailable.");
                _tmdbClient = null;
                _posterConnectors.Tmdb = null;
            }
        }
        else
        {
            Logger.Info("TMDB API key not configured. Movie/TV search will be unavailable.");
            _tmdbClient = null;
            _posterConnectors.Tmdb = null;
        }

        // Initialize IGDB (optional)
        if (!string.IsNullOrEmpty(igdbClientId) && !string.IsNullOrEmpty(igdbClientSecret))
        {
            try
            {
                var igdbClient = new IGDBClient(igdbClientId, igdbClientSecret, new IgdbJotTrackerStore());
                _posterConnectors.Igdb = new IgdbMediaConnector(igdbClient);
                Logger.Info("IGDB client initialized successfully.");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to initialize IGDB client. Game search will be unavailable.");
                _posterConnectors.Igdb = null;
            }
        }
        else
        {
            Logger.Info("IGDB credentials not configured. Game search will be unavailable.");
            _posterConnectors.Igdb = null;
        }

        // Initialize DeviantArt (optional — uses stored OAuth tokens)
        var deviantArtAccessToken = Services.Settings.DeviantArtAccessToken;
        if (!string.IsNullOrEmpty(deviantArtAccessToken))
        {
            try
            {
                Logger.Debug("Initializing DeviantArt client with stored tokens...");
                _dArtObject = await DArt.GetInstanceAsync();
                Logger.Debug("DeviantArt client initialized successfully.");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to initialize DeviantArt client. Professional mode will be unavailable.");
                _dArtObject = null;

                MessageBox.Show(CustomMessageBox.Warning(
                    Lang.DAConnectionFailedMessage,
                    Lang.DAConnectionFailedTitle));
            }
        }
        else
        {
            Logger.Info("DeviantArt not connected. Professional mode will be unavailable.");
            _dArtObject = null;
        }

        Logger.Debug("Client Objects Initialized.");
    }

    /// <summary>
    /// Reinitializes the DeviantArt client after the setup wizard modifies OAuth tokens.
    /// Called when the user completes the setup wizard from the menu (not the first-launch wizard).
    /// </summary>
    private async Task ReinitializeDeviantArtAsync()
    {
        try
        {
            if (!string.IsNullOrEmpty(Services.Settings.DeviantArtAccessToken))
            {
                Logger.Info("Reinitializing DeviantArt client after setup wizard...");
                _dArtObject = await DArt.GetInstanceAsync();
                Logger.Info("DeviantArt client reinitialized successfully.");
            }
            else
            {
                _dArtObject = null;
                Logger.Info("DeviantArt not connected after setup wizard.");
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to reinitialize DeviantArt client after setup wizard.");
            _dArtObject = null;
        }
    }

    /// <summary>
    /// Reinitializes TMDB and IGDB clients after the setup wizard modifies API keys.
    /// Called when the user completes the setup wizard from the menu (not the first-launch wizard).
    /// </summary>
    private void ReinitializeTmdbAndIgdb()
    {
        var (tmdbApiKey, igdbClientId, igdbClientSecret) = FileUtils.ReadApiConfiguration();

        // Reinitialize TMDB
        if (!string.IsNullOrEmpty(tmdbApiKey))
        {
            try
            {
                _tmdbClient = new TMDbClient(tmdbApiKey);
                _posterConnectors.Tmdb = new TmdbMediaConnector(_tmdbClient);
                Logger.Info("TMDB client reinitialized successfully after setup wizard.");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to reinitialize TMDB client after setup wizard.");
                _tmdbClient = null;
                _posterConnectors.Tmdb = null;
            }
        }
        else
        {
            _tmdbClient = null;
            _posterConnectors.Tmdb = null;
            Logger.Info("TMDB not configured after setup wizard.");
        }

        // Reinitialize IGDB
        if (!string.IsNullOrEmpty(igdbClientId) && !string.IsNullOrEmpty(igdbClientSecret))
        {
            try
            {
                var igdbClient = new IGDBClient(igdbClientId, igdbClientSecret, new IgdbJotTrackerStore());
                _posterConnectors.Igdb = new IgdbMediaConnector(igdbClient);
                Logger.Info("IGDB client reinitialized successfully after setup wizard.");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to reinitialize IGDB client after setup wizard.");
                _posterConnectors.Igdb = null;
            }
        }
        else
        {
            _posterConnectors.Igdb = null;
            Logger.Info("IGDB not configured after setup wizard.");
        }
    }

    private void TrackProperties()
    {
        Logger.Debug("TrackProperties: Configuring tracker.");
        Services.Tracker.Configure<MainWindowViewModel>()
            .Property(p => p.IsRatingVisible, false)
            .Property(p => p.IsPosterMockupUsed, true)
            .Property(p => p.IsPosterWindowShown, false)
            .Property(p => p.AppLanguage, Languages.English)
            .Property(p => p.Theme, FoliconThemes.System)
            .Property(p => p.CustomThemeId, string.Empty)
            .Property(p => p.EnableErrorReporting, false)
            .Property(p => p.IncludeAlreadyProcessed, false)
            .Property(p => p.ProcessSelectedFolder, false)
            .PersistOn(nameof(PropertyChanged));
        Services.Tracker.Track(this);
        Logger.Debug("TrackProperties: Tracker configured and tracking started.");
    }

    public void SetCultureInfo()
    {
        var selectedLanguage = AppLanguage;
        Logger.Debug("SetCultureInfo: Selected language: {Language}", selectedLanguage);
        var cultureInfo = CultureUtils.GetCultureInfoByLanguage(selectedLanguage);
        Logger.Debug("SetCultureInfo: Got CultureInfo: {Culture}", cultureInfo.EnglishName);
        LangProvider.Culture = cultureInfo;
        Logger.Debug("SetCultureInfo: LangProvider.Culture set successfully");
        Thread.CurrentThread.CurrentCulture = cultureInfo;
        Thread.CurrentThread.CurrentUICulture = cultureInfo;
        Kernel32.SetThreadUILanguage((ushort)Thread.CurrentThread.CurrentUICulture.LCID);
        RefreshSearchModes();
        RaisePropertyChanged(nameof(SearchMode));
        RefreshFindLabels();
        RefreshSearchProviderChoices();
        Logger.Debug("SetCultureInfo: Completed successfully");
    }

    private void ProcessCommandLineArgs()
    {
        var cmdArgs = ProcessUtils.GetCmdArgs();
        if (!cmdArgs.TryGetValue("path", out var selectedFolder))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(selectedFolder))
        {
            try
            {
                selectedFolder = Path.GetFullPath(selectedFolder);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Logger.Warn(ex, "Could not normalize command-line path {Path}", selectedFolder);
            }
        }

        var mode = cmdArgs.TryGetValue("mode", out var requestedMode) ? requestedMode : MediaTypes.movie;
        if (mode.Equals(professionalMode, StringComparison.OrdinalIgnoreCase))
        {
            IconMode = professionalMode;
        }
        else if (_posterConnectors.KnowsSearchMode(mode))
        {
            IconMode = PosterMode;
            if (_posterConnectors.GetFindOption(mode) is { } option)
            {
                SearchMode = option.MediaType;
                SelectedFindKind = option.Kind;
            }
            else
            {
                SearchMode = mode;
            }
        }
        else
        {
            Logger.Warn("Unknown command-line search mode {Mode}", mode);
            MessageBox.Show(CustomMessageBox.Warning(Lang.ServiceNotConfigured.Format(mode), Lang.Configuration));
            return;
        }

        SelectedFolder = selectedFolder;        Logger.Info("Command Line argument initialized, selected folder: {SelectedFolder}, mode: {IconMode}",
            SelectedFolder, IconMode);
        SearchAndMakeMethod();
    }

    private void AboutMethod() => _dialogService.ShowAboutBox(_ => { });

    public void OnFileDrop(string[] filePaths, string senderName)
    {
        SelectedFolder = filePaths.GetValue(0)?.ToString();
        StatusBarProperties.ResetData();
        IsMakeEnabled = true;
        Logger.Debug("Folder Dropped on MainWindow: {SelectedFolder}", SelectedFolder);
    }

    private const string ThemeIdLight = "light";
    private const string ThemeIdDark = "dark";
    private const string ThemeIdSystem = "system";
    private const string ThemeIdTheButterfly = "the-butterfly";

    private static void SetActiveThemeStorageService(IThemeStorageService? service) =>
        _activeThemeStorageService = service;

    public static FoliconThemes CurrentTheme { get; private set; } = FoliconThemes.Dark;
    public static ThemeManifest? ActiveThemeManifest { get; private set; }
    public static string? ActiveThemeId { get; private set; }
    private static ResourceDictionary? _currentCommunityThemeDictionary;

    private static readonly SolidColorBrush LightBackdropBrush = new(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkBackdropBrush = new(Color.FromArgb(0xD9, 0x1C, 0x1C, 0x1C));

    private static readonly SolidColorBrush LightHeroCardBg = new(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkHeroCardBg = new(Color.FromRgb(0x2D, 0x2D, 0x2D));

    private static readonly SolidColorBrush LightHeroCardBorder = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    private static readonly SolidColorBrush DarkHeroCardBorder = new(Color.FromRgb(0x3D, 0x3D, 0x3D));

    private static readonly SolidColorBrush LightHeaderGradient = new(Color.FromRgb(0xF8, 0xFA, 0xFC));
    private static readonly SolidColorBrush DarkHeaderGradient = new(Color.FromRgb(0x24, 0x24, 0x24));

    private static readonly SolidColorBrush PrimaryActionBrush = new(Color.FromRgb(0x3B, 0x82, 0xF6));

    public static void ApplyAppTheme(FoliconThemes theme)
    {
        CurrentTheme = theme;
        ActiveThemeId = theme switch
        {
            FoliconThemes.Light => ThemeIdLight,
            FoliconThemes.Dark => ThemeIdDark,
            FoliconThemes.System => ThemeIdSystem,
            FoliconThemes.TheButterfly => ThemeIdTheButterfly,
            _ => ThemeIdSystem
        };
        ActiveThemeManifest = BuiltInThemes.GetAll().FirstOrDefault(t => string.Equals(t.Id, ActiveThemeId, StringComparison.OrdinalIgnoreCase));

        if (Application.Current != null && _currentCommunityThemeDictionary != null)
        {
            Application.Current.Resources.MergedDictionaries.Remove(_currentCommunityThemeDictionary);
            _currentCommunityThemeDictionary = null;
        }

        ResourceDictionary? customThemeDict = null;

        switch (theme)
        {
            case FoliconThemes.Light:
                ThemeManager.Current.ApplicationTheme = ApplicationTheme.Light;
                ThemeManager.Current.UsingSystemTheme = false;
                ApplyCustomThemeOverride(null);
                break;
            case FoliconThemes.Dark:
                ThemeManager.Current.ApplicationTheme = ApplicationTheme.Dark;
                ThemeManager.Current.UsingSystemTheme = false;
                ApplyCustomThemeOverride(null);
                break;
            case FoliconThemes.TheButterfly:
                ThemeManager.Current.ApplicationTheme = ApplicationTheme.Dark;
                ThemeManager.Current.UsingSystemTheme = false;
                customThemeDict = ApplyCustomThemeOverride("ThemeTheButterfly.xaml");
                break;
            default:
                ThemeManager.Current.UsingSystemTheme = true;
                ApplyCustomThemeOverride(null);
                break;
        }

        bool isDark = IsDarkTheme(theme);
        UpdateThemeBrushes(isDark, customThemeDict);
        WindowBackdropHelper.UpdateAllOpenWindows(isDark);
        ActiveThemeChanged?.Invoke(ActiveThemeId);
    }

    public static void ApplyCommunityTheme(ThemeManifest manifest, ResourceDictionary customThemeDict)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(customThemeDict);

        ActiveThemeManifest = manifest;
        ActiveThemeId = manifest.Id;
        CurrentTheme = manifest.IsDark ? FoliconThemes.Dark : FoliconThemes.Light;

        ApplyCustomThemeOverride(null);

        ThemeManager.Current.ApplicationTheme = manifest.IsDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        ThemeManager.Current.UsingSystemTheme = false;

        if (Application.Current != null)
        {
            var merged = Application.Current.Resources.MergedDictionaries;
            if (_currentCommunityThemeDictionary != null)
            {
                merged.Remove(_currentCommunityThemeDictionary);
            }
            _currentCommunityThemeDictionary = customThemeDict;
            merged.Add(customThemeDict);
        }

        UpdateThemeBrushes(manifest.IsDark, customThemeDict);
        WindowBackdropHelper.UpdateAllOpenWindows(manifest.IsDark);
        ActiveThemeChanged?.Invoke(ActiveThemeId);
    }

#pragma warning disable S3264 // Invoked via ActiveThemeChanged?.Invoke(...) in ApplyAppTheme and ApplyCommunityTheme
    public static event Action<string?>? ActiveThemeChanged;
#pragma warning restore S3264

    public void RefreshAvailableThemes()
    {
        var installed = _themeStorageService != null
            ? _themeStorageService.GetInstalledThemes()
            : BuiltInThemes.GetAll();

        var currentActiveId = !string.IsNullOrEmpty(CustomThemeId)
            ? CustomThemeId
            : (ActiveThemeId ?? ActiveThemeManifest?.Id ?? Theme.ToString().ToLowerInvariant());

        AvailableThemes.Clear();
        foreach (var manifest in installed)
        {
            FoliconThemes? builtInEnum = manifest.Id.ToLowerInvariant() switch
            {
                ThemeIdLight => FoliconThemes.Light,
                ThemeIdDark => FoliconThemes.Dark,
                ThemeIdTheButterfly => FoliconThemes.TheButterfly,
                ThemeIdSystem => FoliconThemes.System,
                _ => null
            };

            var displayName = builtInEnum.HasValue
                ? ThemeToDisplayConverter.GetLocalizedThemeName(builtInEnum.Value)
                : manifest.Name;

            var option = new ThemeOption
            {
                Id = manifest.Id,
                DisplayName = displayName,
                IsBuiltIn = manifest.IsBuiltIn,
                BuiltInTheme = builtInEnum,
                Manifest = manifest
            };

            AvailableThemes.Add(option);
        }

        SyncSelectedThemeOptionWithActive(currentActiveId);
    }

    public void SyncSelectedThemeOptionWithActive(string? targetId = null)
    {
        var id = targetId ?? (!string.IsNullOrEmpty(CustomThemeId) ? CustomThemeId : ActiveThemeId);
        ThemeOption? match = null;

        if (!string.IsNullOrEmpty(id))
        {
            match = AvailableThemes.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        if (match == null)
        {
            match = AvailableThemes.FirstOrDefault(t => t.BuiltInTheme == Theme)
                 ?? AvailableThemes.FirstOrDefault(t => t.BuiltInTheme == FoliconThemes.System)
                 ?? AvailableThemes.FirstOrDefault();
        }

        if (match != null && !ReferenceEquals(_selectedThemeOption, match))
        {
            _selectedThemeOption = match;
            RaisePropertyChanged(nameof(SelectedThemeOption));
        }
    }

    public void ApplyThemeOption(ThemeOption option, bool isPreview)
    {
        if (_isSynchronizingTheme)
        {
            return;
        }
        try
        {
            _isSynchronizingTheme = true;
            if (option.Manifest != null && !option.IsBuiltIn)
            {
                if (!isPreview)
                {
                    CustomThemeId = option.Id;
                }
                ApplyThemeManifest(option.Manifest, _themeParser ?? new HybridThemeParser());
            }
            else if (option.BuiltInTheme.HasValue)
            {
                if (!isPreview)
                {
                    CustomThemeId = string.Empty;
                    _theme = option.BuiltInTheme.Value;
                    RaisePropertyChanged(nameof(Theme));
                }
                ApplyAppTheme(option.BuiltInTheme.Value);
            }
        }
        finally
        {
            _isSynchronizingTheme = false;
        }
    }

    /// <summary>
    /// When true, theme changes are transient (e.g. Store live preview) and must not update
    /// tracked/persisted theme settings. Only an explicit Apply should persist.
    /// </summary>
    public static bool SuppressThemePersistence { get; set; }

    private void OnActiveThemeChanged(string? activeId)
    {
        if (string.IsNullOrEmpty(activeId) || _isSynchronizingTheme || SuppressThemePersistence)
        {
            return;
        }
        try
        {
            _isSynchronizingTheme = true;
            RefreshAvailableThemes();
            var match = AvailableThemes.FirstOrDefault(t => string.Equals(t.Id, activeId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                _selectedThemeOption = match;
                if (!match.IsBuiltIn)
                {
                    CustomThemeId = match.Id;
                }
                else if (match.BuiltInTheme.HasValue)
                {
                    CustomThemeId = string.Empty;
                    _theme = match.BuiltInTheme.Value;
                    RaisePropertyChanged(nameof(Theme));
                }
                RaisePropertyChanged(nameof(SelectedThemeOption));
            }
        }
        finally
        {
            _isSynchronizingTheme = false;
        }
    }

    public static void ApplyThemeManifest(ThemeManifest manifest, IThemeParser parser)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(parser);

        if (manifest.IsBuiltIn)
        {
            var builtInEnum = manifest.Id.ToLowerInvariant() switch
            {
                ThemeIdLight => FoliconThemes.Light,
                ThemeIdDark => FoliconThemes.Dark,
                ThemeIdTheButterfly => FoliconThemes.TheButterfly,
                _ => FoliconThemes.System
            };
            ApplyAppTheme(builtInEnum);
            return;
        }

        ResourceDictionary customDict;
        if (!string.IsNullOrEmpty(manifest.XamlPackageFile) && !string.IsNullOrEmpty(manifest.PackageDirectory))
        {
            var xamlPath = Path.Combine(manifest.PackageDirectory, manifest.XamlPackageFile);
            customDict = File.Exists(xamlPath) ? parser.LoadPackageResourceDictionary(xamlPath) : parser.SynthesizeResourceDictionary(manifest, _activeThemeStorageService?.GetUserCustomization(manifest.Id));
        }
        else
        {
            customDict = parser.SynthesizeResourceDictionary(manifest, _activeThemeStorageService?.GetUserCustomization(manifest.Id));
        }

        ApplyCommunityTheme(manifest, customDict);
    }

    /// <summary>
    /// Creates a memento snapshot of the current active theme state for transient live preview rollback.
    /// </summary>
    public static ThemeStateSnapshot CaptureThemeSnapshot()
    {
        return new ThemeStateSnapshot
        {
            ActiveThemeManifest = ActiveThemeManifest,
            ActiveThemeId = ActiveThemeId,
            CurrentTheme = CurrentTheme,
            UsingSystemTheme = ThemeManager.Current.UsingSystemTheme
        };
    }

    /// <summary>
    /// Restores theme state from a previously captured memento snapshot.
    /// </summary>
    public static void RestoreThemeSnapshot(ThemeStateSnapshot snapshot, IThemeParser? parser = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.ActiveThemeManifest != null)
        {
            ApplyThemeManifest(snapshot.ActiveThemeManifest, parser ?? new HybridThemeParser());
        }
        else
        {
            ApplyAppTheme(snapshot.CurrentTheme);
        }
    }

    public static bool IsDarkTheme(FoliconThemes theme)
    {
        return theme switch
        {
            FoliconThemes.Light => false,
            FoliconThemes.Dark => true,
            FoliconThemes.TheButterfly => true,
            FoliconThemes.System => IsSystemThemeDark(),
            _ => IsSystemThemeDark()
        };
    }

    public static bool IsSystemThemeDark()
    {
        try
        {
            return ThemeManager.Current.ActualApplicationTheme == ApplicationTheme.Dark;
        }
        catch
        {
            return true;
        }
    }

    public static bool IsCurrentThemeDark() => IsDarkTheme(CurrentTheme);

    private static void UpdateThemeBrushes(bool isDark, ResourceDictionary? customDict)
    {
        if (Application.Current == null)
        {
            return;
        }

        var res = Application.Current.Resources;
        if (customDict != null)
        {
            SyncResource(res, customDict, "WindowBackdropBrush");
            SyncResource(res, customDict, "HeroCardBackgroundBrush");
            SyncResource(res, customDict, "HeroCardBorderBrush");
            SyncResource(res, customDict, "PrimaryActionGradientBrush");
            SyncResource(res, customDict, "HeaderGradientBrush");
            SyncResource(res, customDict, "CardBorderGradientBrush");
            SyncResource(res, customDict, "FolderBadgeGradientBrush");

            SyncResource(res, customDict, "ThemeWallpaperBrush");



            SyncResource(res, customDict, "ThemeCardMovieBrush");

            SyncResource(res, customDict, "ThemeCardTvBrush");

            SyncResource(res, customDict, "ThemeCardGameBrush");

            SyncResource(res, customDict, "ThemeCardAutoBrush");

            SyncResource(res, customDict, "ThemeVignetteBrush");

            SyncResource(res, customDict, "ThemeGlowEffect");

            SyncResource(res, customDict, "ThemeCtaGlowEffect");

            SyncResource(res, customDict, "ActiveCardGlowEffect");

            SyncResource(res, customDict, "ThemeBrandingGeometry");
        }
        else
        {
            res["WindowBackdropBrush"] = isDark ? DarkBackdropBrush : LightBackdropBrush;
            res["HeroCardBackgroundBrush"] = isDark ? DarkHeroCardBg : LightHeroCardBg;
            res["HeroCardBorderBrush"] = isDark ? DarkHeroCardBorder : LightHeroCardBorder;
            res["PrimaryActionGradientBrush"] = PrimaryActionBrush;
            res["HeaderGradientBrush"] = isDark ? DarkHeaderGradient : LightHeaderGradient;
            res["CardBorderGradientBrush"] = isDark ? DarkHeroCardBorder : LightHeroCardBorder;
            res["FolderBadgeGradientBrush"] = PrimaryActionBrush;

            res["ThemeWallpaperBrush"] = Brushes.Transparent;
            res["ThemeCardMovieBrush"] = Brushes.Transparent;
            res["ThemeCardTvBrush"] = Brushes.Transparent;
            res["ThemeCardGameBrush"] = Brushes.Transparent;
            res["ThemeCardAutoBrush"] = Brushes.Transparent;
            res["ThemeVignetteBrush"] = Brushes.Transparent;

            var zeroGlow = new DropShadowEffect { BlurRadius = 0, ShadowDepth = 0, Opacity = 0 };
            zeroGlow.Freeze();
            res["ThemeGlowEffect"] = zeroGlow;
            res["ThemeCtaGlowEffect"] = zeroGlow;
            res["ActiveCardGlowEffect"] = zeroGlow;
        }
    }

    private static void SyncResource(ResourceDictionary target, ResourceDictionary source, string key)
    {
        if (source.Contains(key))
        {
            target[key] = source[key];
        }
        else
        {
            if (key.EndsWith("Brush", StringComparison.OrdinalIgnoreCase))
            {
                target[key] = Brushes.Transparent;
            }
            else if (key.EndsWith("Effect", StringComparison.OrdinalIgnoreCase))
            {
                var zeroGlow = new DropShadowEffect { BlurRadius = 0, ShadowDepth = 0, Opacity = 0 };
                zeroGlow.Freeze();
                target[key] = zeroGlow;
            }
            else
            {
                target.Remove(key);
            }
        }
    }

    private static readonly Dictionary<string, ResourceDictionary> CustomThemeDictionaries = new(StringComparer.OrdinalIgnoreCase);

    private static ResourceDictionary? ApplyCustomThemeOverride(string? themeXamlName)
    {
        try
        {
            if (Application.Current == null)
            {
                return null;
            }

            var merged = Application.Current.Resources.MergedDictionaries;
            if (_currentCommunityThemeDictionary != null)
            {
                merged.Remove(_currentCommunityThemeDictionary);
                _currentCommunityThemeDictionary = null;
            }

            for (var i = merged.Count - 1; i >= 0; i--)
            {
                var dict = merged[i];
                if (dict.Source != null &&
                    dict.Source.OriginalString.Contains("ThemeTheButterfly", StringComparison.OrdinalIgnoreCase))
                {
                    merged.RemoveAt(i);
                }
            }

            if (string.IsNullOrEmpty(themeXamlName))
            {
                return null;
            }

            if (!CustomThemeDictionaries.TryGetValue(themeXamlName, out var themeDict))
            {
                themeDict = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/FoliCon;component/XamlResources/{themeXamlName}", UriKind.Absolute)
                };
                CustomThemeDictionaries[themeXamlName] = themeDict;
            }
            merged.Add(themeDict);
            return themeDict;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to apply custom theme override for {ThemeXaml}", themeXamlName);
            return null;
        }
    }

    public void Dispose()
    {
        try
        {
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            try
            {
                NetworkInformation.NetworkStatusChanged -= OnWinRtNetworkStatusChanged;
            }
            catch
            {
                // ignored
            }

            if (_networkCheckTimer != null)
            {
                _networkCheckTimer.Stop();
                _networkCheckTimer = null;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Error while unregistering network event handlers in Dispose.");
        }

        _tmdbClient?.Dispose();
        GC.SuppressFinalize(this);
    }
}
