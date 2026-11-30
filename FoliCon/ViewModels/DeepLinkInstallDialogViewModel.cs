#nullable enable
using System.Security.Cryptography;
using System.Text;
using FoliCon.Models.Themes;
using FoliCon.Modules.Themes;

namespace FoliCon.ViewModels;

/// <summary>
/// ViewModel for the Universal Deeplink Install & Confirmation Dialog.
/// Enforces user confirmation before installing any theme or overlay package.
/// </summary>
public class DeepLinkInstallDialogViewModel : BindableBase, IDialogAware
{
    private const string defaultRepository = "DineshSolanki/FoliCon-Overlays";
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly IThemeStorageService _themeStorage;
    private readonly IThemeParser _themeParser;
    private readonly IThemeRepositoryService _defaultThemes;
    private readonly IOverlayRepositoryService _defaultOverlays;
    private readonly IOverlayProvider _overlayProvider;
    private IThemeRepositoryService? _themes;
    private IOverlayRepositoryService? _overlays;
    private ThemeCatalogEntry? _theme;
    private OverlayCatalogEntry? _overlay;
    private readonly CancellationTokenSource _lifetime = new();
    private long _sizeBytes;
    private string? _statusKey;
    private string? _statusDetail;
    private string _progressStatus = "";
    private LangProvider? _langProvider;

    public DeepLinkInstallDialogViewModel(IThemeStorageService themeStorage, IThemeParser themeParser,
        IThemeRepositoryService themeRepository, IOverlayRepositoryService overlayRepository, IOverlayProvider overlayProvider)
    {
        _themeStorage = themeStorage;
        _themeParser = themeParser;
        _defaultThemes = themeRepository;
        _defaultOverlays = overlayRepository;
        _overlayProvider = overlayProvider;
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
    public string Repository { get; private set => SetProperty(ref field, value); } = "";
    public string SizeDisplay => _sizeBytes <= 0 ? LangProvider.GetLang("PackageUnavailable") :
        _sizeBytes < 1024 ? string.Format(LangProvider.Culture, Lang.OverlaySizeBytes, _sizeBytes) :
        _sizeBytes < 1024 * 1024 ? string.Format(LangProvider.Culture, Lang.OverlaySizeKilobytes, _sizeBytes / 1024.0) :
        string.Format(LangProvider.Culture, Lang.OverlaySizeMegabytes, _sizeBytes / (1024.0 * 1024.0));
    public string StatusMessage => _statusKey == null ? _progressStatus :
        _statusDetail == null ? LangProvider.GetLang(_statusKey) :
        string.Format(LangProvider.Culture, LangProvider.GetLang(_statusKey), _statusDetail);
    public BitmapSource? PreviewImage { get; private set => SetProperty(ref field, value); }
    public bool IsLoading { get; private set => SetProperty(ref field, value); }
    public bool IsPreviewLoading { get; private set => SetProperty(ref field, value); }
    public bool IsResolved { get; private set => SetProperty(ref field, value); }
    public bool IsBusy { get; private set => SetProperty(ref field, value); }
    public bool Installed { get; private set => SetProperty(ref field, value); }
    public bool CanApplyPreview { get; private set => SetProperty(ref field, value); }
    public int Progress { get; private set => SetProperty(ref field, value); }
    public bool IsTheme => TargetType == "Theme";
    public bool IsThirdParty => !string.Equals(Repository, defaultRepository, StringComparison.OrdinalIgnoreCase);
    public string InstallLabel => LangProvider.GetLang(IsTheme ? "PackageInstallTheme" : "PackageInstallOverlay");
    public string TypeDisplay => LangProvider.GetLang(IsTheme ? "Theme" : "Overlay");
    public DelegateCommand InstallCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand OpenRepositoryCommand { get; }
    public DelegateCommand ApplyPreviewCommand { get; }
    public DialogCloseListener RequestClose { get; }
    internal Task? ResolutionTask { get; private set; }
    public bool CanCloseDialog() => !IsBusy;

    public void OnDialogClosed()
    {
        _lifetime.Cancel();
        if (_langProvider != null)
            PropertyChangedEventManager.RemoveHandler(_langProvider, LanguageChanged, "Item[]");
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsBusy && _statusKey == null)
            SetStatus("PackageInstalling");
        RaisePropertyChanged(nameof(Title));
        RaisePropertyChanged(nameof(InstallLabel));
        RaisePropertyChanged(nameof(TypeDisplay));
        RaisePropertyChanged(nameof(SizeDisplay));
        RaisePropertyChanged(nameof(StatusMessage));
    }

    private void SetStatus(string key, string? detail = null)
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
                PropertyChangedEventManager.AddHandler(_langProvider, LanguageChanged, "Item[]");
        }
        RaisePropertyChanged(nameof(IsTheme));
        RaisePropertyChanged(nameof(IsThirdParty));
        RaisePropertyChanged(nameof(InstallLabel));
        RaisePropertyChanged(nameof(Title));
        RaisePropertyChanged(nameof(TypeDisplay));
        ResolutionTask = ResolvePackageAsync();
    }

    internal async Task ResolvePackageAsync()
    {
        IsLoading = true;
        IsResolved = false;
        SetStatus("PackageLoading");
        try
        {
            var root = $"https://raw.githubusercontent.com/{Repository}/main";
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Repository.ToLowerInvariant())));
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FoliCon", "RepositoryCache", hash);
            string preview;
            string baseUrl;
            long size;
            if (IsTheme)
            {
                _themes = IsThirdParty || (_defaultThemes is ThemeRepositoryService &&
                    !string.Equals(_defaultThemes.BaseUrl.TrimEnd('/'), $"{root}/themes", StringComparison.OrdinalIgnoreCase))
                    ? new ThemeRepositoryService(_themeStorage, baseUrl: $"{root}/themes", cacheDirectory: Path.Combine(cache, "themes")) : _defaultThemes;
                var catalog = await _themes.FetchCatalogAsync(_lifetime.Token);
                _lifetime.Token.ThrowIfCancellationRequested();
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
                _overlays = IsThirdParty || (_defaultOverlays is OverlayRepositoryService &&
                    !string.Equals(_defaultOverlays.BaseUrl.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase))
                    ? new OverlayRepositoryService(_overlayProvider, null, Path.Combine(cache, "overlays"), root) : _defaultOverlays;
                var catalog = await _overlays.FetchCatalogAsync(_lifetime.Token);
                _lifetime.Token.ThrowIfCancellationRequested();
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
            SetStatus("PackageReview");
            IsLoading = false;
            await LoadPreviewAsync(baseUrl, preview);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to resolve package {Id} from {Repository}", TargetId, Repository);
            SetStatus("PackageLoadFailed", ex.Message);
        }
        finally { IsLoading = false; }
    }

    private async Task LoadPreviewAsync(string baseUrl, string preview)
    {
        if (string.IsNullOrWhiteSpace(preview)) return;
        IsPreviewLoading = true;
        try
        {
            var uri = new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), preview);
            if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("Preview URL must use HTTPS.");
            using var response = await Services.HttpC.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, _lifetime.Token);
            response.EnsureSuccessStatusCode();
            const int limit = 2 * 1024 * 1024;
            if (response.Content.Headers.ContentLength > limit) throw new InvalidOperationException("Preview image is too large.");
            using var source = await response.Content.ReadAsStreamAsync(_lifetime.Token);
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await source.ReadAsync(buffer, _lifetime.Token)) > 0)
            {
                if (data.Length + count > limit) throw new InvalidOperationException("Preview image is too large.");
                data.Write(buffer, 0, count);
            }
            data.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = data;
            image.EndInit();
            image.Freeze();
            PreviewImage = image;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Logger.Warn(ex, "Failed to load preview for {Id}", TargetId); }
        finally { IsPreviewLoading = false; }
    }

    internal async Task ExecuteInstallAsync()
    {
        if (!IsResolved || IsBusy || Installed) return;
        IsBusy = true;
        Progress = 0;
        SetStatus("PackageInstalling");
        var progress = new Progress<(int Percent, string Status)>(value =>
        {
            if (!IsBusy) return;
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
            if (IsTheme)
                await _themes!.InstallThemeAsync(_theme!, progress, _lifetime.Token);
            else
                await _overlays!.InstallOverlayAsync(_overlay!, progress, _lifetime.Token);
            Progress = 100;
            Installed = true;
            SetStatus(IsTheme ? "PackageThemeInstalled" : "PackageOverlayInstalled");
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
