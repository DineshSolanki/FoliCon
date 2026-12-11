#nullable enable

using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using FoliCon.Modules.Connectors;

namespace FoliconTest;

public sealed class ConnectorMarketplaceTests : IDisposable
{
    private static readonly Version AppVersion = new(5, 4);
    private static readonly Uri CatalogUrl = new("https://store.example.test/connectors/catalog.json");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("folicon-connector-store-");

    [Fact]
    public async Task CatalogDownloadsAndActivatesACompatibleConnector()
    {
        var (entry, bytes) = Package("1.0.0");
        var catalog = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            connectors = new[] { entry }
        }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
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

    public void Dispose() => _root.Delete(recursive: true);

    private static Task<bool> Approve(DeclarativeConnectorDefinition definition, CancellationToken token) =>
        Task.FromResult(true);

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
              "artworkOrigins": [],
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

    private sealed class TestHandler(Func<HttpRequestMessage, byte[]> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(response(request)) });
    }
}
