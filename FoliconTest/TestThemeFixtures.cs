#nullable enable
using System.IO;
using System.Reflection;
using FoliCon.Models.Themes;
using FoliCon.Modules.Themes;
using FoliCon.ViewModels;

namespace FoliconTest;

/// <summary>
/// Community themes are not shipped with the app, so tests that need one install a
/// minimal fixture into an isolated temp themes folder instead of relying on %AppData%.
/// </summary>
/// <summary>Copies of real community theme manifests (image assets omitted) used as test fixtures.</summary>
internal static class ThemeFixtureJson
{
    public const string Corporate = """
    {
      "id": "corporate", "name": "Corporate Modern", "author": "FoliCon Team", "version": "1.0.0",
      "baseTheme": "Dark", "minAppVersion": "5.3.1", "tags": ["Community", "Minimal"],
      "colors": { "background": "#0F172A", "cardSurface": "#1E293B", "elevatedSurface": "#334155",
        "primary": "#2563EB", "primaryHover": "#3B82F6", "primaryPressed": "#1D4ED8", "accent": "#60A5FA",
        "border": "#334155", "primaryText": "#F8FAFC", "secondaryText": "#94A3B8", "thirdText": "#64748B",
        "success": "#10B981", "warning": "#F59E0B", "error": "#EF4444" },
      "effects": { "glowIntensity": 0.0, "panelOpacity": 1.0, "bloomRadius": 0.0, "shadowDepth": 0.0, "vignetteEnabled": false },
      "shapes": { "panelRadius": 8.0, "buttonRadius": 6.0, "cardRadius": 8.0 },
      "assets": { "brandingGeometry": "M12 2L2 7l10 5 10-5-10-5zM2 17l10 5 10-5M2 12l10 5 10-5" }
    }
    """;

    public const string Love = """
    {
      "id": "love", "name": "Love", "author": "FoliCon Team", "version": "1.0.0",
      "baseTheme": "Dark", "minAppVersion": "5.3.1", "tags": ["Community", "Living"],
      "colors": { "background": "#080610", "cardSurface": "#150F18", "elevatedSurface": "#201424",
        "primary": "#FF4D7D", "primaryHover": "#FF8CB3", "primaryPressed": "#D6285A", "accent": "#FF8CB3",
        "border": "#4A2B46", "primaryText": "#FFFFFF", "secondaryText": "#DCD0D8", "thirdText": "#A8929F",
        "success": "#10B981", "warning": "#F59E0B", "error": "#EF4444" },
      "effects": { "glowIntensity": 0.85, "panelOpacity": 0.92, "bloomRadius": 26.0, "shadowDepth": 0.0, "vignetteEnabled": true },
      "shapes": { "panelRadius": 12.0, "buttonRadius": 10.0, "cardRadius": 12.0 },
      "assets": { "brandingGeometry": "M12 21.35l-1.45-1.32C5.4 15.36 2 12.28 2 8.5 2 5.42 4.42 3 7.5 3c1.74 0 3.41.81 4.5 2.09C13.09 3.81 14.76 3 16.5 3 19.58 3 22 5.42 22 8.5c0 3.78-3.4 6.86-8.55 11.54L12 21.35z" }
    }
    """;

    public const string CrimsonNoir = """
    {
      "id": "crimson-noir", "name": "Crimson Noir", "author": "FoliCon Community", "version": "1.0.0",
      "baseTheme": "Dark", "minAppVersion": "5.3.1", "tags": ["Community", "Noir"],
      "colors": { "background": "#0F0E11", "cardSurface": "#160C0E", "elevatedSurface": "#221114",
        "primary": "#E11D48", "primaryHover": "#F43F5E", "primaryPressed": "#BE123C", "accent": "#FDA4AF",
        "border": "#3A151C", "primaryText": "#FFF1F2", "secondaryText": "#FECDD3", "thirdText": "#FDA4AF",
        "success": "#10B981", "warning": "#F59E0B", "error": "#EF4444" },
      "effects": { "glowIntensity": 0.75, "panelOpacity": 0.94, "bloomRadius": 20.0, "shadowDepth": 0.0, "vignetteEnabled": true },
      "shapes": { "panelRadius": 10.0, "buttonRadius": 8.0, "cardRadius": 10.0 }
    }
    """;
}

internal sealed class TempThemeStore : IDisposable
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), $"FoliCon_ThemeFixture_{Guid.NewGuid():N}");
    public ThemeStorageService Storage { get; }

    public TempThemeStore()
    {
        Storage = new ThemeStorageService(new HybridThemeParser(), Folder);
    }

    public ThemeManifest Install(string id, string background, string primary, string accent, string primaryText)
    {
        var json = $$"""
        {
          "id": "{{id}}",
          "name": "{{id}}",
          "description": "Test fixture theme",
          "author": "FoliCon Tests",
          "version": "1.0.0",
          "baseTheme": "Dark",
          "minAppVersion": "5.3.1",
          "tags": ["Community"],
          "colors": {
            "background": "{{background}}",
            "cardSurface": "#111827",
            "elevatedSurface": "#1F2937",
            "primary": "{{primary}}",
            "accent": "{{accent}}",
            "border": "#1E293B",
            "primaryText": "{{primaryText}}",
            "secondaryText": "#94A3B8",
            "thirdText": "#64748B",
            "success": "#10B981",
            "warning": "#F59E0B",
            "error": "#EF4444"
          },
          "effects": { "panelOpacity": 0.85 }
        }
        """;
        // Run off the WPF dispatcher: blocking on an await that resumes on the dispatcher deadlocks.
        return Task.Run(() => Storage.InstallThemeFromJsonAsync(json)).GetAwaiter().GetResult();
    }

    public ThemeManifest InstallJson(string json) =>
        Task.Run(() => Storage.InstallThemeFromJsonAsync(json)).GetAwaiter().GetResult();

    /// <summary>Points MainWindowViewModel's static theme lookup at this store (null restores default).</summary>
    public static void UseForMainWindow(IThemeStorageService? storage)
    {
        typeof(MainWindowViewModel)
            .GetMethod("SetActiveThemeStorageService", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [storage]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, true);
            }
        }
        catch (IOException)
        {
            // best-effort cleanup
        }
    }
}
