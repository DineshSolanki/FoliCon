#nullable enable
namespace FoliCon.Modules.Themes;

/// <summary>
/// Constants and regular expressions for the FoliCon community theme system.
/// </summary>
public static partial class ThemeConstants
{
    /// <summary>
    /// Subfolder under %AppData%/FoliCon where user-installed themes are stored.
    /// </summary>
    public static string ThemesFolder => "Themes";

    /// <summary>
    /// File extension for packaged theme archives.
    /// </summary>
    public static string ThemePackageExtension => ".folicontheme";

    /// <summary>
    /// File name of the declarative JSON theme manifest.
    /// </summary>
    public static string ThemeJsonFileName => "theme.json";

    /// <summary>
    /// File name of the optional XAML resource dictionary package.
    /// </summary>
    public static string ThemeXamlFileName => "Theme.xaml";

    /// <summary>
    /// File name of the preview image within a theme folder.
    /// </summary>
    public static string PreviewImageFileName => "preview.png";

    /// <summary>
    /// Master theme catalog file name in the community repository.
    /// </summary>
    public static string CatalogFileName => "catalog.json";

    /// <summary>
    /// Default GitHub repository base URL for the community theme catalog.
    /// </summary>
    public static string DefaultRepoThemesUrl => "https://raw.githubusercontent.com/DineshSolanki/FoliCon-Overlays/main/themes"; // NOSONAR S1075 — intentional catalog base URL constant

    /// <summary>
    /// Maximum allowed theme package size in bytes (10 MB).
    /// </summary>
    public static long MaxThemePackageSizeBytes => 10 * 1024 * 1024;

    /// <summary>
    /// Maximum allowed total uncompressed size of a theme package (50 MB).
    /// </summary>
    public static long MaxThemeExtractedSizeBytes => 50 * 1024 * 1024;

    /// <summary>
    /// Maximum number of entries allowed in a theme package archive.
    /// </summary>
    public static int MaxThemePackageEntries => 512;

    /// <summary>
    /// Maximum allowed size of a downloaded theme manifest (1 MB).
    /// </summary>
    public static long MaxThemeManifestSizeBytes => 1024 * 1024;

    /// <summary>
    /// Maximum allowed size of a downloaded preview image (2 MB).
    /// </summary>
    public static long MaxThemePreviewSizeBytes => 2 * 1024 * 1024;

    /// <summary>
    /// Prefix for transient staging/backup folders inside the themes directory; such folders are never treated as installed themes.
    /// </summary>
    public static string TransientFolderPrefix => ".staging-";

    /// <summary>
    /// Regex verifying valid hex color strings: #RGB, #ARGB, #RRGGBB, #AARRGGBB.
    /// </summary>
    [GeneratedRegex(@"^#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.CultureInvariant)]
    public static partial Regex HexColorRegex();

    /// <summary>
    /// Regex verifying theme IDs: lower-case alphanumeric with hyphens (e.g. "cyberpunk-2077").
    /// </summary>
    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    public static partial Regex ThemeIdRegex();

    /// <summary>
    /// Set of built-in theme IDs that cannot be deleted or uninstalled.
    /// </summary>
    public static readonly HashSet<string> BuiltInThemeIds =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "light",
        "dark",
        "system",
        "the-butterfly"
    ];
}
