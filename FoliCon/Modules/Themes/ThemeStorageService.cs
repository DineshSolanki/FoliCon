#nullable enable
using System.IO.Compression;
using System.Security;
using FoliCon.Models.Themes;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace FoliCon.Modules.Themes;

/// <summary>
/// Default implementation of <see cref="IThemeStorageService"/> providing theme directory scanning,
/// packaging, zip-slip defense, deletion, and user customization management.
/// </summary>
public class ThemeStorageService : IThemeStorageService
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private static readonly JsonSerializerOptions WriteIndentedJsonOptions = new() { WriteIndented = true };

    private readonly string _themesDirectory;
    private readonly string _customizationsFilePath;
    private readonly IThemeParser _themeParser;
    private readonly System.Threading.Lock _lock = new();

    private List<ThemeManifest> _userThemes = [];
    private IReadOnlyList<ThemeManifest>? _allThemesCache;
    private Dictionary<string, ThemeManifest>? _themeByIdCache;
    private Dictionary<string, UserThemeCustomization> _customizations = new(StringComparer.OrdinalIgnoreCase);

    public ThemeStorageService(IThemeParser? themeParser = null, string? themesDirectory = null)
    {
        _themeParser = themeParser ?? new HybridThemeParser();
        _themesDirectory = themesDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FoliCon",
            ThemeConstants.ThemesFolder);

        _customizationsFilePath = Path.Combine(_themesDirectory, "user_customizations.json");

        EnsureDirectoryExists(_themesDirectory);
        LoadUserThemes();
        LoadCustomizations();
    }

    public string ThemesDirectory => _themesDirectory;

    public IReadOnlyList<ThemeManifest> GetInstalledThemes()
    {
        lock (_lock)
        {
            if (_allThemesCache != null)
            {
                return _allThemesCache;
            }
            var dict = new Dictionary<string, ThemeManifest>(StringComparer.OrdinalIgnoreCase);

            // 1. Built-in themes (Dark, Light, System, The Butterfly)
            foreach (var b in BuiltInThemes.GetAll())
            {
                dict[b.Id] = b;
            }

            // 2. Community themes installed from the marketplace (fetched at runtime, never shipped with the app)
            foreach (var u in _userThemes)
            {
                dict[u.Id] = u;
            }

            _allThemesCache = dict.Values.ToList().AsReadOnly();

            return _allThemesCache;
        }
    }

    public IReadOnlyList<ThemeManifest> GetUserThemes()
    {
        lock (_lock)
        {
            return _userThemes.AsReadOnly();
        }
    }

    public ThemeManifest? GetThemeById(string themeId)
    {
        if (string.IsNullOrWhiteSpace(themeId))
        {
            return null;
        }

        lock (_lock)
        {
            if (_themeByIdCache == null)
            {
                var all = GetInstalledThemes();
                _themeByIdCache = new Dictionary<string, ThemeManifest>(all.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var manifest in all)
                {
                    _themeByIdCache[manifest.Id] = manifest;
                }
            }

            return _themeByIdCache.GetValueOrDefault(themeId);
        }
    }

    public bool IsThemeInstalled(string themeId) => GetThemeById(themeId) != null;

    public string GetThemeFolderPath(string themeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(themeId);
        return Path.Combine(_themesDirectory, themeId.ToLowerInvariant());
    }

    public async Task<ThemeManifest> InstallThemeFromJsonAsync(string json, byte[]? previewImageBytes = null, string? expectedThemeId = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        var manifest = _themeParser.Parse(json);
        ValidateManifestId(manifest, expectedThemeId);

        var stagingDir = CreateStagingDirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(stagingDir, ThemeConstants.ThemeJsonFileName), json, ct);

            if (previewImageBytes is { Length: > 0 })
            {
                await File.WriteAllBytesAsync(Path.Combine(stagingDir, ThemeConstants.PreviewImageFileName), previewImageBytes, ct);
                manifest.PreviewImageFile = ThemeConstants.PreviewImageFileName;
            }

            ct.ThrowIfCancellationRequested();
            var targetFolder = GetThemeFolderPath(manifest.Id);
            SwapIntoPlace(stagingDir, targetFolder);

            manifest.PackageDirectory = targetFolder;
            manifest.IsBuiltIn = false;
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }

        Refresh();
        Logger.Info("Successfully installed theme '{Id}' ({Name}) from JSON manifest", manifest.Id, manifest.Name);
        return manifest;
    }

    public async Task<ThemeManifest> InstallThemeFromPackageAsync(Stream packageStream, string? expectedThemeId = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packageStream);

        var stagingDir = CreateStagingDirectory();
        try
        {
            await ExtractZipSafelyAsync(packageStream, stagingDir, ct);

            var manifestPath = Path.Combine(stagingDir, ThemeConstants.ThemeJsonFileName);
            if (!File.Exists(manifestPath))
            {
                throw new InvalidDataException("Theme package does not contain a 'theme.json' manifest file.");
            }

            var json = await File.ReadAllTextAsync(manifestPath, ct);
            var manifest = _themeParser.Parse(json);
            ValidateManifestId(manifest, expectedThemeId);

            if (!string.IsNullOrWhiteSpace(manifest.XamlPackageFile))
            {
                var xamlPath = Path.GetFullPath(Path.Combine(stagingDir, manifest.XamlPackageFile));
                if (!IsUnderDirectory(xamlPath, stagingDir) || !File.Exists(xamlPath))
                {
                    throw new FileNotFoundException($"XAML package file '{manifest.XamlPackageFile}' declared in manifest does not exist in package.");
                }

                _themeParser.LoadPackageResourceDictionary(xamlPath);
            }

            ct.ThrowIfCancellationRequested();
            var targetFolder = GetThemeFolderPath(manifest.Id);
            SwapIntoPlace(stagingDir, targetFolder);

            manifest.PackageDirectory = targetFolder;
            manifest.IsBuiltIn = false;

            Refresh();
            Logger.Info("Successfully installed theme package '{Id}' ({Name}) to {Path}", manifest.Id, manifest.Name, targetFolder);
            return manifest;
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private static void ValidateManifestId(ThemeManifest manifest, string? expectedThemeId)
    {
        if (string.IsNullOrWhiteSpace(manifest.Id) || !ThemeConstants.ThemeIdRegex().IsMatch(manifest.Id))
        {
            throw new InvalidDataException($"Theme manifest has an invalid ID '{manifest.Id}'.");
        }

        if (ThemeConstants.BuiltInThemeIds.Contains(manifest.Id))
        {
            throw new InvalidOperationException($"Cannot overwrite built-in theme ID '{manifest.Id}'.");
        }

        if (expectedThemeId != null && !string.Equals(manifest.Id, expectedThemeId, StringComparison.OrdinalIgnoreCase))
        {
            throw new SecurityException($"Downloaded theme manifest ID '{manifest.Id}' does not match the approved catalog entry '{expectedThemeId}'.");
        }
    }

    private string CreateStagingDirectory()
    {
        // Staging lives inside the themes directory so the final swap is a same-volume rename.
        var path = Path.Combine(_themesDirectory, ThemeConstants.TransientFolderPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Atomically replaces <paramref name="targetFolder"/> with <paramref name="stagingDir"/>,
    /// restoring the previous install if the swap fails.
    /// </summary>
    private void SwapIntoPlace(string stagingDir, string targetFolder)
    {
        string? backupDir = null;
        if (Directory.Exists(targetFolder))
        {
            backupDir = Path.Combine(_themesDirectory, ThemeConstants.TransientFolderPrefix + "bak-" + Guid.NewGuid().ToString("N"));
            Directory.Move(targetFolder, backupDir);
        }

        try
        {
            Directory.Move(stagingDir, targetFolder);
        }
        catch
        {
            if (backupDir != null)
            {
                TryDeleteDirectory(targetFolder);
                Directory.Move(backupDir, targetFolder);
            }
            throw;
        }

        if (backupDir != null)
        {
            TryDeleteDirectory(backupDir);
        }
    }

    private static bool IsUnderDirectory(string fullPath, string directory)
    {
        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ExtractZipSafelyAsync(Stream packageStream, string destDir, CancellationToken ct)
    {
        await using var archive = new ZipArchive(packageStream, ZipArchiveMode.Read, leaveOpen: true);

        if (archive.Entries.Count > ThemeConstants.MaxThemePackageEntries)
        {
            throw new InvalidDataException($"Theme package contains too many entries ({archive.Entries.Count} > {ThemeConstants.MaxThemePackageEntries}).");
        }

        long totalWritten = 0;
        var buffer = new byte[81920];

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
            {
                continue;
            }

            var destinationPath = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
            if (!IsUnderDirectory(destinationPath, destDir))
            {
                throw new SecurityException($"Zip Slip vulnerability detected in theme package entry: {entry.FullName}");
            }

            // Declared sizes can lie, so enforce the cap on bytes actually written too.
            if (totalWritten + entry.Length > ThemeConstants.MaxThemeExtractedSizeBytes)
            {
                throw new InvalidDataException("Theme package exceeds the maximum allowed extracted size.");
            }

            totalWritten = await ExtractEntryAsync(entry, destinationPath, buffer, totalWritten, ct);
        }
    }

    private static async Task<long> ExtractEntryAsync(ZipArchiveEntry entry, string destinationPath, byte[] buffer, long totalWritten, CancellationToken ct)
    {
        var entryDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(entryDir))
        {
            EnsureDirectoryExists(entryDir);
        }

        await using var entryStream = await entry.OpenAsync(ct);
        await using var outputStream = File.Create(destinationPath);
        int read;
        while ((read = await entryStream.ReadAsync(buffer, ct)) > 0)
        {
            totalWritten += read;
            if (totalWritten > ThemeConstants.MaxThemeExtractedSizeBytes)
            {
                throw new InvalidDataException("Theme package exceeds the maximum allowed extracted size.");
            }
            await outputStream.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        return totalWritten;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Logger.Trace(ex, "Failed to delete temporary directory '{Path}'", path);
        }
    }

    public async Task<string> ExportThemePackageAsync(string themeId, string destinationZipPath, CancellationToken ct = default)
    {
        var manifest = GetThemeById(themeId)
            ?? throw new DirectoryNotFoundException($"Theme '{themeId}' is not installed.");

        var sourceDir = manifest.PackageDirectory ?? GetThemeFolderPath(themeId);
        if (!Directory.Exists(sourceDir))
        {
            sourceDir = Path.Combine(Path.GetTempPath(), "FoliCon_Export_" + themeId);
            EnsureDirectoryExists(sourceDir);
            var json = JsonSerializer.Serialize(manifest, WriteIndentedJsonOptions);
            await File.WriteAllTextAsync(Path.Combine(sourceDir, ThemeConstants.ThemeJsonFileName), json, ct);
        }

        var destDir = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrEmpty(destDir))
        {
            EnsureDirectoryExists(destDir);
        }

        if (File.Exists(destinationZipPath))
        {
            File.Delete(destinationZipPath);
        }

        await ZipFile.CreateFromDirectoryAsync(sourceDir, destinationZipPath, CompressionLevel.Optimal, includeBaseDirectory: false, ct);
        Logger.Info("Exported theme '{Id}' to package at {Path}", themeId, destinationZipPath);
        return destinationZipPath;
    }

    public async Task<string> ExportThemeVariantAsync(string baseThemeId, UserThemeCustomization customization, string variantId, string variantName, string destinationZipPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(variantName);
        ArgumentNullException.ThrowIfNull(customization);

        var baseManifest = GetThemeById(baseThemeId)
            ?? throw new DirectoryNotFoundException($"Base theme '{baseThemeId}' is not found.");

        var tempDir = Path.Combine(Path.GetTempPath(), "FoliCon_Variant_" + Guid.NewGuid().ToString("N"));
        EnsureDirectoryExists(tempDir);

        try
        {
            // Clone manifest
            var variantManifest = new ThemeManifest
            {
                Id = variantId.ToLowerInvariant().Trim(),
                Name = variantName.Trim(),
                Description = $"Personalized variant based on {baseManifest.Name}.",
                Author = "Custom Variant",
                Version = "1.0.0",
                BaseTheme = baseManifest.BaseTheme,
                Tags = [..baseManifest.Tags, "CustomVariant"],
                Colors = new ThemeColorPalette
                {
                    Background = baseManifest.Colors.Background,
                    CardSurface = baseManifest.Colors.CardSurface,
                    ElevatedSurface = baseManifest.Colors.ElevatedSurface,
                    Primary = !string.IsNullOrEmpty(customization.CustomAccentColor) ? customization.CustomAccentColor : baseManifest.Colors.Primary,
                    PrimaryHover = baseManifest.Colors.PrimaryHover,
                    PrimaryPressed = baseManifest.Colors.PrimaryPressed,
                    Accent = !string.IsNullOrEmpty(customization.CustomAccentColor) ? customization.CustomAccentColor : baseManifest.Colors.Accent,
                    Border = baseManifest.Colors.Border,
                    PrimaryText = baseManifest.Colors.PrimaryText,
                    SecondaryText = baseManifest.Colors.SecondaryText,
                    ThirdText = baseManifest.Colors.ThirdText,
                    Success = baseManifest.Colors.Success,
                    Warning = baseManifest.Colors.Warning,
                    Error = baseManifest.Colors.Error
                },
                Effects = new ThemeEffectsTokens
                {
                    GlowIntensity = (baseManifest.Effects?.GlowIntensity ?? 0.8) * customization.GlowMultiplier,
                    PanelOpacity = customization.PanelOpacity ?? baseManifest.Effects?.PanelOpacity ?? 0.85,
                    BloomRadius = baseManifest.Effects?.BloomRadius ?? 24.0,
                    ShadowDepth = baseManifest.Effects?.ShadowDepth ?? 0.0,
                    VignetteEnabled = baseManifest.Effects?.VignetteEnabled ?? true
                },
                Shapes = baseManifest.Shapes != null ? new ThemeShapesTokens
                {
                    PanelRadius = baseManifest.Shapes.PanelRadius,
                    ButtonRadius = baseManifest.Shapes.ButtonRadius,
                    CardRadius = baseManifest.Shapes.CardRadius
                } : null,
                Assets = new ThemeAssetsTokens
                {
                    BrandingGeometry = baseManifest.Assets?.BrandingGeometry
                }
            };

            // Copy assets or custom wallpaper
            var assetsDir = Path.Combine(tempDir, "Assets");
            EnsureDirectoryExists(assetsDir);

            if (customization.IsWallpaperEnabled && !string.IsNullOrEmpty(customization.CustomWallpaperPath) && File.Exists(customization.CustomWallpaperPath))
            {
                var ext = Path.GetExtension(customization.CustomWallpaperPath);
                var destWallpaper = Path.Combine(assetsDir, "custom_wallpaper" + ext);
                File.Copy(customization.CustomWallpaperPath, destWallpaper, overwrite: true);
                variantManifest.Assets.Wallpaper = "Assets/custom_wallpaper" + ext;
            }
            else if (customization.IsWallpaperEnabled && !string.IsNullOrEmpty(baseManifest.Assets?.Wallpaper))
            {
                variantManifest.Assets.Wallpaper = baseManifest.Assets.Wallpaper;
            }

            var manifestJson = JsonSerializer.Serialize(variantManifest, WriteIndentedJsonOptions);
            await File.WriteAllTextAsync(Path.Combine(tempDir, ThemeConstants.ThemeJsonFileName), manifestJson, ct);

            var destDir = Path.GetDirectoryName(destinationZipPath);
            if (!string.IsNullOrEmpty(destDir))
            {
                EnsureDirectoryExists(destDir);
            }

            if (File.Exists(destinationZipPath))
            {
                File.Delete(destinationZipPath);
            }

            await ZipFile.CreateFromDirectoryAsync(tempDir, destinationZipPath, CompressionLevel.Optimal, includeBaseDirectory: false, ct);
            Logger.Info("Successfully exported custom theme variant '{VariantId}' to {Path}", variantId, destinationZipPath);
            return destinationZipPath;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    public UserThemeCustomization? GetUserCustomization(string themeId)
    {
        if (string.IsNullOrWhiteSpace(themeId))
        {
            return null;
        }

        lock (_lock)
        {
            _customizations.TryGetValue(themeId, out var cust);
            return cust;
        }
    }

    public void SaveUserCustomization(UserThemeCustomization customization)
    {
        ArgumentNullException.ThrowIfNull(customization);
        if (string.IsNullOrWhiteSpace(customization.ThemeId))
        {
            return;
        }

        lock (_lock)
        {
            _customizations[customization.ThemeId] = customization;
            SaveCustomizationsToDisk();
        }
    }

    public void ClearUserCustomization(string themeId)
    {
        if (string.IsNullOrWhiteSpace(themeId))
        {
            return;
        }

        lock (_lock)
        {
            if (_customizations.Remove(themeId))
            {
                SaveCustomizationsToDisk();
            }
        }
    }

    private void LoadCustomizations()
    {
        lock (_lock)
        {
            if (!File.Exists(_customizationsFilePath))
            {
                return;
            }

            try
            {
                var json = File.ReadAllText(_customizationsFilePath);
                var dict = JsonSerializer.Deserialize<Dictionary<string, UserThemeCustomization>>(json);
                if (dict != null)
                {
                    _customizations = new Dictionary<string, UserThemeCustomization>(dict, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Failed to load user theme customizations from {Path}", _customizationsFilePath);
            }
        }
    }

    private void SaveCustomizationsToDisk()
    {
        try
        {
            var json = JsonSerializer.Serialize(_customizations, WriteIndentedJsonOptions);
            File.WriteAllText(_customizationsFilePath, json);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to persist user theme customizations to {Path}", _customizationsFilePath);
        }
    }

    public bool DeleteTheme(string themeId)
    {
        if (string.IsNullOrWhiteSpace(themeId) || ThemeConstants.BuiltInThemeIds.Contains(themeId))
        {
            return false;
        }

        var folder = GetThemeFolderPath(themeId);
        if (!Directory.Exists(folder))
        {
            return false;
        }

        try
        {
            Directory.Delete(folder, recursive: true);
            Refresh();
            Logger.Info("Deleted user theme '{Id}' from {Folder}", themeId, folder);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to delete theme directory {Folder}", folder);
            return false;
        }
    }

    public void Refresh()
    {
        lock (_lock)
        {
            _allThemesCache = null;
            _themeByIdCache = null;
            LoadUserThemes();
        }
    }

    private void LoadUserThemes()
    {
        var list = new List<ThemeManifest>();

        if (!Directory.Exists(_themesDirectory))
        {
            _userThemes = list;
            return;
        }

        var directories = Directory.GetDirectories(_themesDirectory);
        foreach (var dir in directories)
        {
            if (Path.GetFileName(dir).StartsWith(ThemeConstants.TransientFolderPrefix, StringComparison.Ordinal))
            {
                TryDeleteDirectory(dir); // leftover from an interrupted install
                continue;
            }

            var manifestFile = Path.Combine(dir, ThemeConstants.ThemeJsonFileName);
            if (!File.Exists(manifestFile))
            {
                continue;
            }

            try
            {
                var json = File.ReadAllText(manifestFile);
                var manifest = _themeParser.Parse(json);
                manifest.PackageDirectory = dir;
                manifest.IsBuiltIn = false;

                var previewCandidate = manifest.PreviewImageFile ?? manifest.Preview;
                if (string.IsNullOrEmpty(previewCandidate))
                {
                    previewCandidate = HybridThemeParser.ResolveStandardAssetFile(dir, "preview", "backdrop");
                }
                if (!string.IsNullOrEmpty(previewCandidate))
                {
                    manifest.PreviewImageFile = previewCandidate;
                }

                list.Add(manifest);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Failed to load user theme from '{Dir}'", dir);
            }
        }

        _userThemes = list;
    }

    private static void EnsureDirectoryExists(string path)
    {
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }
    }
}
