#nullable enable
using FoliCon.Models.Themes;
using FoliCon.Modules.Themes;
using Color = System.Windows.Media.Color;

namespace FoliCon.ViewModels;

/// <summary>
/// ViewModel representing a single theme card in the Unified Store or Theme Picker.
/// Displays live color swatch pills, metadata, and install/preview actions.
/// </summary>
public class ThemeCardViewModel : BindableBase
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    public ThemeCatalogEntry? CatalogEntry { get; set; }
    public ThemeManifest? InstalledManifest { get; set; }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public string Author { get; }
    public string Version { get; }
    public string BaseTheme { get; }
    public List<string> Tags { get; }
    public double Rating { get; }
    public int Downloads { get; }
    public bool IsBuiltIn { get; }

    // Color Swatches for Palette Visualization
    public SolidColorBrush SwatchBackground { get; }
    public SolidColorBrush SwatchCard { get; }
    public SolidColorBrush SwatchPrimary { get; }
    public SolidColorBrush SwatchAccent { get; }
    public SolidColorBrush SwatchText { get; }

    public ThemeCardViewModel(ThemeManifest manifest, bool isInstalled = true, bool isUpdateAvailable = false, string? availableVersion = null)
    {
        InstalledManifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        Id = manifest.Id;
        Name = manifest.Name;
        Description = manifest.Description;
        Author = manifest.Author;
        Version = manifest.Version;
        BaseTheme = manifest.BaseTheme;
        Tags = manifest.Tags ?? [];
        IsBuiltIn = manifest.IsBuiltIn;
        Rating = 5.0;
        Downloads = 0;

        IsInstalled = isInstalled;
        IsUpdateAvailable = isUpdateAvailable;
        AvailableVersion = availableVersion;

        var (bg, card, primary, accent, text) = ExtractSwatches(manifest.Colors, manifest.IsDark);
        SwatchBackground = bg;
        SwatchCard = card;
        SwatchPrimary = primary;
        SwatchAccent = accent;
        SwatchText = text;

        LoadLocalPreviewImage(manifest);
    }

    public ThemeCardViewModel(ThemeCatalogEntry entry, bool isInstalled, bool isUpdateAvailable, string? installedVersion = null)
    {
        CatalogEntry = entry ?? throw new ArgumentNullException(nameof(entry));
        Id = entry.Id;
        Name = entry.Name;
        Description = entry.Description;
        Author = entry.Author;
        Version = entry.Version;
        BaseTheme = entry.BaseTheme;
        Tags = entry.Tags ?? [];
        IsBuiltIn = ThemeConstants.BuiltInThemeIds.Contains(entry.Id);
        Rating = entry.Rating;
        Downloads = entry.Downloads;

        IsInstalled = isInstalled;
        IsUpdateAvailable = isUpdateAvailable;
        InstalledVersion = installedVersion;
        AvailableVersion = entry.Version;
        SizeBytes = entry.SizeBytes;

        var isDark = !string.Equals(entry.BaseTheme, "Light", StringComparison.OrdinalIgnoreCase);
        var (bg, card, primary, accent, text) = ExtractSwatches(entry.Palette, isDark);
        SwatchBackground = bg;
        SwatchCard = card;
        SwatchPrimary = primary;
        SwatchAccent = accent;
        SwatchText = text;

        LoadCatalogPreviewImage(entry);
    }

    #region State Properties

    public bool CanUninstall => IsInstalled && !IsBuiltIn;
    public bool CanPreview => IsInstalled && !IsActive;

    public long SizeBytes
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(FormattedSize));
                RaisePropertyChanged(nameof(AuthorWithSize));
            }
        }
    }

    public string FormattedSize => FormatSize(SizeBytes);
    public string AuthorWithSize => string.IsNullOrEmpty(FormattedSize) ? string.Format(Lang.ThemeStoreByAuthorFormat, Author) : string.Format(Lang.ThemeStoreByAuthorSizeFormat, Author, FormattedSize);

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return string.Empty;
        }
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }
        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:F0} KB";
        }
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    public bool IsInstalled
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(CanUninstall));
                RaisePropertyChanged(nameof(CanPreview));
            }
        }
    }

    public bool IsActive
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(CanPreview));
            }
        }
    }

    public bool IsPreviewing
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool IsUpdateAvailable
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string? InstalledVersion
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string? AvailableVersion
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool IsLoading
    {
        get;
        set => SetProperty(ref field, value);
    }

    public int ProgressPercentage
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string? OperationMessage
    {
        get;
        set => SetProperty(ref field, value);
    }

    public BitmapSource? PreviewImage
    {
        get;
        set => SetProperty(ref field, value);
    }

    #endregion

    private void LoadLocalPreviewImage(ThemeManifest manifest)
    {
        var previewCandidate = ResolvePreviewCandidate(manifest);
        if (string.IsNullOrEmpty(previewCandidate))
        {
            return;
        }

        try
        {
            var uri = ResolveLocalPreviewUri(manifest, previewCandidate);
            if (uri != null)
            {
                PreviewImage = LoadFrozenBitmap(uri);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to load preview image for theme '{Id}'", manifest.Id);
        }
    }

    private static string? ResolvePreviewCandidate(ThemeManifest manifest)
    {
        var previewCandidate = manifest.PreviewImageFile ?? manifest.Preview ?? manifest.Assets?.Wallpaper ?? manifest.Assets?.Backdrop;

        if (string.IsNullOrEmpty(previewCandidate) && !string.IsNullOrEmpty(manifest.PackageDirectory))
        {
            previewCandidate = HybridThemeParser.ResolveStandardAssetFile(manifest.PackageDirectory, "preview", "backdrop");
        }

        if (string.IsNullOrEmpty(previewCandidate))
        {
            var appDataThemesDir = GetAppDataThemeDir(manifest.Id);
            previewCandidate = HybridThemeParser.ResolveStandardAssetFile(appDataThemesDir, "preview", "backdrop");
        }

        return previewCandidate;
    }

    private static Uri? ResolveLocalPreviewUri(ThemeManifest manifest, string previewCandidate)
    {
        if (previewCandidate.StartsWith("pack://", StringComparison.OrdinalIgnoreCase))
        {
            return new Uri(previewCandidate, UriKind.Absolute);
        }

        if (!string.IsNullOrEmpty(manifest.PackageDirectory))
        {
            var fullPath = Path.Combine(manifest.PackageDirectory, previewCandidate);
            if (File.Exists(fullPath))
            {
                return new Uri(fullPath, UriKind.Absolute);
            }
        }

        var appDataFullPath = Path.Combine(GetAppDataThemeDir(manifest.Id), previewCandidate);
        if (File.Exists(appDataFullPath))
        {
            return new Uri(appDataFullPath, UriKind.Absolute);
        }

        var resourceUri = $"pack://application:,,,/FoliCon;component/Resources/Themes/{Path.GetFileName(previewCandidate)}";
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri(resourceUri, UriKind.Absolute));
            if (streamInfo != null)
            {
                return new Uri(resourceUri, UriKind.Absolute);
            }
        }
        catch (Exception ex)
        {
            Logger.Trace(ex, "Pack URI for preview image not found, skipping resource stream fallback");
        }

        return null;
    }

    private static string GetAppDataThemeDir(string themeId) =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FoliCon",
            ThemeConstants.ThemesFolder,
            themeId.ToLowerInvariant());

    private static BitmapImage LoadFrozenBitmap(Uri uri)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = uri;
        bitmap.EndInit();
        // Remote images download asynchronously and cannot be frozen until complete.
        if (bitmap.CanFreeze)
        {
            bitmap.Freeze();
        }
        return bitmap;
    }

    private void LoadCatalogPreviewImage(ThemeCatalogEntry entry)
    {
        if (string.IsNullOrEmpty(entry.PreviewUrl))
        {
            return;
        }

        try
        {
            Uri? uri = null;
            if (entry.PreviewUrl.StartsWith("pack://", StringComparison.OrdinalIgnoreCase))
            {
                uri = new Uri(entry.PreviewUrl, UriKind.Absolute);
            }
            else if (Uri.TryCreate(entry.PreviewUrl, UriKind.Absolute, out var absUri))
            {
                uri = absUri;
            }
            else
            {
                var fullPath = Path.Combine(GetAppDataThemeDir(entry.Id), entry.PreviewUrl);
                if (File.Exists(fullPath))
                {
                    uri = new Uri(fullPath, UriKind.Absolute);
                }
            }

            if (uri != null)
            {
                PreviewImage = LoadFrozenBitmap(uri);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to load catalog preview image for theme '{Id}'", entry.Id);
        }
    }

    private static (SolidColorBrush bg, SolidColorBrush card, SolidColorBrush primary, SolidColorBrush accent, SolidColorBrush text)
        ExtractSwatches(ThemeColorPalette? palette, bool isDark)
    {
        var defaultBg = isDark ? Color.FromRgb(0x14, 0x14, 0x14) : Color.FromRgb(0xF8, 0xF9, 0xFA);
        var defaultCard = isDark ? Color.FromRgb(0x1E, 0x1E, 0x1E) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        var defaultPrimary = Color.FromRgb(0x3B, 0x82, 0xF6);
        var defaultAccent = Color.FromRgb(0x60, 0xA5, 0xFA);
        var defaultText = isDark ? Color.FromRgb(0xF8, 0xFA, 0xFC) : Color.FromRgb(0x0F, 0x17, 0x2A);

        if (palette == null)
        {
            return (Freeze(defaultBg), Freeze(defaultCard), Freeze(defaultPrimary), Freeze(defaultAccent), Freeze(defaultText));
        }

        var bg = TryParseColor(palette.Background, defaultBg);
        var card = TryParseColor(palette.CardSurface, defaultCard);
        var primary = TryParseColor(palette.Primary, defaultPrimary);
        var accent = TryParseColor(palette.Accent, defaultAccent);
        var text = TryParseColor(palette.PrimaryText, defaultText);

        return (Freeze(bg), Freeze(card), Freeze(primary), Freeze(accent), Freeze(text));
    }

    private static Color TryParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }
        try
        {
            var clean = hex.Trim().TrimStart('#');
            if (clean.Length == 6)
            {
                return Color.FromRgb(
                    Convert.ToByte(clean[..2], 16),
                    Convert.ToByte(clean.Substring(2, 2), 16),
                    Convert.ToByte(clean.Substring(4, 2), 16));
            }
            if (clean.Length == 8)
            {
                return Color.FromArgb(
                    Convert.ToByte(clean[..2], 16),
                    Convert.ToByte(clean.Substring(2, 2), 16),
                    Convert.ToByte(clean.Substring(4, 2), 16),
                    Convert.ToByte(clean.Substring(6, 2), 16));
            }
        }
        catch
        {
            // fallback on format exception
        }
        return fallback;
    }

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
