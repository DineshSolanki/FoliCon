#nullable enable
using FoliCon.Modules.Themes;
using FoliCon.ViewModels;

namespace FoliconTest;

public class CrimsonNoirCommunityThemeTests
{
    [Fact]
    public void CrimsonNoir_StorageServiceDiscoversInstalledUserTheme()
    {
        using var store = new TempThemeStore();
        store.InstallJson(ThemeFixtureJson.CrimsonNoir);

        // A fresh service over the same folder must discover the theme from disk.
        var storage = new ThemeStorageService(new HybridThemeParser(), store.Folder);
        var manifest = storage.GetThemeById("crimson-noir");

        Assert.NotNull(manifest);
        Assert.Equal("Crimson Noir", manifest.Name);
        Assert.Equal("FoliCon Community", manifest.Author);
        Assert.Equal("1.0.0", manifest.Version);
        Assert.False(manifest.IsBuiltIn);
        Assert.True(manifest.IsDark);
        Assert.Equal("#E11D48", manifest.Colors.Primary);
    }

    [Fact]
    public void CrimsonNoir_HybridParserSynthesizesValidWpfResourceDictionary()
    {
        var parser = new HybridThemeParser();
        var manifest = parser.Parse(ThemeFixtureJson.CrimsonNoir);

        Assert.NotNull(manifest);

        WpfTestHost.Invoke(() =>
        {
            var dict = parser.SynthesizeResourceDictionary(manifest);
            Assert.NotNull(dict);

            var regionBrush = dict["RegionBrush"] as System.Windows.Media.SolidColorBrush;
            Assert.NotNull(regionBrush);
            Assert.True(regionBrush.IsFrozen);
            Assert.Equal(0x0F, regionBrush.Color.R);
            Assert.Equal(0x0E, regionBrush.Color.G);
            Assert.Equal(0x11, regionBrush.Color.B);

            var primaryBrush = dict["PrimaryBrush"] as System.Windows.Media.SolidColorBrush;
            Assert.NotNull(primaryBrush);
            Assert.True(primaryBrush.IsFrozen);
            Assert.Equal(0xE1, primaryBrush.Color.R);
            Assert.Equal(0x1D, primaryBrush.Color.G);
            Assert.Equal(0x48, primaryBrush.Color.B);

            var heroGrad = dict["HeroCardBackgroundBrush"] as System.Windows.Media.LinearGradientBrush;
            Assert.NotNull(heroGrad);
            Assert.True(heroGrad.IsFrozen);
            Assert.Equal(2, heroGrad.GradientStops.Count);

            var actionGrad = dict["PrimaryActionGradientBrush"] as System.Windows.Media.LinearGradientBrush;
            Assert.NotNull(actionGrad);
            Assert.True(actionGrad.IsFrozen);
        });
    }

    [Fact]
    public void CrimsonNoir_CanBeAppliedToMainWindowViewModel()
    {
        using var store = new TempThemeStore();
        store.InstallJson(ThemeFixtureJson.CrimsonNoir);
        var parser = new HybridThemeParser();

        var manifest = store.Storage.GetThemeById("crimson-noir");
        Assert.NotNull(manifest);

        WpfTestHost.Invoke(() =>
        {
            var originalSnapshot = MainWindowViewModel.CaptureThemeSnapshot();
            try
            {
                MainWindowViewModel.ApplyThemeManifest(manifest, parser);

                Assert.Equal("crimson-noir", MainWindowViewModel.ActiveThemeId);
                Assert.NotNull(MainWindowViewModel.ActiveThemeManifest);
                Assert.Equal("Crimson Noir", MainWindowViewModel.ActiveThemeManifest.Name);
            }
            finally
            {
                MainWindowViewModel.RestoreThemeSnapshot(originalSnapshot, parser);
            }
        });
    }
}
