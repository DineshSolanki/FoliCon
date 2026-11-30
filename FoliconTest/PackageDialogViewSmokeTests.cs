#nullable enable
using System.Windows;
using System.Globalization;
using System.Text.RegularExpressions;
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
                continue;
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
                Assert.Equal("Revisa el paquete y su origen antes de instalarlo.", view.PackageSubtitle.Text);
                Assert.Equal("Revisa el paquete antes de instalarlo.", vm.StatusMessage);
            }
            finally
            {
                LangProvider.Culture = originalCulture ?? CultureInfo.CurrentUICulture;
                vm.OnDialogClosed();
            }
        });
    }

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex MyRegex();
}
