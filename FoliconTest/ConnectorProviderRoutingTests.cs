#nullable enable

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using FoliCon.Models.Data;
using FoliCon.Models.Enums;
using FoliCon.Modules.Configuration;
using FoliCon.Modules.Connectors;

namespace FoliconTest;

public sealed class ConnectorProviderRoutingTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("folicon-provider-routing-");

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task AutomaticFallsBackButManualSelectionStaysWithTheChosenConnector(HttpStatusCode primaryStatus)
    {
        var requests = new List<string>();
        using var http = new HttpClient(new FixtureHandler(uri =>
        {
            requests.Add(uri.Host);
            return uri.Host == "first.example.test"
                ? new HttpResponseMessage(primaryStatus) { Content = new StringContent("""{"items":[]}""") }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"items":[{"id":"42","title":"Fallback issue"}]}""")
                };
        }));
        WriteManifest("a-first", "first.example.test");
        WriteManifest("b-second", "second.example.test");
        var registry = new ConnectorRegistry(new DeclarativeConnectorTransport(http));
        registry.LoadDefinitions(_fixture.FullName);
        var title = new ParsedTitle("Fixture issue", IdType.None, "", 0);

        Assert.Single(registry.CommunityModes);
        Assert.Collection(registry.GetSearchProviders("fixture-comic"),
            provider => Assert.Equal("a-first", provider.Id), provider => Assert.Equal("b-second", provider.Id));
        Assert.Equal("a-first", registry.GetSearchConnectorId("fixture-comic"));
        var automatic = await registry.SearchAsync("fixture-comic", title);
        Assert.Equal("b-second", Assert.Single(automatic.Items).Reference.ConnectorId);
        Assert.Equal(new[] { "first.example.test", "second.example.test" }, requests);

        requests.Clear();
        var manual = await registry.SearchAsync("fixture-comic", title, preferredConnectorId: "a-first");
        Assert.Equal(primaryStatus == HttpStatusCode.OK ? ConnectorSearchStatus.Empty : ConnectorSearchStatus.RateLimited,
            manual.Status);
        Assert.DoesNotContain("second.example.test", requests);

        requests.Clear();
        var unavailable = await registry.SearchAsync("fixture-comic", title, preferredConnectorId: "removed");
        Assert.Equal(ConnectorSearchStatus.Unavailable, unavailable.Status);
        Assert.Empty(requests);
    }

    [Fact]
    public void PreferredProviderPersistsPerMediaKindAndAutomaticClearsOnlyThatKind()
    {
        var path = Path.Combine(_fixture.FullName, "settings.json");
        var settings = new AppConfig { FileName = path };
        settings.SavePreferredSearchProvider("comic", "a-first");
        settings.SavePreferredSearchProvider("book", "other-books");
        var reloaded = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path))!;
        reloaded.FileName = path;

        Assert.Equal("a-first", reloaded.ReadPreferredSearchProvider("comic"));
        Assert.Equal("other-books", reloaded.ReadPreferredSearchProvider("book"));
        reloaded.SavePreferredSearchProvider("comic", null);

        var automatic = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path))!;
        Assert.Null(automatic.ReadPreferredSearchProvider("comic"));
        Assert.Equal("other-books", automatic.ReadPreferredSearchProvider("book"));
    }

    public void Dispose() => _fixture.Delete(recursive: true);

    private void WriteManifest(string id, string host)
    {
        var directory = _fixture.CreateSubdirectory(id);
        File.WriteAllText(Path.Combine(directory.FullName, "connector.json"), $$$"""
            {
              "schemaVersion": 1,
              "id": "{{{id}}}",
              "version": "1.0.0",
              "displayName": "{{{id}}}",
              "mediaKinds": [{"id":"fixture-comic","displayName":"Fixture Comics"}],
              "apiOrigin": "https://{{{host}}}",
              "artworkOrigins": [],
              "auth": {"type":"none"},
              "operations": {
                "search": {
                  "method":"GET","path":"/search","query":{"q":{"input":"title"}},
                  "itemsPointer":"/items","mapping":{"id":"/id","title":"/title"}
                },
                "lookupById": {
                  "method":"GET","path":"/issue/{id}","mapping":{"id":"/id","title":"/title"}
                }
              }
            }
            """);
    }

    private sealed class FixtureHandler(Func<Uri, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request.RequestUri!));
    }
}
