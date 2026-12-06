#nullable enable
using System.Windows;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using FoliCon.Properties.Langs;
using FoliCon.Models.Data;
using FoliCon.ViewModels;
using FoliCon.Views;

namespace FoliconTest;

[Collection(XamlLoadingCollection.name)]
public partial class PackageDialogViewSmokeTests
{
    [Theory]
    [InlineData("ar")]
    [InlineData("es")]
    [InlineData("hi")]
    [InlineData("ja")]
    [InlineData("pt")]
    [InlineData("ru")]
    [InlineData("zh")]
    public void PackageDialogResources_ExistWithMatchingFormatArguments(string cultureName)
    {
        var culture = CultureInfo.GetCultureInfo(cultureName);
        var english = Lang.ResourceManager.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
        var localized = Lang.ResourceManager.GetResourceSet(culture, true, false)!;
        foreach (System.Collections.DictionaryEntry entry in english)
        {
            if (entry.Key is not string key || !key.StartsWith("Package", StringComparison.Ordinal))
            {
                continue;
            }
            var value = localized.GetString(key);
            Assert.False(string.IsNullOrWhiteSpace(value), $"{cultureName}: {key}");
            var expectedArguments = MyRegex().Matches((string)entry.Value!)
                .Select(match => match.Value).OrderBy(argument => argument);
            var actualArguments = MyRegex().Matches(value)
                .Select(match => match.Value).OrderBy(argument => argument);
            Assert.Equal(expectedArguments, actualArguments);
        }
    }

    [Fact]
    public void PackageDialog_LoadsAndLaysOutWithResolvedOverlay()
    {
        using var host = new WpfTestHost();
        WpfTestHost.Invoke(() =>
        {
            var repository = new StubRepositoryService([new OverlayCatalogEntry { Id = "test", DisplayName = "Test" }]);
            var vm = new DeepLinkInstallDialogViewModel(null!, null!, null!, repository, null!);
            ViewModelLocationProvider.SetDefaultViewModelFactory(_ => vm);
            var view = new DeepLinkInstallDialog { DataContext = vm };
            vm.OnDialogOpened(new DialogParameters
            {
                { "TargetType", "Overlay" }, { "TargetId", "test" },
                { "Repository", "DineshSolanki/FoliCon-Overlays" }, { "IsPreviewOnly", false }
            });
            var size = new Size(720, 550);
            view.Measure(size);
            view.Arrange(new Rect(size));
            view.UpdateLayout();
            Assert.True(vm.IsResolved);
            var originalCulture = LangProvider.Culture;
            try
            {
                LangProvider.Culture = CultureInfo.GetCultureInfo("es");
                view.UpdateLayout();
                Assert.Equal("Instalar superposición", vm.Title);
                Assert.Equal("Superposición", vm.TypeDisplay);
                var prompt = Assert.Single(view.PackagePrompt.Children.OfType<TextBlock>());
                Assert.Equal("¿Instalar este paquete desde el repositorio de GitHub?", prompt.Text);
            }
            finally
            {
                LangProvider.Culture = originalCulture ?? CultureInfo.CurrentUICulture;
                vm.OnDialogClosed();
            }
        });
    }

    [Fact]
    public void PackageDialog_ReflowsAndScrollsWhenSpaceIsConstrained()
    {
        using var host = new WpfTestHost();
        WpfTestHost.Invoke(() =>
        {
            var repository = new StubRepositoryService([new OverlayCatalogEntry
            {
                Id = "test", DisplayName = new string('W', 100)
            }]);
            var vm = new DeepLinkInstallDialogViewModel(null!, null!, null!, repository, null!);
            ViewModelLocationProvider.SetDefaultViewModelFactory(_ => vm);
            var view = new DeepLinkInstallDialog { DataContext = vm };
            vm.OnDialogOpened(new DialogParameters
            {
                { "TargetType", "Overlay" }, { "TargetId", "test" },
                { "Repository", "DineshSolanki/FoliCon-Overlays" }, { "IsPreviewOnly", false }
            });

            view.Measure(new Size(720, 550));
            view.Arrange(new Rect(0, 0, 720, 550));
            view.UpdateLayout();
            Assert.Equal(1, Grid.GetColumn(view.PackageDetails));
            Assert.Equal(0, Grid.GetRow(view.PackageDetails));

            view.Measure(new Size(320, 300));
            view.Arrange(new Rect(0, 0, 320, 300));
            view.UpdateLayout();
            Assert.Equal(0, Grid.GetColumn(view.PackageDetails));
            Assert.Equal(1, Grid.GetRow(view.PackageDetails));
            Assert.True(view.DialogScroll.ExtentHeight > view.DialogScroll.ViewportHeight);
            Assert.True(view.DialogScroll.ExtentWidth <= view.DialogScroll.ViewportWidth);
            Assert.True(view.DialogActions.ActualHeight > 34);
            vm.OnDialogClosed();
        });
    }

    [Fact]
    public void PackageDialog_WindowIsConstrainedToMonitor()
    {
        using var host = new WpfTestHost();
        WpfTestHost.Invoke(() =>
        {
            var repository = new StubRepositoryService([new OverlayCatalogEntry { Id = "test", DisplayName = "Test" }]);
            var vm = new DeepLinkInstallDialogViewModel(null!, null!, null!, repository, null!);
            ViewModelLocationProvider.SetDefaultViewModelFactory(_ => vm);
            var view = new DeepLinkInstallDialog { DataContext = vm };
            vm.OnDialogOpened(new DialogParameters
            {
                { "TargetType", "Overlay" }, { "TargetId", "test" },
                { "Repository", "DineshSolanki/FoliCon-Overlays" }, { "IsPreviewOnly", false }
            });
            var window = new Window { Width = 10000, Height = 10000, Content = view, ShowInTaskbar = false };
            try
            {
                window.Show();
                window.UpdateLayout();
                Assert.True(window.MaxWidth < 10000);
                Assert.True(window.MaxHeight < 10000);
                Assert.True(window.Width <= window.MaxWidth);
                Assert.True(window.Height <= window.MaxHeight);
            }
            finally
            {
                window.Close();
                vm.OnDialogClosed();
            }
        });
    }

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex MyRegex();
}
