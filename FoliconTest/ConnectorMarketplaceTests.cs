#nullable enable

using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using FoliCon.Models.Data;
using FoliCon.Models.Enums;
using FoliCon.Modules.Connectors;
using FoliCon.ViewModels;

namespace FoliconTest;

public sealed class ConnectorMarketplaceTests : IDisposable
{
    private static readonly Version AppVersion = new(5, 4);
    private static readonly Uri CatalogUrl = new("https://store.example.test/connectors/catalog.json");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("folicon-connector-store-");

    [Theory]
    [InlineData(null)]
    [InlineData("someone/else")]
    public async Task ConnectorDeepLinkUsesTheSelectedCatalogAndRequiresExplicitApproval(string? source)
    {
        var (entry, package) = Package("1.0.0");
        entry = entry with { Author = "Fixture authors", Description = "Book search" };
        var catalogUrl = source == null ? CatalogUrl : new Uri($"https://raw.githubusercontent.com/{source}/main/connectors/catalog.json");
        var requests = new List<Uri?>();
        using var client = new HttpClient(new TestHandler(request =>
        {
            requests.Add(request.RequestUri);
            Assert.Contains(request.RequestUri, new[] { catalogUrl, new Uri(catalogUrl, entry.PackageUrl) });
            return request.RequestUri == catalogUrl ? CatalogBytes(entry) : package;
        }));

        var repository = new ConnectorRepository(CatalogUrl, AppVersion, new DeclarativeConnectorTransport(client));
        var store = new ConnectorStore(_root.FullName, AppVersion);
        var approval = false;
        var approvals = 0;
        var events = new Prism.Events.EventAggregator();
        string? changed = null;
        events.GetEvent<ConnectorStoreChangedEvent>().Subscribe(id => changed = id);
        var services = new DeepLinkInstallDialogViewModel.ConnectorServices(repository, store, (definition, _) =>
        {
            Assert.Equal("https://books.example.test", definition.ApiOrigin);
            approvals++;
            return Task.FromResult(approval);
        });
        var vm = new DeepLinkInstallDialogViewModel(null!, null!, null!, null!, null!, services, events);

        var parameters = new DialogParameters
        {
            { "TargetType", "Connector" }, { "TargetId", entry.Id }
        };
        if (source != null)
        {
            parameters.Add("Repository", source);
        }
        vm.OnDialogOpened(parameters);
        await vm.ResolutionTask!;

        Assert.Equal(source ?? "DineshSolanki/FoliCon-Overlays", vm.Repository);
        Assert.Equal(source != null, vm.IsThirdParty);
        Assert.Equal(entry.DisplayName, vm.TargetName);
        Assert.Equal(entry.Version, vm.TargetVersion);
        Assert.Equal(entry.Author, vm.TargetAuthor);
        Assert.Equal(entry.Description, vm.TargetDescription);
        Assert.True(vm.InstallCommand.CanExecute());
        Assert.Equal(catalogUrl, Assert.Single(requests));
        Assert.Empty(store.ReadInstallations());

        await vm.ExecuteInstallAsync();
        Assert.Equal(1, approvals);
        Assert.Empty(store.ReadInstallations());

        approval = true;
        await vm.ExecuteInstallAsync();
        Assert.Equal(2, approvals);
        var installed = Assert.Single(store.ReadInstallations());
        Assert.Equal(entry.Id, installed.Id);
        Assert.Equal(source, installed.SourceRepository);
        Assert.Equal(entry.Id, changed);
        Assert.True(vm.Installed);
        vm.OnDialogClosed();
    }

    [Fact]
    public async Task ConnectorInstallCannotReplaceAnInstallationFromAnotherRepository()
    {
        var (entry, package) = Package("1.0.0");
        using var client = new HttpClient(new TestHandler(_ => package));
        var official = new ConnectorRepository(CatalogUrl, AppVersion, new DeclarativeConnectorTransport(client));
        var external = official.ForGitHubRepository("someone/else");
        var store = new ConnectorStore(_root.FullName, AppVersion);

        Assert.True(await store.InstallAsync(external, entry, Approve));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.InstallAsync(official, entry, Approve));
        Assert.Equal("someone/else", Assert.Single(store.ReadInstallations()).SourceRepository);
    }

    [Theory]
    [InlineData("https://raw.githubusercontent.com/another/repo/main/connector.json")]
    [InlineData("../%2F..%2Fanother%2Frepo/connector.json")]
    public async Task ExternalCatalogCannotReferenceAPackageOutsideItsRepository(string packageUrl)
    {
        var (entry, _) = Package("1.0.0");
        using var client = new HttpClient(new TestHandler(_ => CatalogBytes(entry with { PackageUrl = packageUrl })));
        var official = new ConnectorRepository(CatalogUrl, AppVersion, new DeclarativeConnectorTransport(client));
        var external = official.ForGitHubRepository("someone/else");

        await Assert.ThrowsAsync<InvalidDataException>(() => external.FetchCatalogAsync());
    }

    [Fact]
    public async Task CatalogDownloadsAndActivatesACompatibleConnector()
    {
        var (entry, bytes) = Package("1.0.0");
        var catalog = CatalogBytes(entry);
        using var client = new HttpClient(new TestHandler(request => request.RequestUri == CatalogUrl ? catalog : bytes));
        var repository = new ConnectorRepository(CatalogUrl, AppVersion, new DeclarativeConnectorTransport(client));
        var store = new ConnectorStore(_root.FullName, AppVersion);

        var selected = Assert.Single(await repository.FetchCatalogAsync());
        Assert.True(selected.IsCompatible(AppVersion));
        var calls = 0;
        Assert.True(await store.InstallAsync(repository, selected, (manifest, _) =>
        {
            calls++;
            Assert.Equal("https://books.example.test", manifest.ApiOrigin);
            return Task.FromResult(true);
        }));

        var registry = new ConnectorRegistry();
        registry.LoadInstalledDefinitions(store);
        Assert.Equal("fixture-books", registry.GetSearchConnectorId("market-book"));
        Assert.Equal(1, calls);

        await store.SetEnabledAsync(entry.Id, false);
        registry.LoadInstalledDefinitions(store);
        Assert.False(registry.KnowsSearchMode("market-book"));
        await store.SetEnabledAsync(entry.Id, true);
        registry.LoadInstalledDefinitions(store);
        Assert.True(registry.KnowsSearchMode("market-book"));
    }

    [Theory]
    [InlineData("5.4.1", false)]
    [InlineData("5.4.2", true)]
    public async Task FetchCatalogReadsOnlyTheConfiguredUrlAndKeepsCompatibilityMetadata(string app, bool compatible)
    {
        var (entry, _) = Package("1.0.0");
        var requests = new List<Uri?>();
        using var client = new HttpClient(new TestHandler(request =>
        {
            requests.Add(request.RequestUri);
            return CatalogBytes(entry with { MinimumAppVersion = "5.4.2" });
        }));
        var repository = new ConnectorRepository(CatalogUrl, Version.Parse(app), new DeclarativeConnectorTransport(client));

        var result = Assert.Single(await repository.FetchCatalogAsync());
        Assert.Equal(CatalogUrl, Assert.Single(requests));
        Assert.Equal(compatible, repository.IsCompatible(result));
    }

    [Theory]
    [InlineData("Fixture Team", "Book cover search.", true)]
    [InlineData(null, null, false)]
    [InlineData(" ", "\u0001", false)]
    public async Task StoreLoadsOptionalDescriptionsAndAuthorsWithOneRequest(string? author, string? description,
        bool hasMetadata)
    {
        var (entry, _) = Package("1.0.0");
        var requests = new List<Uri?>();
        using var client = new HttpClient(new TestHandler(request =>
        {
            requests.Add(request.RequestUri);
            return CatalogBytes(entry with { Author = author, Description = description });
        }));
        var repository = new ConnectorRepository(CatalogUrl, AppVersion, new DeclarativeConnectorTransport(client));
        var vm = new ConnectorStoreViewModel(repository, new ConnectorStore(_root.FullName, AppVersion), _ => { });

        await vm.LoadAsync();

        Assert.Equal(CatalogUrl, Assert.Single(requests));
        var item = Assert.Single(vm.Entries);
        Assert.Equal(entry.Id, item.Id);
        Assert.Equal(hasMetadata, item.HasMetadata);
        Assert.Equal(hasMetadata ? author : null, item.Author);
        Assert.Equal(hasMetadata ? description : null, item.Description);
        vm.Close();
    }

    [Fact]
    public async Task InterruptedOrDeclinedUpdatePreservesActiveVersionAndApprovedUpdateCanRollBack()
    {
        var (original, firstBytes) = Package("1.0.0");
        var (changed, secondBytes) = Package("1.1.0", "https://new-books.example.test");
        using var client = new HttpClient(new TestHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("1.0.0.json", StringComparison.Ordinal) ? firstBytes : secondBytes));
        var repository = new ConnectorRepository(CatalogUrl, AppVersion, new DeclarativeConnectorTransport(client));
        var store = new ConnectorStore(_root.FullName, AppVersion);
        await store.InstallAsync(repository, original, Approve);

        // A version file can be present after interruption while the active pointer still names the first version.
        var staged = Path.Combine(_root.FullName, original.Id, changed.Version + ".json");
        await File.WriteAllBytesAsync(staged, secondBytes);
        Assert.Equal("1.0.0", Assert.Single(store.ReadInstalled()).Active!.Version);
        Assert.False(await store.InstallAsync(repository, changed, (_, _) => Task.FromResult(false)));
        Assert.Equal("1.0.0", Assert.Single(store.ReadInstalled()).Active!.Version);

        using var canceled = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.InstallAsync(repository, changed, (_, _) =>
        {
            canceled.Cancel();
            return Task.FromResult(true);
        }, canceled.Token));
        Assert.Equal("1.0.0", Assert.Single(store.ReadInstalled()).Active!.Version);

        Assert.True(await store.InstallAsync(repository, changed, Approve));
        Assert.Equal("1.1.0", Assert.Single(store.ReadInstalled()).Active!.Version);
        await store.RollbackAsync(original.Id);
        Assert.Equal("1.0.0", Assert.Single(store.ReadInstalled()).Active!.Version);
    }

    [Fact]
    public async Task BadDigestIdentityOriginAndCompatibilityAreRejected()
    {
        var (entry, bytes) = Package("1.0.0");
        var requests = 0;
        using var client = new HttpClient(new TestHandler(_ =>
        {
            requests++;
            return bytes;
        }));
        var repository = new ConnectorRepository(CatalogUrl, AppVersion, new DeclarativeConnectorTransport(client));

        await Assert.ThrowsAsync<InvalidDataException>(() => repository.DownloadAsync(entry with
        {
            PackageUrl = "https://elsewhere.example.test/1.0.0.json"
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => repository.DownloadAsync(entry with { MinimumAppVersion = "6.0.0" }));
        Assert.Equal(0, requests);
        await Assert.ThrowsAsync<InvalidDataException>(() => repository.DownloadAsync(entry with { Sha256 = new string('0', 64) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => repository.DownloadAsync(entry with { Id = "different-id" }));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task UpdateWithTheSameNetworkAccessKeepsTheConnectorsEnabledSetting()
    {
        var (original, firstBytes) = Package("1.0.0");
        var (next, secondBytes) = Package("1.1.0");
        using var client = new HttpClient(new TestHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("1.0.0.json", StringComparison.Ordinal) ? firstBytes : secondBytes));
        var repository = new ConnectorRepository(CatalogUrl, AppVersion, new DeclarativeConnectorTransport(client));
        var store = new ConnectorStore(_root.FullName, AppVersion);

        await store.InstallAsync(repository, original, Approve);
        await store.SetEnabledAsync(original.Id, false);
        Assert.True(await store.InstallAsync(repository, next, (_, _) =>
            throw new InvalidOperationException("An unchanged permission scope does not require approval.")));
        Assert.Null(Assert.Single(store.ReadInstalled()).Active);
        await store.SetEnabledAsync(original.Id, true);
        Assert.Equal("1.1.0", Assert.Single(store.ReadInstalled()).Active!.Version);
    }

    [Fact]
    public async Task WorkflowKeepsItsOriginalLookupAndArtworkAfterUpdateAndUninstall()
    {
        var (original, firstBytes) = Package("1.0.0");
        var (next, secondBytes) = Package("1.1.0", "https://new-books.example.test");
        const string image = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/pnQAAAAASUVORK5CYII=";
        using var client = new HttpClient(new TestHandler(request =>
        {
            var uri = request.RequestUri!;
            return uri.AbsolutePath switch
            {
                "/connectors/packages/fixture-books/1.0.0.json" => firstBytes,
                "/connectors/packages/fixture-books/1.1.0.json" => secondBytes,
                "/search" => Encoding.UTF8.GetBytes($$"""{"items":[{"id":"42","title":"{{uri.Host}}"}]}"""),
                "/book/42" => Encoding.UTF8.GetBytes($$"""{"id":"42","title":"{{uri.Host}}"}"""),
                "/cover.png" when uri.Host == "books.example.test" => Convert.FromBase64String(image),
                _ => throw new InvalidOperationException(uri.Host + uri.AbsolutePath)
            };
        }));
        var transport = new DeclarativeConnectorTransport(client);
        var repository = new ConnectorRepository(CatalogUrl, AppVersion, transport);
        var store = new ConnectorStore(_root.FullName, AppVersion);
        var bundled = _root.CreateSubdirectory("bundled");
        await File.WriteAllBytesAsync(Path.Combine(bundled.CreateSubdirectory(original.Id).FullName, "connector.json"), firstBytes);
        await store.InstallAsync(repository, original, Approve);

        var registry = new ConnectorRegistry(transport);
        registry.LoadDefinitions(bundled.FullName);
        registry.LoadInstalledDefinitions(store);
        var workflow = registry.CaptureWorkflow();
        var title = new ParsedTitle("Fixture book", IdType.None, "", 0);
        var reference = Assert.Single((await workflow.SearchAsync("market-book", title)).Items).Reference;

        await store.InstallAsync(repository, next, Approve);
        registry.LoadInstalledDefinitions(store);
        Assert.Equal("new-books.example.test", Assert.Single((await registry.LookupAsync(reference)).Items).Title);
        Assert.Equal("books.example.test", Assert.Single((await workflow.LookupAsync(reference)).Items).Title);

        await store.UninstallAsync(original.Id);
        Assert.Empty(store.ReadInstallations());
        var reloaded = new ConnectorRegistry(transport);
        reloaded.LoadDefinitions(bundled.FullName);
        reloaded.LoadInstalledDefinitions(store);
        Assert.Equal(ConnectorSearchStatus.Unavailable, (await reloaded.LookupAsync(reference)).Status);
        var cover = Path.Combine(_root.FullName, "cover.png");
        await workflow.DownloadPosterAsync(original.Id, new Uri("https://books.example.test/cover.png"), cover, default);
        Assert.True(File.Exists(cover));

        Assert.True(await store.InstallAsync(repository, next, Approve));
        reloaded.LoadInstalledDefinitions(store);
        Assert.Equal("new-books.example.test", Assert.Single((await reloaded.LookupAsync(reference)).Items).Title);
    }

    [Fact]
    public async Task StartupRecoveryKeepsActiveAndRollbackVersionsAndRemovesOnlyStoreStaging()
    {
        var (original, firstBytes) = Package("1.0.0");
        var (next, secondBytes) = Package("1.1.0");
        using var client = new HttpClient(new TestHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("1.0.0.json", StringComparison.Ordinal) ? firstBytes : secondBytes));
        var repository = new ConnectorRepository(CatalogUrl, AppVersion, new DeclarativeConnectorTransport(client));
        var store = new ConnectorStore(_root.FullName, AppVersion);
        await store.InstallAsync(repository, original, Approve);
        await store.InstallAsync(repository, next, Approve);
        var directory = Path.Combine(_root.FullName, original.Id);
        var interrupted = Path.Combine(directory, $"state.json.{Guid.NewGuid():N}.tmp");
        var inactive = Path.Combine(directory, "1.2.0.json");
        var unrelated = Path.Combine(directory, "other.tmp");
        foreach (var path in new[] { interrupted, inactive, unrelated })
        {
            File.WriteAllText(path, "fixture");
        }

        store.RecoverStaging();
        Assert.False(File.Exists(interrupted));
        Assert.False(File.Exists(inactive));
        Assert.True(File.Exists(unrelated));
        Assert.Equal("1.1.0", Assert.Single(store.ReadInstallations()).Version);
        await store.RollbackAsync(original.Id);
        Assert.Equal("1.0.0", Assert.Single(store.ReadInstallations()).Version);

        await store.UninstallAsync(original.Id);
        Assert.False(File.Exists(Path.Combine(directory, "1.0.0.json")));
        Assert.False(File.Exists(Path.Combine(directory, "1.1.0.json")));
        Assert.True(File.Exists(unrelated));
        Assert.Null(Assert.Single(store.ReadInstalled()).Active);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private static Task<bool> Approve(DeclarativeConnectorDefinition definition, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(definition);
        token.ThrowIfCancellationRequested();
        return Task.FromResult(true);
    }

    private static (ConnectorCatalogEntry Entry, byte[] Bytes) Package(string version, string origin = "https://books.example.test")
    {
        var bytes = Encoding.UTF8.GetBytes($$$"""
            {
              "schemaVersion": 1,
              "id": "fixture-books",
              "version": "{{{version}}}",
              "displayName": "Fixture Books",
              "mediaKinds": [{"id":"market-book","displayName":"Fixture Books"}],
              "apiOrigin": "{{{origin}}}",
              "artworkOrigins": ["{{{origin}}}"],
              "auth": {"type":"none"},
              "operations": {
                "search": {
                  "method":"GET","path":"/search","query":{"q":{"input":"title"}},
                  "itemsPointer":"/items","mapping":{"id":"/id","title":"/title"}
                },
                "lookupById": {
                  "method":"GET","path":"/book/{id}","mapping":{"id":"/id","title":"/title"}
                }
              }
            }
            """);
        return (new ConnectorCatalogEntry("fixture-books", "Fixture Books", ["market-book"], version, "5.4.0",
            $"packages/fixture-books/{version}.json", Convert.ToHexString(SHA256.HashData(bytes))), bytes);
    }

    private static readonly System.Text.Json.JsonSerializerOptions CatalogJson = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static byte[] CatalogBytes(params ConnectorCatalogEntry[] entries) =>
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, connectors = entries }, CatalogJson);

    private sealed class TestHandler(Func<HttpRequestMessage, byte[]> response,
        Func<HttpRequestMessage, HttpStatusCode>? status = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = new ByteArrayContent(response(request));
            if (request.RequestUri!.AbsolutePath.EndsWith(".png", StringComparison.Ordinal))
            {
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            }

            return Task.FromResult(new HttpResponseMessage(status?.Invoke(request) ?? HttpStatusCode.OK) { Content = content });
        }
    }
}
