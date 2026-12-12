#nullable enable
using System.Security;
using System.Windows.Markup;
using System.Windows.Media.Effects;
using System.Xml;
using FoliCon.Models.Themes;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using JsonException = System.Text.Json.JsonException;
using JsonSerializer = System.Text.Json.JsonSerializer;
using Point = System.Windows.Point;

namespace FoliCon.Modules.Themes;

/// <summary>
/// Hybrid theme parser capable of parsing declarative JSON manifests,
/// synthesizing frozen WPF ResourceDictionaries, sandboxing XAML packages,
/// and composably layering user customizations.
/// </summary>
public class HybridThemeParser : IThemeParser
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public ThemeValidationResult Validate(string json)
    {
        var result = new ThemeValidationResult();

        if (string.IsNullOrWhiteSpace(json))
        {
            result.Errors.Add("Theme manifest JSON is empty or whitespace.");
            return result;
        }

        ThemeManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ThemeManifest>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            result.Errors.Add($"Invalid JSON syntax: {ex.Message}");
            return result;
        }

        if (manifest == null)
        {
            result.Errors.Add("Failed to deserialize theme manifest.");
            return result;
        }

        ValidateMetadata(result, manifest);
        ValidateColors(result, manifest);
        ValidateMaterials(result, manifest);
        ValidateEffects(result, manifest);
        ValidateShapesAndAssets(result, manifest);

        // Validate XamlPackageFile path safety
        if (!string.IsNullOrWhiteSpace(manifest.XamlPackageFile) &&
            (manifest.XamlPackageFile.Contains("..") || Path.IsPathRooted(manifest.XamlPackageFile)))
        {
            result.Errors.Add("xamlPackageFile must be a relative file name within the package root and cannot contain path traversal sequences ('..').");
        }

        return result;
    }

    private static void ValidateMetadata(ThemeValidationResult result, ThemeManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.Id))
        {
            result.Errors.Add("Theme manifest must contain an 'id'.");
        }
        else if (!ThemeConstants.ThemeIdRegex().IsMatch(manifest.Id))
        {
            result.Errors.Add($"Theme ID '{manifest.Id}' is invalid. IDs must use lowercase alphanumeric characters and hyphens only (e.g. 'cyberpunk-2077').");
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            result.Errors.Add("Theme manifest must contain a 'name'.");
        }

        if (!string.Equals(manifest.BaseTheme, "Dark", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(manifest.BaseTheme, "Light", StringComparison.OrdinalIgnoreCase))
        {
            result.Warnings.Add($"Unrecognized baseTheme '{manifest.BaseTheme}'. Defaulting to 'Dark'.");
        }
    }

    private static void ValidateColors(ThemeValidationResult result, ThemeManifest manifest)
    {
        ValidateColorToken(result, "colors.background", manifest.Colors?.Background, isRequired: true);
        ValidateColorToken(result, "colors.cardSurface", manifest.Colors?.CardSurface, isRequired: true);
        ValidateColorToken(result, "colors.primary", manifest.Colors?.Primary, isRequired: true);
        ValidateColorToken(result, "colors.border", manifest.Colors?.Border, isRequired: true);
        ValidateColorToken(result, "colors.primaryText", manifest.Colors?.PrimaryText, isRequired: true);

        if (manifest.Colors == null)
        {
            return;
        }

        ValidateColorToken(result, "colors.elevatedSurface", manifest.Colors.ElevatedSurface, isRequired: false);
        ValidateColorToken(result, "colors.primaryHover", manifest.Colors.PrimaryHover, isRequired: false);
        ValidateColorToken(result, "colors.primaryPressed", manifest.Colors.PrimaryPressed, isRequired: false);
        ValidateColorToken(result, "colors.accent", manifest.Colors.Accent, isRequired: false);
        ValidateColorToken(result, "colors.secondaryText", manifest.Colors.SecondaryText, isRequired: false);
        ValidateColorToken(result, "colors.thirdText", manifest.Colors.ThirdText, isRequired: false);
        ValidateColorToken(result, "colors.success", manifest.Colors.Success, isRequired: false);
        ValidateColorToken(result, "colors.warning", manifest.Colors.Warning, isRequired: false);
        ValidateColorToken(result, "colors.error", manifest.Colors.Error, isRequired: false);
    }

    private static void ValidateMaterials(ThemeValidationResult result, ThemeManifest manifest)
    {
        if (manifest.Materials == null)
        {
            return;
        }

        if (manifest.Materials.BackdropOpacity is < 0.0 or > 1.0)
        {
            result.Warnings.Add("materials.backdropOpacity must be between 0.0 and 1.0.");
        }

        if (!string.IsNullOrEmpty(manifest.Materials.BackdropColor))
        {
            ValidateColorToken(result, "materials.backdropColor", manifest.Materials.BackdropColor, isRequired: false);
        }

        ValidateGradient(result, "materials.heroCardGradient", manifest.Materials.HeroCardGradient);
        ValidateGradient(result, "materials.heroCardBorder", manifest.Materials.HeroCardBorder);
        ValidateGradient(result, "materials.primaryActionGradient", manifest.Materials.PrimaryActionGradient);
        ValidateGradient(result, "materials.headerGradient", manifest.Materials.HeaderGradient);
        ValidateGradient(result, "materials.cardBorderGradient", manifest.Materials.CardBorderGradient);
        ValidateGradient(result, "materials.folderBadgeGradient", manifest.Materials.FolderBadgeGradient);
    }

    private static void ValidateEffects(ThemeValidationResult result, ThemeManifest manifest)
    {
        if (manifest.Effects == null)
        {
            return;
        }

        if (manifest.Effects.GlowIntensity is < 0.0 or > 2.0)
        {
            result.Warnings.Add("effects.glowIntensity should be between 0.0 and 2.0.");
        }
        if (manifest.Effects.PanelOpacity is < 0.0 or > 1.0)
        {
            result.Warnings.Add("effects.panelOpacity should be between 0.0 and 1.0.");
        }
        if (manifest.Effects.BloomRadius < 0.0)
        {
            result.Warnings.Add("effects.bloomRadius should be non-negative.");
        }
    }

    private static void ValidateShapesAndAssets(ThemeValidationResult result, ThemeManifest manifest)
    {
        if (manifest.Shapes != null &&
            (manifest.Shapes.PanelRadius < 0.0 || manifest.Shapes.ButtonRadius < 0.0 || manifest.Shapes.CardRadius < 0.0))
        {
            result.Warnings.Add("shapes corner radii should be non-negative.");
        }

        if (manifest.Assets != null)
        {
            ValidateAssetPath(result, "assets.wallpaper", manifest.Assets.Wallpaper);
            ValidateAssetPath(result, "assets.movieCard", manifest.Assets.MovieCard);
            ValidateAssetPath(result, "assets.tvCard", manifest.Assets.TvCard);
            ValidateAssetPath(result, "assets.gameCard", manifest.Assets.GameCard);
            ValidateAssetPath(result, "assets.autoCard", manifest.Assets.AutoCard);
        }
    }

    private static void ValidateAssetPath(ThemeValidationResult result, string propertyName, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        if (path.StartsWith("pack://", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (path.Contains(".."))
        {
            result.Errors.Add($"{propertyName} cannot contain path traversal sequences ('..').");
        }
    }

    public ThemeManifest Parse(string json)
    {
        var validation = Validate(json);
        if (!validation.IsValid)
        {
            throw new InvalidDataException($"Theme manifest validation failed:\n{string.Join("\n", validation.Errors)}");
        }

        var manifest = JsonSerializer.Deserialize<ThemeManifest>(json, JsonOptions)!;
        return manifest;
    }

    public ResourceDictionary SynthesizeResourceDictionary(ThemeManifest manifest, UserThemeCustomization? customization = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var dict = new ResourceDictionary();

        var palette = SynthesizeColorsAndBrushes(dict, manifest, customization);
        SynthesizeGradients(dict, manifest.Materials, palette);
        SynthesizeEffects(dict, manifest.Effects, customization, palette.Primary, palette.PrimaryLight);
        SynthesizeShapes(dict, manifest.Shapes);
        SynthesizeAssetsAndVignette(dict, manifest, customization, palette.Background);
        SynthesizeGeometryTokens(dict, manifest.Assets);

        return dict;
    }

    private readonly record struct ResolvedPalette(
        Color Background,
        Color Card,
        Color Primary,
        Color PrimaryDark,
        Color PrimaryLight,
        Color Border);

    private static ResolvedPalette SynthesizeColorsAndBrushes(
        ResourceDictionary dict,
        ThemeManifest manifest,
        UserThemeCustomization? customization)
    {
        var colors = manifest.Colors ?? new ThemeColorPalette();
        var materials = manifest.Materials;
        var effects = manifest.Effects;

        var bgColor = ParseColor(colors.Background, Color.FromRgb(0x14, 0x14, 0x14));
        var cardColor = ParseColor(colors.CardSurface, Color.FromRgb(0x1E, 0x1E, 0x1E));
        var elevatedColor = ParseColor(colors.ElevatedSurface, AdjustBrightness(cardColor, 1.15f));

        var primaryColor = !string.IsNullOrEmpty(customization?.CustomAccentColor)
            ? ParseColor(customization.CustomAccentColor, Color.FromRgb(0x3B, 0x82, 0xF6))
            : ParseColor(colors.Primary, Color.FromRgb(0x3B, 0x82, 0xF6));

        var primaryDark = ParseColor(colors.PrimaryPressed, AdjustBrightness(primaryColor, 0.8f));
        var primaryLight = ParseColor(colors.PrimaryHover, AdjustBrightness(primaryColor, 1.2f));
        var accentColor = !string.IsNullOrEmpty(customization?.CustomAccentColor)
            ? primaryColor
            : ParseColor(colors.Accent, primaryLight);

        var borderColor = ParseColor(colors.Border, Color.FromRgb(0x38, 0x38, 0x38));
        var primaryTextColor = ParseColor(colors.PrimaryText, Color.FromRgb(0xF8, 0xFA, 0xFC));
        var secondaryTextColor = ParseColor(colors.SecondaryText, WithAlpha(primaryTextColor, 0xB3));
        var thirdTextColor = ParseColor(colors.ThirdText, WithAlpha(primaryTextColor, 0x80));

        var successColor = ParseColor(colors.Success, Color.FromRgb(0x10, 0xB9, 0x81));
        var warningColor = ParseColor(colors.Warning, Color.FromRgb(0xF5, 0x9E, 0x0B));
        var dangerColor = ParseColor(colors.Error, Color.FromRgb(0xEF, 0x44, 0x44));

        dict["BackgroundColor"] = bgColor;
        dict["PrimaryColor"] = primaryColor;
        dict["DarkPrimaryColor"] = primaryDark;
        dict["LightPrimaryColor"] = primaryLight;
        dict["AccentColor"] = accentColor;
        dict["CardSurfaceColor"] = cardColor;
        dict["ElevatedSurfaceColor"] = elevatedColor;
        dict["BorderColor"] = borderColor;
        dict["PrimaryTextColor"] = primaryTextColor;
        dict["SecondaryTextColor"] = secondaryTextColor;
        dict["ThirdTextColor"] = thirdTextColor;
        dict["SuccessColor"] = successColor;
        dict["WarningColor"] = warningColor;
        dict["DangerColor"] = dangerColor;

        dict["RegionColor"] = bgColor;
        dict["SecondaryRegionColor"] = cardColor;
        dict["ThirdRegionColor"] = elevatedColor;

        dict["PrimaryBrush"] = CreateFrozenBrush(primaryColor);
        dict["DarkPrimaryBrush"] = CreateFrozenBrush(primaryDark);
        dict["LightPrimaryBrush"] = CreateFrozenBrush(primaryLight);
        dict["AccentBrush"] = CreateFrozenBrush(accentColor);
        dict["RegionBrush"] = CreateFrozenBrush(bgColor);
        dict["SecondaryRegionBrush"] = CreateFrozenBrush(cardColor);
        dict["ThirdRegionBrush"] = CreateFrozenBrush(elevatedColor);
        dict["ThirdlyRegionBrush"] = CreateFrozenBrush(elevatedColor);
        dict["BorderBrush"] = CreateFrozenBrush(borderColor);
        dict["PrimaryTextBrush"] = CreateFrozenBrush(primaryTextColor);
        dict["SecondaryTextBrush"] = CreateFrozenBrush(secondaryTextColor);
        dict["ThirdTextBrush"] = CreateFrozenBrush(thirdTextColor);
        dict["ThirdlyTextBrush"] = CreateFrozenBrush(thirdTextColor);
        dict["SuccessBrush"] = CreateFrozenBrush(successColor);
        dict["WarningBrush"] = CreateFrozenBrush(warningColor);
        dict["DangerBrush"] = CreateFrozenBrush(dangerColor);
        dict["DefaultBrush"] = CreateFrozenBrush(cardColor);
        dict["DarkDefaultBrush"] = CreateFrozenBrush(bgColor);

        var backdropTint = !string.IsNullOrEmpty(materials?.BackdropColor)
            ? ParseColor(materials.BackdropColor, bgColor)
            : bgColor;
        var opacity = customization?.PanelOpacity
            ?? effects?.PanelOpacity
            ?? materials?.BackdropOpacity
            ?? 0.85;
        var backdropAlpha = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 0, 255);
        dict["WindowBackdropBrush"] = CreateFrozenBrush(WithAlpha(backdropTint, backdropAlpha));

        return new ResolvedPalette(bgColor, cardColor, primaryColor, primaryDark, primaryLight, borderColor);
    }

    private static void SynthesizeGradients(
        ResourceDictionary dict,
        ThemeMaterialTokens? materials,
        ResolvedPalette p)
    {
        dict["HeroCardBackgroundBrush"] = CreateGradientBrush(
            materials?.HeroCardGradient, new Point(0, 0), new Point(1, 1),
            [new GradientStop(AdjustBrightness(p.Card, 1.1f), 0.0), new GradientStop(p.Card, 1.0)]);

        dict["HeroCardBorderBrush"] = CreateGradientBrush(
            materials?.HeroCardBorder, new Point(0, 0), new Point(0, 1),
            [new GradientStop(AdjustBrightness(p.Border, 1.4f), 0.0), new GradientStop(p.Border, 1.0)]);

        dict["PrimaryActionGradientBrush"] = CreateGradientBrush(
            materials?.PrimaryActionGradient, new Point(0, 0), new Point(1, 1),
            [new GradientStop(p.Primary, 0.0), new GradientStop(p.PrimaryDark, 1.0)]);

        dict["HeaderGradientBrush"] = CreateGradientBrush(
            materials?.HeaderGradient, new Point(0, 0), new Point(0, 1),
            [new GradientStop(AdjustBrightness(p.Background, 1.2f), 0.0), new GradientStop(p.Background, 1.0)]);

        dict["CardBorderGradientBrush"] = CreateGradientBrush(
            materials?.CardBorderGradient, new Point(0, 0), new Point(0, 1),
            [new GradientStop(AdjustBrightness(p.Border, 1.25f), 0.0), new GradientStop(p.Border, 1.0)]);

        dict["FolderBadgeGradientBrush"] = CreateGradientBrush(
            materials?.FolderBadgeGradient, new Point(0, 0), new Point(1, 1),
            [new GradientStop(p.PrimaryLight, 0.0), new GradientStop(p.Primary, 1.0)]);
    }

    private static void SynthesizeEffects(
        ResourceDictionary dict,
        ThemeEffectsTokens? effects,
        UserThemeCustomization? customization,
        Color primaryColor,
        Color primaryLight)
    {
        var glowScalar = (effects?.GlowIntensity ?? 0.8) * (customization?.GlowMultiplier ?? 1.0);
        var bloomRadius = effects?.BloomRadius ?? 24.0;
        var shadowDepth = effects?.ShadowDepth ?? 0.0;

        if (glowScalar > 0.01)
        {
            dict["ThemeGlowEffect"] = CreateFrozenGlow(primaryColor, bloomRadius * glowScalar, shadowDepth, glowScalar);
            dict["ThemeCtaGlowEffect"] = CreateFrozenGlow(primaryLight, (bloomRadius + 6.0) * glowScalar, shadowDepth, glowScalar * 1.1);
            dict["ActiveCardGlowEffect"] = CreateFrozenGlow(primaryColor, (bloomRadius - 4.0) * glowScalar, shadowDepth, glowScalar * 0.9);
            return;
        }

        var zeroGlow = new DropShadowEffect { BlurRadius = 0, ShadowDepth = 0, Opacity = 0 };
        zeroGlow.Freeze();
        dict["ThemeGlowEffect"] = zeroGlow;
        dict["ThemeCtaGlowEffect"] = zeroGlow;
        dict["ActiveCardGlowEffect"] = zeroGlow;
    }

    private static DropShadowEffect CreateFrozenGlow(Color color, double blurRadius, double shadowDepth, double opacity)
    {
        var effect = new DropShadowEffect
        {
            Color = color,
            BlurRadius = Math.Max(0.0, blurRadius),
            ShadowDepth = shadowDepth,
            Opacity = Math.Clamp(opacity, 0.0, 1.0)
        };
        effect.Freeze();
        return effect;
    }

    private static void SynthesizeShapes(ResourceDictionary dict, ThemeShapesTokens? shapes)
    {
        var panelRadius = shapes?.PanelRadius ?? 10.0;
        var buttonRadius = shapes?.ButtonRadius ?? 8.0;
        var cardRadius = shapes?.CardRadius ?? 10.0;
        dict["PanelCornerRadius"] = new CornerRadius(panelRadius);
        dict["ButtonCornerRadius"] = new CornerRadius(buttonRadius);
        dict["CardCornerRadius"] = new CornerRadius(cardRadius);
        dict["ControlCornerRadius"] = new CornerRadius(buttonRadius);
    }

    private static void SynthesizeAssetsAndVignette(
        ResourceDictionary dict,
        ThemeManifest manifest,
        UserThemeCustomization? customization,
        Color bgColor)
    {
        var assets = manifest.Assets;
        var wallpaperBrush = ResolveWallpaperBrush(manifest, customization, assets);
        dict["ThemeWallpaperBrush"] = wallpaperBrush;

        dict["ThemeCardMovieBrush"] = ResolveCardAssetBrush(assets?.MovieCard, manifest.PackageDirectory, "card_movie", "movie");
        dict["ThemeCardTvBrush"] = ResolveCardAssetBrush(assets?.TvCard, manifest.PackageDirectory, "card_tv", "tv");
        dict["ThemeCardGameBrush"] = ResolveCardAssetBrush(assets?.GameCard, manifest.PackageDirectory, "card_game", "game");
        dict["ThemeCardAutoBrush"] = ResolveCardAssetBrush(assets?.AutoCard, manifest.PackageDirectory, "card_auto", "auto");

        if (manifest.Effects?.VignetteEnabled != false && wallpaperBrush != Brushes.Transparent)
        {
            var vignette = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.4),
                GradientOrigin = new Point(0.5, 0.4),
                RadiusX = 0.9,
                RadiusY = 0.9
            };
            vignette.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, bgColor.R, bgColor.G, bgColor.B), 0.0));
            vignette.GradientStops.Add(new GradientStop(Color.FromArgb(0x20, bgColor.R, bgColor.G, bgColor.B), 0.55));
            vignette.GradientStops.Add(new GradientStop(Color.FromArgb(0x80, bgColor.R, bgColor.G, bgColor.B), 1.0));
            vignette.Freeze();
            dict["ThemeVignetteBrush"] = vignette;
        }
        else
        {
            dict["ThemeVignetteBrush"] = Brushes.Transparent;
        }
    }

    private static Brush ResolveWallpaperBrush(
        ThemeManifest manifest,
        UserThemeCustomization? customization,
        ThemeAssetsTokens? assets)
    {
        if (customization is { IsWallpaperEnabled: false })
        {
            return Brushes.Transparent;
        }

        if (!string.IsNullOrEmpty(customization?.CustomWallpaperPath) && File.Exists(customization.CustomWallpaperPath))
        {
            var customBrush = LoadImageBrushFromFile(customization.CustomWallpaperPath);
            if (customBrush != null)
            {
                return customBrush;
            }
        }

        var wpCandidate = assets?.Wallpaper ?? assets?.Backdrop;
        if (string.IsNullOrEmpty(wpCandidate) && !string.IsNullOrEmpty(manifest.PackageDirectory))
        {
            wpCandidate = ResolveStandardAssetFile(manifest.PackageDirectory, "backdrop", "wallpaper");
        }

        if (!string.IsNullOrEmpty(wpCandidate))
        {
            var manifestBrush = ResolveAssetBrush(wpCandidate, manifest.PackageDirectory);
            if (manifestBrush != null)
            {
                return manifestBrush;
            }
        }

        return Brushes.Transparent;
    }

    private static Brush ResolveCardAssetBrush(string? explicitCandidate, string? packageDirectory, params string[] fallbackNames)
    {
        var candidate = explicitCandidate;
        if (string.IsNullOrEmpty(candidate) && !string.IsNullOrEmpty(packageDirectory))
        {
            candidate = ResolveStandardAssetFile(packageDirectory, fallbackNames);
        }

        return (Brush?)ResolveAssetBrush(candidate, packageDirectory) ?? Brushes.Transparent;
    }

    private static void SynthesizeGeometryTokens(ResourceDictionary dict, ThemeAssetsTokens? assets)
    {
        if (!string.IsNullOrWhiteSpace(assets?.BrandingGeometry))
        {
            try
            {
                var geom = Geometry.Parse(assets.BrandingGeometry);
                geom.Freeze();
                dict["ThemeBrandingGeometry"] = geom;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Failed to parse theme branding geometry '{Geometry}'", assets.BrandingGeometry);
            }
        }

        var emptyQueuePath = !string.IsNullOrWhiteSpace(assets?.EmptyQueueGeometry)
            ? assets.EmptyQueueGeometry
            : "M20 6h-8l-2-2H4c-1.1 0-1.99.9-1.99 2L2 18c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2zm0 12H4V8h16v10z";

        try
        {
            var geom = Geometry.Parse(emptyQueuePath);
            geom.Freeze();
            dict["ThemeEmptyQueueGeometry"] = geom;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to parse theme empty queue geometry '{Geometry}'", emptyQueuePath);
        }
    }

    public static string? ResolveStandardAssetFile(string packageDirectory, params string[] baseNames)
    {
        if (string.IsNullOrWhiteSpace(packageDirectory) || !Directory.Exists(packageDirectory))
        {
            return null;
        }

        string[] extensions = [".png", ".jpg", ".jpeg", ".webp"];
        foreach (var baseName in baseNames)
        {
            foreach (var ext in extensions)
            {
                var candidate = baseName + ext;
                var fullPath = Path.Combine(packageDirectory, candidate);
                if (File.Exists(fullPath))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    private static ImageBrush? ResolveAssetBrush(string? assetPathOrUri, string? packageDirectory)
    {
        if (string.IsNullOrWhiteSpace(assetPathOrUri))
        {
            return null;
        }

        try
        {
            if (assetPathOrUri.StartsWith("pack://", StringComparison.OrdinalIgnoreCase))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri(assetPathOrUri, UriKind.Absolute);
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();

                var brush = new ImageBrush(bi) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
                return brush;
            }

            var fullPath = !string.IsNullOrEmpty(packageDirectory)
                ? Path.Combine(packageDirectory, assetPathOrUri)
                : assetPathOrUri;

            if (File.Exists(fullPath))
            {
                return LoadImageBrushFromFile(fullPath);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to resolve theme asset brush from '{Path}'", assetPathOrUri);
        }

        return null;
    }

    private static ImageBrush? LoadImageBrushFromFile(string filePath)
    {
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.UriSource = new Uri(filePath, UriKind.Absolute);
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.EndInit();
            bi.Freeze();

            var brush = new ImageBrush(bi) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            return brush;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to load image brush from file '{FilePath}'", filePath);
            return null;
        }
    }

    private static readonly HashSet<string> AllowedXamlElements =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "ResourceDictionary",
        "ResourceDictionary.MergedDictionaries",
        "SolidColorBrush",
        "LinearGradientBrush",
        "RadialGradientBrush",
        "GradientStop",
        "GradientStopCollection",
        "Color"
    ];

    private static readonly HashSet<string> AllowedNamespaces =
    [
        "http://schemas.microsoft.com/winfx/2006/xaml/presentation",
        "http://schemas.microsoft.com/winfx/2006/xaml"
    ];

    public ResourceDictionary LoadPackageResourceDictionary(string xamlFilePath)
    {
        if (!File.Exists(xamlFilePath))
        {
            throw new FileNotFoundException($"XAML theme package file not found: {xamlFilePath}", xamlFilePath);
        }

        var fileInfo = new FileInfo(xamlFilePath);
        if (fileInfo.Length > ThemeConstants.MaxThemePackageSizeBytes)
        {
            throw new InvalidOperationException($"XAML theme file exceeds maximum allowed size ({ThemeConstants.MaxThemePackageSizeBytes} bytes).");
        }

        // Hardened XML Allowlist Sandbox (neutralizes XML entity attacks, SSRF, and arbitrary class instantiation)
        var readerSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        };

        ValidateXamlFile(xamlFilePath, readerSettings);

        using var safeStream = File.OpenRead(xamlFilePath);
        using var safeXmlReader = XmlReader.Create(safeStream, readerSettings);
        var parsed = XamlReader.Load(safeXmlReader);

        if (parsed is not ResourceDictionary dict)
        {
            throw new InvalidDataException("Root element of custom XAML theme package must be a <ResourceDictionary>.");
        }

        // Freeze all Freezable objects for cross-thread access
        foreach (var key in dict.Keys)
        {
            if (dict[key] is Freezable freezable && freezable.CanFreeze && !freezable.IsFrozen)
            {
                freezable.Freeze();
            }
        }

        return dict;
    }

    private static void ValidateXamlFile(string xamlFilePath, XmlReaderSettings readerSettings)
    {
        using var stream = File.OpenRead(xamlFilePath);
        using var xmlReader = XmlReader.Create(stream, readerSettings);
        while (xmlReader.Read())
        {
            if (xmlReader.NodeType == XmlNodeType.Element)
            {
                ValidateXamlElement(xmlReader);
            }
        }
    }

    private static void ValidateXamlElement(XmlReader xmlReader)
    {
        var localName = xmlReader.LocalName;
        if (!AllowedXamlElements.Contains(localName))
        {
            throw new SecurityException(
                $"Theme XAML contains prohibited element '<{localName}>'. Only declarative palette resources are permitted.");
        }

        if (!string.IsNullOrEmpty(xmlReader.NamespaceURI) && !AllowedNamespaces.Contains(xmlReader.NamespaceURI))
        {
            throw new SecurityException(
                $"Theme XAML contains unauthorized namespace '{xmlReader.NamespaceURI}'. Only standard WPF presentation namespaces are permitted.");
        }

        if (!xmlReader.HasAttributes)
        {
            return;
        }

        while (xmlReader.MoveToNextAttribute())
        {
            ValidateXamlAttribute(xmlReader.Name, xmlReader.Value);
        }
        xmlReader.MoveToElement();
    }

    private static void ValidateXamlAttribute(string attrName, string attrValue)
    {
        if (attrName.StartsWith("xmlns:", StringComparison.OrdinalIgnoreCase) || attrName.Equals("xmlns", StringComparison.OrdinalIgnoreCase))
        {
            if (!AllowedNamespaces.Contains(attrValue))
            {
                throw new SecurityException(
                    $"Theme XAML contains unauthorized xmlns declaration '{attrName}=\"{attrValue}\"'.");
            }
            return;
        }

        if (attrName.Equals("x:Class", StringComparison.OrdinalIgnoreCase) ||
            attrName.Equals("x:Subclass", StringComparison.OrdinalIgnoreCase) ||
            attrName.Equals("Source", StringComparison.OrdinalIgnoreCase) ||
            attrName.Equals("UriSource", StringComparison.OrdinalIgnoreCase))
        {
            throw new SecurityException($"Theme XAML contains unauthorized attribute '{attrName}'.");
        }

        if (attrValue.Contains("://") || attrValue.StartsWith(@"\\"))
        {
            throw new SecurityException($"Theme XAML contains forbidden network or UNC path reference: '{attrValue}'.");
        }
    }

    private static void ValidateColorToken(ThemeValidationResult result, string propertyName, string? value, bool isRequired)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (isRequired)
            {
                result.Errors.Add($"Required color '{propertyName}' is missing.");
            }
            return;
        }

        if (!ThemeConstants.HexColorRegex().IsMatch(value))
        {
            result.Errors.Add($"Color '{propertyName}' has invalid hex format '{value}'. Expected #RGB, #RRGGBB, or #AARRGGBB.");
        }
    }

    private static void ValidateGradient(ThemeValidationResult result, string propertyName, GradientDefinition? gradient)
    {
        if (gradient == null)
        {
            return;
        }

        if (gradient.StartPoint is not { Length: 2 })
        {
            result.Warnings.Add($"{propertyName}.startPoint should be an array of [x, y].");
        }

        if (gradient.EndPoint is not { Length: 2 })
        {
            result.Warnings.Add($"{propertyName}.endPoint should be an array of [x, y].");
        }

        for (var i = 0; i < gradient.Stops.Count; i++)
        {
            var stop = gradient.Stops[i];
            if (!string.IsNullOrWhiteSpace(stop.Color) && !ThemeConstants.HexColorRegex().IsMatch(stop.Color))
            {
                result.Errors.Add($"{propertyName}.stops[{i}].color has invalid hex format '{stop.Color}'.");
            }
        }
    }

    private static Color ParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        try
        {
            var cleanHex = hex.Trim();
            if (cleanHex.StartsWith('#'))
            {
                cleanHex = cleanHex[1..];
            }

            return cleanHex.Length switch
            {
                3 => Color.FromRgb(
                    (byte)(Convert.ToByte(cleanHex[0].ToString(), 16) * 17),
                    (byte)(Convert.ToByte(cleanHex[1].ToString(), 16) * 17),
                    (byte)(Convert.ToByte(cleanHex[2].ToString(), 16) * 17)),
                4 => Color.FromArgb(
                    (byte)(Convert.ToByte(cleanHex[0].ToString(), 16) * 17),
                    (byte)(Convert.ToByte(cleanHex[1].ToString(), 16) * 17),
                    (byte)(Convert.ToByte(cleanHex[2].ToString(), 16) * 17),
                    (byte)(Convert.ToByte(cleanHex[3].ToString(), 16) * 17)),
                6 => Color.FromRgb(
                    Convert.ToByte(cleanHex[..2], 16),
                    Convert.ToByte(cleanHex.Substring(2, 2), 16),
                    Convert.ToByte(cleanHex.Substring(4, 2), 16)),
                8 => Color.FromArgb(
                    Convert.ToByte(cleanHex[..2], 16),
                    Convert.ToByte(cleanHex.Substring(2, 2), 16),
                    Convert.ToByte(cleanHex.Substring(4, 2), 16),
                    Convert.ToByte(cleanHex.Substring(6, 2), 16)),
                _ => fallback
            };
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to parse color hex '{Hex}'. Using fallback", hex);
            return fallback;
        }
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateGradientBrush(
        GradientDefinition? definition,
        Point start,
        Point end,
        GradientStop[] fallbackStops)
    {
        LinearGradientBrush brush;

        if (definition != null && definition.Stops.Count > 0)
        {
            var startPt = (definition.StartPoint is { Length: 2 })
                ? new Point(definition.StartPoint[0], definition.StartPoint[1])
                : start;

            var endPt = (definition.EndPoint is { Length: 2 })
                ? new Point(definition.EndPoint[0], definition.EndPoint[1])
                : end;

            brush = new LinearGradientBrush { StartPoint = startPt, EndPoint = endPt };
            foreach (var stopDef in definition.Stops)
            {
                var color = ParseColor(stopDef.Color, Colors.Transparent);
                brush.GradientStops.Add(new GradientStop(color, stopDef.Offset));
            }
        }
        else
        {
            brush = new LinearGradientBrush { StartPoint = start, EndPoint = end };
            foreach (var stop in fallbackStops)
            {
                brush.GradientStops.Add(stop);
            }
        }

        brush.Freeze();
        return brush;
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color AdjustBrightness(Color color, float factor)
    {
        var r = (byte)Math.Clamp((int)Math.Round(color.R * factor), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(color.G * factor), 0, 255);
        var b = (byte)Math.Clamp((int)Math.Round(color.B * factor), 0, 255);
        return Color.FromArgb(color.A, r, g, b);
    }
}
