#nullable enable
using FoliCon.Modules.IPC;
using FoliCon.Modules.Protocol;
using FoliCon.Modules.Themes;
using Prism.Ioc;
using JsonException = System.Text.Json.JsonException;
using JsonSerializer = System.Text.Json.JsonSerializer;
using Window = System.Windows.Window;

namespace FoliCon;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
[Localizable(false)]
public partial class App
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly TaskCompletionSource _deepLinkDispatcherReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SingleInstanceIpcService? _ipcService;

    protected override Window CreateShell()
    {
        // Ensure GlobalVariables uses the DI-registered singleton (not a separate instance)
        GlobalVariables.SetOverlayProvider(Container.Resolve<IOverlayProvider>());

        var shell = Container.Resolve<MainWindow>();

        // Fire-and-forget overlay update check on app start
        _ = CheckOverlayUpdatesAsync();

        return shell;
    }

    private async Task CheckOverlayUpdatesAsync()
    {
        try
        {
            var checker = Container.Resolve<OverlayUpdateChecker>();
            await checker.CheckForUpdatesAsync();
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Overlay update check failed during startup");
        }
    }

    public App()
    {
        LogManager.Configuration = LogUtils.GetNLogConfig();
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        GlobalDataHelper.Load<AppConfig>();
        Logger.Info("FoliCon Initialized");
        AppDomain.CurrentDomain.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", TimeSpan.FromMilliseconds(1000));
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _ipcService = new SingleInstanceIpcService();
        if (!_ipcService.CheckIsFirstInstance())
        {
            Logger.Info("Secondary FoliCon instance detected. Forwarding arguments to running instance...");
            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
            if (!_ipcService.SendArgsToFirstInstanceAsync(args).GetAwaiter().GetResult())
            {
                System.Windows.MessageBox.Show(
                    LangProvider.GetLang("PackageIpcFailed"),
                    "FoliCon", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            _ipcService.Dispose();
            Environment.Exit(0);
            return;
        }

        // Listen while Prism initializes the shell. Dispatch on the UI thread once startup finishes.
        _ipcService.StartServer(ReceiveForwardedArguments);
        base.OnStartup(e);
        _deepLinkDispatcherReady.TrySetResult();
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();

        // Ensure folicon:// protocol scheme is registered in HKCU.
        try
        {
            var protocolService = Container.Resolve<IProtocolRegistrationService>();
            if (!protocolService.IsRegistered())
            {
                protocolService.RegisterProtocol();
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to verify or register folicon:// protocol handler");
        }

        // Process the initial deep link if one launched this instance.
        try
        {
            var cmdArgs = ProcessUtils.GetCmdArgs();
            if (cmdArgs.TryGetValue("capture", out var captureDir))
            {
                if (cmdArgs.TryGetValue("capture-scale", out var scaleText)
                    && double.TryParse(scaleText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale)
                    && scale is > 0 and <= 4)
                {
                    Modules.Capture.ScreenCaptureService.Scale = scale;
                }
                if (cmdArgs.TryGetValue("capture-folder", out var captureFolder) && Directory.Exists(captureFolder))
                {
                    Modules.Capture.ScreenCaptureService.CaptureFolder = captureFolder;
                }
                Modules.Capture.ScreenCaptureService.CapturePro = cmdArgs.ContainsKey("capture-pro");
                Modules.Capture.ScreenCaptureService.CaptureThemes = cmdArgs.ContainsKey("capture-themes");
                StartScreenCapture(captureDir);
                return;
            }
            if (cmdArgs.TryGetValue("deeplink", out var deeplink))
            {
                QueueDeepLink(deeplink);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to process initial deeplink argument");
        }
    }

    private void StartScreenCapture(string captureDir)
    {
        var outputDir = captureDir == "true"
            ? Path.Combine(Environment.CurrentDirectory, "docs", "screenshots")
            : Path.GetFullPath(captureDir);

        _ = Dispatcher.BeginInvoke(async () =>
        {
            var exitCode = 0;
            try
            {
                var shell = MainWindow ?? throw new InvalidOperationException("Shell window not created");
                await Container.Resolve<Modules.Capture.ScreenCaptureService>().RunAsync(shell, outputDir);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Screen capture failed");
                exitCode = 1;
            }
            Shutdown(exitCode);
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void ReceiveForwardedArguments(string jsonArgs)
    {
        try
        {
            var args = JsonSerializer.Deserialize<string[]>(jsonArgs);
            if (args == null)
            {
                return;
            }

            foreach (var arg in args)
            {
                if (arg?.StartsWith("folicon://", StringComparison.OrdinalIgnoreCase) == true)
                {
                    QueueDeepLink(arg);
                }
            }
        }
        catch (JsonException ex)
        {
            Logger.Warn(ex, "Failed to parse forwarded command-line arguments");
        }
    }

    private void QueueDeepLink(string uri)
    {
        _ = Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await _deepLinkDispatcherReady.Task;
                var dispatcher = Container.Resolve<IDeepLinkDispatcher>();
                var request = dispatcher.Parse(uri);
                if (!await dispatcher.DispatchAsync(request, Container.Resolve<IDialogService>()))
                {
                    System.Windows.MessageBox.Show(LangProvider.GetLang("PackageInvalidLink"),
                        "FoliCon", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to open FoliCon deeplink");
                System.Windows.MessageBox.Show(LangProvider.GetLang("PackageOpenLinkFailed"),
                    "FoliCon", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _ipcService?.Dispose();
        LogManager.Shutdown();
        LogUtils.ShutdownSentry();
        Modules.Connectors.DeclarativeConnectorTransport.CleanUpPreviews();
        base.OnExit(e);
    }

    protected override void RegisterTypes(IContainerRegistry containerRegistry)
    {
        containerRegistry.RegisterDialog<DialogControl, DialogControlViewModel>("MessageBox");
        containerRegistry.RegisterDialog<SearchResult, SearchResultViewModel>("SearchResult");
        containerRegistry.RegisterDialog<ProSearchResult, ProSearchResultViewModel>("ProSearchResult");
        containerRegistry.RegisterDialog<CustomIconControl, CustomIconControlViewModel>("CustomIcon");
        containerRegistry.RegisterDialog<PosterIconConfig, PosterIconConfigViewModel>("PosterIconConfig");
        containerRegistry.RegisterDialog<SubfolderProcessing, SubfolderProcessingViewModel>("SubfolderProcessingConfig");
        containerRegistry.RegisterDialog<ManualExplorer, ManualExplorerViewModel>("ManualExplorer");
        containerRegistry.RegisterDialog<AboutBox, AboutBoxViewModel>("AboutBox");
        containerRegistry.RegisterDialog<PosterPicker, PosterPickerViewModel>("PosterPicker");
        containerRegistry.RegisterDialog<Previewer, PreviewerViewModel>("Previewer");
        containerRegistry.RegisterDialog<OnboardingWizard, OnboardingWizardViewModel>("OnboardingWizard");
        containerRegistry.RegisterDialogWindow<HandyWindow>();
        containerRegistry.RegisterDialogWindow<DeepLinkInstallWindow>(nameof(DeepLinkInstallWindow));

        // Custom Community Theme system
        containerRegistry.RegisterSingleton<IThemeParser, HybridThemeParser>();
        containerRegistry.RegisterSingleton<IThemeStorageService, ThemeStorageService>();
        containerRegistry.RegisterSingleton<IThemeRepositoryService, ThemeRepositoryService>();

        // Universal Deeplink & Single-Instance IPC system
        containerRegistry.RegisterSingleton<ISingleInstanceIpcService, SingleInstanceIpcService>();
        containerRegistry.RegisterSingleton<IProtocolRegistrationService, ProtocolRegistrationService>();
        containerRegistry.RegisterSingleton<IDeepLinkDispatcher, DeepLinkDispatcher>();
        containerRegistry.RegisterDialog<DeepLinkInstallDialog, DeepLinkInstallDialogViewModel>("DeepLinkInstallDialog");

        // Overlay & Unified Community Store plugin system
        containerRegistry.RegisterSingleton<IOverlayProvider, OverlayProvider>();
        containerRegistry.RegisterSingleton<IOverlayRepositoryService, OverlayRepositoryService>();
        containerRegistry.RegisterSingleton<OverlayUpdateChecker>();
        containerRegistry.RegisterDialog<FoliConStore, FoliConStoreViewModel>("FoliConStore");
        containerRegistry.RegisterDialog<OverlayStore, OverlayStoreViewModel>("OverlayStore");
        containerRegistry.RegisterDialog<OverlayDesigner, OverlayDesignerViewModel>("OverlayDesigner");
    }

    private static void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Logger.Fatal(e.Exception, "Unhandled exception caught by DispatcherUnhandledException handler");

        // If you want to avoid the application from crashing:
        e.Handled = true;
    }
}
