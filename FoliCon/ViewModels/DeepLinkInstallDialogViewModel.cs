#nullable enable
using System.Security.Cryptography;
using System.Text;
using FoliCon.Models.Themes;
using FoliCon.Modules.Connectors;
using FoliCon.Modules.Themes;
using Prism.Events;

namespace FoliCon.ViewModels;

/// <summary>
/// ViewModel for the Universal Deeplink Install & Confirmation Dialog.
/// Enforces user confirmation before installing any marketplace package.
/// </summary>
public class DeepLinkInstallDialogViewModel : BindableBase, IDialogAware
{
    private const string ThemeTarget = "Theme";
    private const string ConnectorTarget = "Connector";
    private const string defaultRepository = "DineshSolanki/FoliCon-Overlays";
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly IThemeStorageService _themeStorage;
    private readonly IThemeParser _themeParser;
    private readonly IThemeRepositoryService _defaultThemes;
    private readonly IOverlayRepositoryService _defaultOverlays;
    private readonly IOverlayProvider _overlayProvider;
    private readonly ConnectorRepository _defaultConnectors;
    private readonly ConnectorStore _connectorStore;
    private readonly Func<DeclarativeConnectorDefinition, CancellationToken, Task<bool>> _approveConnector;
    private readonly IEventAggregator? _events;
    private IThemeRepositoryService? _themes;
    private IOverlayRepositoryService? _overlays;
    private ThemeCatalogEntry? _theme;
    private OverlayCatalogEntry? _overlay;
    private ConnectorRepository? _connectors;
    private ConnectorCatalogEntry? _connector;
    private readonly CancellationTokenSource _lifetime = new();
    private long _sizeBytes;
    private string? _statusKey;
    private string? _statusDetail;
    private string _progressStatus = "";
    private LangProvider? _langProvider;

    internal sealed record ConnectorServices(ConnectorRepository Repository, ConnectorStore Store,
        Func<DeclarativeConnectorDefinition, CancellationToken, Task<bool>> Approve);

    public DeepLinkInstallDialogViewModel(IThemeStorageService themeStorage, IThemeParser themeParser,
        IThemeRepositoryService themeRepository, IOverlayRepositoryService overlayRepository, IOverlayProvider overlayProvider,
        IEventAggregator? events = null)
        : this(themeStorage, themeParser, themeRepository, overlayRepository, overlayProvider,
            new ConnectorServices(ConnectorRepository.ForCurrentApp(), ConnectorStore.ForCurrentUser(),
                ConnectorStoreViewModel.ApproveAccessAsync), events)
    {
    }

    internal DeepLinkInstallDialogViewModel(IThemeStorageService themeStorage, IThemeParser themeParser,
        IThemeRepositoryService themeRepository, IOverlayRepositoryService overlayRepository, IOverlayProvider overlayProvider,
        ConnectorServices connectors, IEventAggregator? events = null)
    {
        _themeStorage = themeStorage;
        _themeParser = themeParser;
        _defaultThemes = themeRepository;
        _defaultOverlays = overlayRepository;
        _overlayProvider = overlayProvider;
        _defaultConnectors = connectors.Repository;
        _connectorStore = connectors.Store;
        _approveConnector = connectors.Approve;
        _events = events;
        InstallCommand = new DelegateCommand(async void () =>
            {
                await ExecuteInstallAsync();
            }, () => IsResolved && !IsBusy && !Installed)
            .ObservesProperty(() => IsResolved).ObservesProperty(() => IsBusy).ObservesProperty(() => Installed);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(ButtonResult.Cancel), () => !IsBusy)
            .ObservesProperty(() => IsBusy);
        OpenRepositoryCommand = new DelegateCommand(OpenRepository);
        ApplyPreviewCommand = new DelegateCommand(ApplyPreview, () => CanApplyPreview && !IsBusy)
            .ObservesProperty(() => CanApplyPreview).ObservesProperty(() => IsBusy);
    }

    public string Title => InstallLabel;
    public string TargetType { get; private set => SetProperty(ref field, value); } = "";
    public string TargetId { get; private set => SetProperty(ref field, value); } = "";
    public string TargetName { get; private set => SetProperty(ref field, value); } = "";
    public string? TargetVersion { get; private set => SetProperty(ref field, value); }
    public string? TargetAuthor { get; private set => SetProperty(ref field, value); }
    public string? TargetDescription { get; private set => SetProperty(ref field, value); }
    public string Repository { get; private set => SetProperty(ref field, value); } = "";
    public string SizeDisplay => _sizeBytes switch
    {
        <= 0 => LangProvider.GetLang("PackageUnavailable"),
        < 1024 => string.Format(LangProvider.Culture, Lang.OverlaySizeBytes, _sizeBytes),
        < 1024 * 1024 => string.Format(LangProvider.Culture, Lang.OverlaySizeKilobytes, _sizeBytes / 1024.0),
        _ => string.Format(LangProvider.Culture, Lang.OverlaySizeMegabytes, _sizeBytes / (1024.0 * 1024.0))
    };
    public string StatusMessage
    {
        get
        {
            if (_statusKey is null)
            {
                return _progressStatus;
            }

            var message = LangProvider.GetLang(_statusKey);
            return _statusDetail is null ? message : string.Format(LangProvider.Culture, message, _statusDetail);
        }
    }
    public BitmapSource? PreviewImage { get; private set => SetProperty(ref field, value); }
    public bool IsLoading { get; private set => SetProperty(ref field, value); }
    public bool IsPreviewLoading { get; private set => SetProperty(ref field, value); }
    public bool IsResolved { get; private set => SetProperty(ref field, value); }
    public bool IsBusy { get; private set => SetProperty(ref field, value); }
    public bool Installed { get; private set => SetProperty(ref field, value); }
    public bool CanApplyPreview { get; private set => SetProperty(ref field, value); }
    public int Progress { get; private set => SetProperty(ref field, value); }
    public bool IsTheme => TargetType == ThemeTarget;
    public bool IsConnector => TargetType == ConnectorTarget;
    public bool ShowArtworkPreview => !IsConnector;
    public bool IsThirdParty => !string.Equals(Repository, defaultRepository, StringComparison.OrdinalIgnoreCase);
    public string InstallLabel => LangProvider.GetLang(TargetType switch
    {
        ThemeTarget => "PackageInstallTheme",
        ConnectorTarget => "PackageInstallConnector",
        _ => "PackageInstallOverlay"
    });
    public string TypeDisplay => LangProvider.GetLang(TargetType switch
    {
        ConnectorTarget => "PackageConnectorType",
        ThemeTarget => ThemeTarget,
        _ => "Overlay"
    });
    public DelegateCommand InstallCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand OpenRepositoryCommand { get; }
    public DelegateCommand ApplyPreviewCommand { get; }
    public DialogCloseListener RequestClose { get; }
    internal Task? ResolutionTask { get; private set; }
    public bool CanCloseDialog() => !IsBusy;

    public void OnDialogClosed()
    {
        if (_langProvider != null)
        {
            PropertyChangedEventManager.RemoveHandler(_langProvider, LanguageChanged, "Item[]");
            _langProvider = null;
        }

        if (_lifetime.IsCancellationRequested)
        {
            return;
        }

        try
        {
            _lifetime.Cancel();
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsBusy && _statusKey == null)
        {
            SetStatus("PackageInstalling");
        }
        RaisePropertyChanged(nameof(Title));
        RaisePropertyChanged(nameof(InstallLabel));
        RaisePropertyChanged(nameof(TypeDisplay));
        RaisePropertyChanged(nameof(SizeDisplay));
        RaisePropertyChanged(nameof(StatusMessage));
    }

    private void SetStatus(string? key, string? detail = null)
    {
        _statusKey = key;
        _statusDetail = detail;
        RaisePropertyChanged(nameof(StatusMessage));
    }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        TargetType = parameters.GetValue<string>("TargetType");
        TargetId = parameters.GetValue<string>("TargetId");
        Repository = parameters.GetValue<string>("Repository") ?? defaultRepository;
        TargetName = TargetId;
        CanApplyPreview = IsTheme && parameters.GetValue<bool>("IsPreviewOnly") && _themeStorage.GetThemeById(TargetId) != null;
        if (Application.Current?.Dispatcher.CheckAccess() == true)
        {
            _langProvider = LangProvider.Instance;
            if (_langProvider != null)
            {
                PropertyChangedEventManager.AddHandler(_langProvider, LanguageChanged, "Item[]");
            }
        }
        RaisePropertyChanged(nameof(IsTheme));
        RaisePropertyChanged(nameof(IsConnector));
        RaisePropertyChanged(nameof(ShowArtworkPreview));
        RaisePropertyChanged(nameof(IsThirdParty));
        RaisePropertyChanged(nameof(InstallLabel));
        RaisePropertyChanged(nameof(Title));
        RaisePropertyChanged(nameof(TypeDisplay));
        ResolutionTask = ResolvePackageAsync(_lifetime.Token);
    }

    private async Task ResolvePackageAsync(CancellationToken cancellationToken)
    {
        IsLoading = true;
        IsResolved = false;
        SetStatus("PackageLoading");
        try
        {
            if (IsConnector)
            {
                await ResolveConnectorAsync(cancellationToken);
                return;
            }

            var (root, cache) = GetRepositoryLocation();
            string preview;
            string baseUrl;
            long size;
            if (IsTheme)
            {
                _themes = GetThemeRepository(root, cache);
                var catalog = await _themes.FetchCatalogAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _theme = catalog.Themes.Find(entry => string.Equals(entry.Id, TargetId, StringComparison.OrdinalIgnoreCase));
                if (_theme == null)
                {
                    SetStatus("PackageNotFound");
                    return;
                }
                TargetName = string.IsNullOrWhiteSpace(_theme.Name) ? TargetId : _theme.Name;
                size = _theme.SizeBytes;
                preview = _theme.PreviewUrl;
                baseUrl = _themes.BaseUrl;
            }
            else
            {
                _overlays = GetOverlayRepository(root, cache);
                var catalog = await _overlays.FetchCatalogAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _overlay = catalog.Overlays.Find(entry => string.Equals(entry.Id, TargetId, StringComparison.OrdinalIgnoreCase));
                if (_overlay == null)
                {
                    SetStatus("PackageNotFound");
                    return;
                }
                TargetName = string.IsNullOrWhiteSpace(_overlay.DisplayName) ? TargetId : _overlay.DisplayName;
                size = _overlay.SizeBytes;
                preview = _overlay.PreviewUrl;
                baseUrl = _overlays.BaseUrl;
            }

            _sizeBytes = size;
            RaisePropertyChanged(nameof(SizeDisplay));
            IsResolved = true;
            SetStatus(null);
            IsLoading = false;
            await LoadPreviewAsync(baseUrl, preview, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Closing the dialog cancels package resolution without reporting a load failure.
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to resolve package {Id} from {Repository}", TargetId, Repository);
            SetStatus("PackageLoadFailed", ex.Message);
        }
        finally { IsLoading = false; }
    }

    private async Task ResolveConnectorAsync(CancellationToken token)
    {
        _connectors = IsThirdParty ? _defaultConnectors.ForGitHubRepository(Repository) : _defaultConnectors;
        var catalog = await _connectors.FetchCatalogAsync(token);
        token.ThrowIfCancellationRequested();
        _connector = catalog.FirstOrDefault(entry => entry.Id == TargetId);
        if (_connector == null)
        {
            SetStatus("PackageNotFound");
            return;
        }

        TargetName = _connector.DisplayName;
        TargetVersion = _connector.Version;
        TargetAuthor = _connector.Author;
        TargetDescription = _connector.Description;
        if (!_connectors.IsCompatible(_connector))
        {
            SetStatus("PackageConnectorIncompatible");
            return;
        }

        var installed = _connectorStore.ReadInstallations().FirstOrDefault(entry => entry.Id == TargetId);
        if (installed?.IsFromRepository(_connectors.SourceRepository) == false)
        {
            SetStatus("PackageConnectorRepositoryConflict");
            return;
        }

        if (!new ConnectorStoreEntry(_connector, installed, compatible: true).CanInstall)
        {
            Installed = true;
            SetStatus("PackageConnectorAlreadyInstalled");
            return;
        }

        IsResolved = true;
        SetStatus(null);
    }

    private (string Root, string CacheDirectory) GetRepositoryLocation()
    {
        var root = $"https://raw.githubusercontent.com/{Repository}/main";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Repository.ToLowerInvariant())));
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FoliCon", "RepositoryCache", hash);
        return (root, cache);
    }

    private IThemeRepositoryService GetThemeRepository(string root, string cache)
    {
        var baseUrl = $"{root}/themes";
        return IsThirdParty || (_defaultThemes is ThemeRepositoryService &&
            !string.Equals(_defaultThemes.BaseUrl.TrimEnd('/'), baseUrl, StringComparison.OrdinalIgnoreCase))
            ? new ThemeRepositoryService(_themeStorage, baseUrl: baseUrl, cacheDirectory: Path.Combine(cache, "themes"))
            : _defaultThemes;
    }

    private IOverlayRepositoryService GetOverlayRepository(string root, string cache)
    {
        return IsThirdParty || (_defaultOverlays is OverlayRepositoryService &&
            !string.Equals(_defaultOverlays.BaseUrl.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase))
            ? new OverlayRepositoryService(_overlayProvider, null, Path.Combine(cache, "overlays"), root)
            : _defaultOverlays;
    }

    private async Task LoadPreviewAsync(string baseUrl, string preview, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(preview) || cancellationToken.IsCancellationRequested)
        {
            return;
        }
        IsPreviewLoading = true;
        try
        {
            var baseUri = new UriBuilder(baseUrl);
            baseUri.Path = $"{baseUri.Path.TrimEnd('/')}/";
            var uri = new Uri(baseUri.Uri, preview);
            if (uri.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException("Preview URL must use HTTPS.");
            }
            using var response = await Services.HttpC.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            const int limit = 2 * 1024 * 1024;
            if (response.Content.Headers.ContentLength > limit)
            {
                throw new InvalidOperationException("Preview image is too large.");
            }
            using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (data.Length + count > limit)
                {
                    throw new InvalidOperationException("Preview image is too large.");
                }
                await data.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            data.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = data;
            image.EndInit();
            image.Freeze();
            PreviewImage = image;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The dialog closed before the preview finished loading.
        }
        catch (Exception ex) { Logger.Warn(ex, "Failed to load preview for {Id}", TargetId); }
        finally { IsPreviewLoading = false; }
    }

    internal async Task ExecuteInstallAsync()
    {
        if (!IsResolved || IsBusy || Installed || _lifetime.IsCancellationRequested)
        {
            return;
        }
        var cancellationToken = _lifetime.Token;
        IsBusy = true;
        Progress = 0;
        SetStatus("PackageInstalling");
        var progress = new Progress<(int Percent, string Status)>(value =>
        {
            if (!IsBusy)
            {
                return;
            }
            Progress = value.Percent;
            if (!IsTheme)
            {
                _statusKey = null;
                _progressStatus = value.Status;
                RaisePropertyChanged(nameof(StatusMessage));
            }
        });
        try
        {
            if (IsConnector)
            {
                if (!await _connectorStore.InstallAsync(_connectors!, _connector!, _approveConnector, cancellationToken))
                {
                    SetStatus(null);
                    return;
                }

                _events?.GetEvent<ConnectorStoreChangedEvent>().Publish(_connector!.Id);
            }
            else if (IsTheme)
            {
                await _themes!.InstallThemeAsync(_theme!, progress, cancellationToken);
            }
            else
            {
                await _overlays!.InstallOverlayAsync(_overlay!, progress, cancellationToken);
            }
            Progress = 100;
            Installed = true;
            SetStatus(TargetType switch
            {
                ConnectorTarget => "PackageConnectorInstalled",
                ThemeTarget => "PackageThemeInstalled",
                _ => "PackageOverlayInstalled"
            });
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to install package {Id} from {Repository}", TargetId, Repository);
            SetStatus("PackageInstallFailed", ex.Message);
        }
        finally { IsBusy = false; }
    }

    private void OpenRepository()
    {
        try
        {
            Process.Start(new ProcessStartInfo($"https://github.com/{Repository}") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not open repository {Repository}", Repository);
            SetStatus("PackageOpenRepositoryFailed");
        }
    }

    private void ApplyPreview()
    {
        var manifest = _themeStorage.GetThemeById(TargetId);
        if (manifest == null)
        {
            SetStatus("PackageInstalledThemeUnavailable");
            CanApplyPreview = false;
            return;
        }
        MainWindowViewModel.ApplyThemeManifest(manifest, _themeParser);
        RequestClose.Invoke(ButtonResult.OK);
    }
}
