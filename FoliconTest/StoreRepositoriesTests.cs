#nullable enable
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using FoliCon.Models.Protocol;
using FoliCon.Modules.Configuration;
using FoliCon.Modules.Connectors;
using FoliCon.Modules.Overlays;
using FoliCon.Modules.Protocol;
using FoliCon.ViewModels;

namespace FoliconTest;

public sealed class StoreRepositoriesTests
{
    private static readonly string[] FixtureMediaKinds = ["book"];

    [Theory]
    [InlineData(" Example/Icons ", "Example/Icons")]
    [InlineData("https://github.com/Example/Icons/", "Example/Icons")]
    [InlineData("https://github.com/Example/Icons/tree/main", null)]
    [InlineData("https://github.com/Example/../someone/other", null)]
    [InlineData("https://github.com/Example%2fIcons", null)]
    [InlineData("https://github.com.evil.example/Example/Icons", null)]
    [InlineData("https://github.com/Example/Icons?branch=main", null)]
    public void RepositoryInputAcceptsOnlyGitHubRepositoryNamesAndURLs(string input, string? expected)
    {
        Assert.Equal(expected, StoreRepositories.Parse(input));
    }

    [Fact]
    public async Task SavesMultipleRepositoriesAndRoutesTheSelectedPackageToItsSource()
    {
        var root = Directory.CreateTempSubdirectory("folicon-store-sources-");
        try
        {
            var path = Path.Combine(root.FullName, "settings.json");
            var settings = new AppConfig { FileName = path };
            using var http = new HttpClient(new CatalogHandler());
            var catalog = new ExternalStoreCatalog(new DeclarativeConnectorTransport(http), new Version(5, 5));
            var dialogs = new RecordingDialogService();
            var vm = new StoreRepositoriesViewModel(settings, catalog, dialogs);
            try
            {
                vm.RepositoryInput = "somebody/first";
                vm.SaveCommand.Execute();
                vm.RepositoryInput = "https://github.com/somebody/second";
                vm.SaveCommand.Execute();
                vm.RepositoryInput = "SOMEBODY/SECOND";
                vm.SaveCommand.Execute();
                Assert.Equal(["somebody/first", "somebody/second"], vm.Repositories);
                Assert.Equal(vm.Repositories, ReadConfig(path).ReadStoreRepositories());

                vm.SetCategory(StorePackageKind.Connector);
                await vm.RefreshAsync();
                Assert.Collection(vm.Packages, entry => Assert.Equal("somebody/first", entry.Repository),
                    entry => Assert.Equal("somebody/second", entry.Repository));
                Assert.True(vm.ShowOfficial);
                vm.AllSources = false;
                vm.Sources.Single(source => source.Repository == "somebody/second").IsSelected = true;
                await vm.RefreshAsync();
                Assert.False(vm.ShowOfficial);
                var package = Assert.Single(vm.Packages);
                Assert.Equal("second", package.Name);
                Assert.Equal("somebody/second", new DeepLinkDispatcher().Parse(package.InstallLink).Repository);
                WpfTestHost.Invoke(() => vm.OpenPackageCommand.Execute(package));
                Assert.Equal("DeepLinkInstallDialog", dialogs.LastDialogName);

                vm.SelectedRepository = "somebody/second";
                vm.EditCommand.Execute();
                vm.RepositoryInput = "https://github.com/somebody/renamed";
                vm.SaveCommand.Execute();
                await vm.RefreshAsync();
                Assert.Equal("renamed", Assert.Single(vm.Packages).Name);
                Assert.Equal(["somebody/first", "somebody/renamed"], ReadConfig(path).ReadStoreRepositories());

                vm.RemoveCommand.Execute();
                vm.AllSources = true;
                await vm.RefreshAsync();
                Assert.Equal("first", Assert.Single(vm.Packages).Name);
                Assert.Equal("somebody/first", Assert.Single(ReadConfig(path).ReadStoreRepositories()));
            }
            finally
            {
                vm.Close();
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FindsThemeAndOverlayCatalogsAndHandlesARepositoryWithoutTheSelectedCategory()
    {
        using var http = new HttpClient(new CatalogHandler());
        var catalog = new ExternalStoreCatalog(new DeclarativeConnectorTransport(http), new Version(5, 5));

        var theme = Assert.Single(await catalog.ReadAsync("somebody/first", StorePackageKind.Theme, default));
        Assert.Equal("test-theme", theme.Id);
        Assert.Equal(DeepLinkAction.ThemeInstall, new DeepLinkDispatcher().Parse(theme.InstallLink).Action);
        var overlay = Assert.Single(await catalog.ReadAsync("somebody/first", StorePackageKind.Overlay, default));
        Assert.Equal("test-overlay", overlay.Id);
        Assert.Equal(DeepLinkAction.OverlayInstall, new DeepLinkDispatcher().Parse(overlay.InstallLink).Action);
        Assert.Empty(await catalog.ReadAsync("somebody/empty", StorePackageKind.Connector, default));
    }

    [Fact]
    public void IconPacksFromDifferentStoresKeepDistinctProviderIds()
    {
        using var http = new HttpClient(new CatalogHandler());
        var iconPack = new IconPackSnapshot(new IconPackEntry("test-pack", "Test Pack", "Author", "", "MIT",
            new IconPackSource("somebody/icons", "main", "icons", "LICENSE", "README.md")),
            new string('0', 40), []);
        var official = new IconPackStore(http, new Uri("https://example.test/store/catalog.json"), "unused");
        var external = new IconPackStore(http, new Uri("https://example.test/other/catalog.json"), "unused", "Somebody/First");

        Assert.Equal("icon-pack:test-pack", new IconPackConnector(official, iconPack).Id);
        Assert.Equal("icon-pack:somebody/first:test-pack", new IconPackConnector(external, iconPack).Id);
    }

    private static AppConfig ReadConfig(string path) => JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path))!;

    private sealed class CatalogHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            var repoName = path.Split('/')[2];
            var json = path switch
            {
                "/somebody/empty/main/connectors/catalog.json" => null,
                "/somebody/first/main/themes/catalog.json" => """{"themes":[{"id":"test-theme","name":"Example Theme"}]}""",
                "/somebody/first/main/catalog.json" => """{"overlays":[{"id":"test-overlay","displayName":"Example Overlay"}]}""",
                _ when path.EndsWith("/main/connectors/catalog.json", StringComparison.Ordinal) =>
                    JsonSerializer.Serialize(new { schemaVersion = 1, connectors = new[] { new
                    {
                        id = "test-connector", displayName = repoName, mediaKinds = FixtureMediaKinds, version = "1.0.0",
                        minimumAppVersion = "5.5.0", packageUrl = "test.json", sha256 = new string('0', 64)
                    } } }),
                _ => throw new InvalidOperationException($"Unexpected catalog request {path}")
            };
            return Task.FromResult(json == null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                });
        }
    }
}
