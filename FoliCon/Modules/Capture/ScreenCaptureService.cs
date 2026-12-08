#nullable enable
using System.IO;
using System.Windows.Media.Imaging;
using FoliCon.Modules.UI;
using Prism.Dialogs;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Window = System.Windows.Window;

namespace FoliCon.Modules.Capture;

/// <summary>
/// Drives the app through its screens in Light and Dark themes and saves each window as a PNG.
/// Triggered by <c>--capture &lt;outputDir&gt;</c>. Produces the files under docs/screenshots.
/// </summary>
[Localizable(false)]
public sealed class ScreenCaptureService(
    IDialogService dialogService,
    FoliCon.Modules.Themes.IThemeStorageService themeStorage,
    FoliCon.Modules.Themes.IThemeParser themeParser)
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>Settle time after a theme switch or dialog open, so bindings, images and animations finish.</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(1500);

    /// <summary>Screens that open without live API objects. File names match docs/screenshots.</summary>
    private static readonly (string File, string Dialog, Func<IDialogParameters>? Params)[] DialogScreens =
    [
        ("02_Previewer", "Previewer", null),
        ("03_OverlayStore", "OverlayStore", null),
        ("04_OverlayDesigner", "OverlayDesigner", null),
        ("05_PosterIconConfig", "PosterIconConfig", null),
        ("06_CustomIconControl", "CustomIcon", null),
        ("07_SubfolderProcessing", "SubfolderProcessingConfig", null),
        ("08_OnboardingWizard", "OnboardingWizard", null),
        ("09_AboutBox", "AboutBox", null),
    ];

    public async Task RunAsync(Window shell, string outputDir)
    {
        var snapshot = MainWindowViewModel.CaptureThemeSnapshot();
        MainWindowViewModel.SuppressThemePersistence = true;
        try
        {
            foreach (var (theme, folder) in new[] { (FoliconThemes.Light, "light"), (FoliconThemes.Dark, "dark") })
            {
                var dir = Path.Combine(outputDir, folder);
                Directory.CreateDirectory(dir);

                MainWindowViewModel.ApplyAppTheme(theme);
                SyncThemeDropdown(shell);
                await Task.Delay(SettleDelay);
                SaveWindow(shell, Path.Combine(dir, "01_MainWindow.png"));

                foreach (var (file, dialog, makeParams) in DialogScreens)
                {
                    await CaptureDialogAsync(dialog, makeParams?.Invoke(), Path.Combine(dir, file + ".png"));
                }

                if (!string.IsNullOrWhiteSpace(CaptureFolder) && shell.DataContext is MainWindowViewModel vm)
                {
                    await CaptureSearchFlowAsync(vm, dir);
                    if (CapturePro)
                    {
                        await CaptureProFlowAsync(vm, dir);
                    }
                }
            }
            if (CaptureThemes)
            {
                await CaptureThemesAsync(shell, outputDir);
            }
            Logger.Info("Screen capture finished: {Dir}", outputDir);
        }
        finally
        {
            MainWindowViewModel.RestoreThemeSnapshot(snapshot);
            SyncThemeDropdown(shell);
            MainWindowViewModel.SuppressThemePersistence = false;
        }
    }

    /// <summary>Points the main window's theme dropdown at the active theme without re-applying or persisting it.</summary>
    private static void SyncThemeDropdown(Window shell)
    {
        if (shell.DataContext is MainWindowViewModel vm)
        {
            vm.SyncSelectedThemeOptionWithActive(MainWindowViewModel.ActiveThemeId);
        }
    }

    private async Task CaptureDialogAsync(string dialogName, IDialogParameters? parameters, string path)
    {
        var before = Application.Current.Windows.OfType<Window>().ToHashSet();
        parameters ??= new DialogParameters();
        // Non-modal so the async capture loop keeps running instead of blocking in a nested message loop.
        parameters.Add(KnownDialogParameters.ShowNonModal, true);

        try
        {
            dialogService.ShowDialog(dialogName, parameters, _ => { });
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Capture: failed to open {Dialog}", dialogName);
            return;
        }

        await Task.Delay(SettleDelay);
        // Any new window: dialogs use HandyWindow, deep-link dialogs use DeepLinkInstallWindow.
        var window = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => !before.Contains(w) && w.IsLoaded);
        if (window == null)
        {
            Logger.Warn("Capture: no window appeared for {Dialog}", dialogName);
            return;
        }
        await WaitForRenderingAsync(window, dialogName);

        try
        {
            SaveWindow(window, path);
        }
        finally
        {
            window.Close();
            await Task.Delay(300);
        }
    }

    /// <summary>Media folder used for the real-search screens (10, 12). Set from --capture-folder.</summary>
    public static string? CaptureFolder { get; set; }

    /// <summary>Also capture Professional mode (11). Requires DeviantArt. Set from --capture-pro.</summary>
    public static bool CapturePro { get; set; }

    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(60);

    private static async Task<HandyWindow?> WaitForWindowAsync<TViewModel>(HashSet<Window> before, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var w = Application.Current.Windows.OfType<HandyWindow>()
                .FirstOrDefault(x => !before.Contains(x) && x.DataContext is TViewModel && x.IsLoaded);
            if (w != null)
            {
                return w;
            }
            await Task.Delay(250);
        }
        return null;
    }

    private static async Task WaitUntilIdleAsync(MainWindowViewModel vm)
    {
        var deadline = DateTime.UtcNow + SearchTimeout;
        while (vm.IsBusy && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250);
        }
    }

    private static HashSet<Window> OpenWindows() => Application.Current.Windows.OfType<Window>().ToHashSet();

    /// <summary>Runs a real Poster-mode search on CaptureFolder and captures Search Result + Poster Picker. Writes no icons.</summary>
    private static async Task CaptureSearchFlowAsync(MainWindowViewModel vm, string dir)
    {
        var originalShowPoster = vm.IsPosterWindowShown;
        try
        {
            vm.SelectedFolder = CaptureFolder!;
            vm.IconModeChangedCommand.Execute("Poster");
            vm.IsPosterWindowShown = true;

            var before = OpenWindows();
            _ = Application.Current.Dispatcher.BeginInvoke(() => vm.SearchAndMakeCommand.Execute());
            var resultWindow = await WaitForWindowAsync<SearchResultViewModel>(before, SearchTimeout);
            if (resultWindow?.DataContext is not SearchResultViewModel srvm)
            {
                Logger.Warn("Capture: Search Result never opened for {Folder}", CaptureFolder);
                return;
            }
            await WaitForRenderingAsync(resultWindow, "SearchResult");
            await Task.Delay(SettleDelay); // poster thumbnails load from the network
            SaveWindow(resultWindow, Path.Combine(dir, "10_SearchResult.png"));

            if (srvm.ResultListViewData.Data.Count > 0)
            {
                srvm.ResultListViewData.SelectedItem = srvm.ResultListViewData.Data[0];
                var beforePicker = OpenWindows();
                // Opens a modal dialog; queue it so this loop isn't blocked inside ShowDialog.
                _ = Application.Current.Dispatcher.BeginInvoke(() => srvm.MouseDoubleClickCommand.Execute(null));
                var picker = await WaitForWindowAsync<PosterPickerViewModel>(beforePicker, SearchTimeout);
                if (picker?.DataContext is PosterPickerViewModel ppvm)
                {
                    await Task.Delay(SettleDelay * 2);
                    await WaitForRenderingAsync(picker, "PosterPicker");
                    SaveWindow(picker, Path.Combine(dir, "12_PosterPicker.png"));
                    ppvm.CancelCommand.Execute();
                    await Task.Delay(300);
                }
                else
                {
                    Logger.Warn("Capture: Poster Picker never opened");
                }
            }

            // Stop the run without picking anything, so nothing is downloaded or written.
            vm.DownloadCancelCommand.Execute();
            srvm.SkipAllCommand.Execute();
            await WaitUntilIdleAsync(vm);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Capture: search flow failed");
        }
        finally
        {
            vm.IsPosterWindowShown = originalShowPoster;
        }
    }

    /// <summary>Runs a Professional-mode search and captures Pro Search Result. Requires DeviantArt.</summary>
    private static async Task CaptureProFlowAsync(MainWindowViewModel vm, string dir)
    {
        try
        {
            vm.SelectedFolder = CaptureFolder!;
            vm.IconModeChangedCommand.Execute("Professional");
            var before = OpenWindows();
            _ = Application.Current.Dispatcher.BeginInvoke(() => vm.SearchAndMakeCommand.Execute());
            var proWindow = await WaitForWindowAsync<ProSearchResultViewModel>(before, SearchTimeout);
            if (proWindow == null)
            {
                Logger.Warn("Capture: Pro Search Result never opened (is DeviantArt connected?)");
                return;
            }
            await Task.Delay(SettleDelay * 2);
            await WaitForRenderingAsync(proWindow, "ProSearchResult");
            SaveWindow(proWindow, Path.Combine(dir, "11_ProSearchResult.png"));
            vm.DownloadCancelCommand.Execute();
            proWindow.Close();
            await WaitUntilIdleAsync(vm);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Capture: professional flow failed");
        }
        finally
        {
            vm.IconModeChangedCommand.Execute("Poster");
        }
    }

    /// <summary>Capture the theming screens (every installed theme, Store, live preview, deep link). Set from --capture-themes.</summary>
    public static bool CaptureThemes { get; set; }

    private async Task CaptureThemesAsync(Window shell, string outputDir)
    {
        var dir = Path.Combine(outputDir, "themes");
        Directory.CreateDirectory(dir);

        // 1. Main window in every installed theme (built-in + community), except System.
        var manifests = themeStorage.GetInstalledThemes()
            .Where(m => !string.Equals(m.Id, "system", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var manifest in manifests)
        {
            try
            {
                MainWindowViewModel.ApplyThemeManifest(manifest, themeParser);
                SyncThemeDropdown(shell);
                await Task.Delay(SettleDelay);
                await WaitForRenderingAsync(shell, manifest.Id);
                SaveWindow(shell, Path.Combine(dir, $"main_{manifest.Id}.png"));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Capture: theme {Id} failed", manifest.Id);
            }
        }

        // 2. Store + live preview, from a Dark baseline.
        MainWindowViewModel.ApplyAppTheme(FoliconThemes.Dark);
        SyncThemeDropdown(shell);
        await Task.Delay(SettleDelay);
        await CaptureStoreAsync(shell, dir);

        // 3. Deep-link theme preview dialog.
        var previewId = manifests.FirstOrDefault(m => string.Equals(m.Id, "love", StringComparison.OrdinalIgnoreCase))?.Id
                        ?? manifests.FirstOrDefault(m => !m.IsBuiltIn)?.Id;
        if (previewId != null)
        {
            var p = new DialogParameters
            {
                { KnownDialogParameters.WindowName, nameof(DeepLinkInstallWindow) },
                { "TargetType", "Theme" },
                { "TargetId", previewId },
                { "IsPreviewOnly", true }
            };
            await CaptureDialogAsync("DeepLinkInstallDialog", p, Path.Combine(dir, "deeplink_theme_preview.png"));
        }
    }

    private async Task CaptureStoreAsync(Window shell, string dir)
    {
        var before = OpenWindows();
        var p = new DialogParameters { { "tab", "themes" }, { KnownDialogParameters.ShowNonModal, true } };
        try
        {
            dialogService.ShowDialog("FoliConStore", p, _ => { });
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Capture: failed to open Store");
            return;
        }

        var window = await WaitForWindowAsync<FoliConStoreViewModel>(before, SearchTimeout);
        if (window?.DataContext is not FoliConStoreViewModel store)
        {
            Logger.Warn("Capture: Store never opened");
            return;
        }

        try
        {
            // Installed cards appear at once; the remote catalog merge has a 5s timeout.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (store.Themes.Count == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(250);
            }
            await Task.Delay(TimeSpan.FromSeconds(6));
            await WaitForRenderingAsync(window, "FoliConStore");
            SaveWindow(window, Path.Combine(dir, "store_themes.png"));

            var card = store.Themes.FirstOrDefault(c => c.CanPreview && string.Equals(c.Id, "love", StringComparison.OrdinalIgnoreCase))
                       ?? store.Themes.FirstOrDefault(c => c.CanPreview && !c.IsBuiltIn);
            if (card != null)
            {
                store.PreviewThemeCommand.Execute(card);
                SyncThemeDropdown(shell);
                await Task.Delay(SettleDelay);
                SaveWindow(window, Path.Combine(dir, $"store_previewing_{card.Id}.png"));
                SaveWindow(shell, Path.Combine(dir, $"main_previewing_{card.Id}.png"));
                store.RevertPreviewCommand.Execute();
                await Task.Delay(300);
            }
        }
        finally
        {
            window.Close();
            await Task.Delay(300);
        }
    }

    /// <summary>Output scale factor (e.g. 2 = 200%). Set from --capture-scale.</summary>
    public static double Scale { get; set; } = 2.0;

    /// <summary>Polls until no "Rendering..." placeholder text remains (max 15s).</summary>
    private static async Task WaitForRenderingAsync(DependencyObject root, string dialogName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && HasPlaceholder(root))
        {
            await Task.Delay(250);
        }
        if (HasPlaceholder(root))
        {
            Logger.Warn("Capture: {Dialog} still rendering after timeout", dialogName);
        }
        await Task.Delay(300);
    }

    private static bool HasPlaceholder(DependencyObject node)
    {
        if (node is TextBlock { IsVisible: true } tb && tb.Text.StartsWith("Rendering", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            if (HasPlaceholder(VisualTreeHelper.GetChild(node, i)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Renders the window at max(Scale, device DPI). Mica is composited by DWM and does not appear in
    /// RenderTargetBitmap, so the themed region brush is painted underneath as an opaque base.
    /// </summary>
    private static void SaveWindow(Window window, string path)
    {
        window.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(window);
        var width = window.ActualWidth;
        var height = window.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            Logger.Warn("Capture: {Path} skipped, window has no size", path);
            return;
        }

        var background = Application.Current.TryFindResource("RegionBrush") as Brush ?? Brushes.White;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var rect = new Rect(0, 0, width, height);
            dc.DrawRectangle(background, null, rect);
            dc.DrawRectangle(new VisualBrush(window) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, rect);
        }

        var scale = Math.Max(Scale, dpi.DpiScaleX);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Logger.Info("Capture: saved {Path}", path);
    }
}
