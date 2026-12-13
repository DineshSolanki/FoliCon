#nullable enable

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using FoliCon.Models.Data;
using FoliCon.Models.Enums;
using FoliCon.Modules.Configuration;
using FoliCon.Modules.Connectors;

namespace FoliconTest;

public sealed class ConnectorProviderRoutingTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("folicon-provider-routing-");

    private static readonly string[] ExpectedFallbackHosts = ["first.example.test", "second.example.test"];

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

        Assert.Single(registry.GetCommunityModes());
        Assert.Collection(registry.GetSearchProviders("fixture-comic"),
            provider => Assert.Equal("a-first", provider.Id), provider => Assert.Equal("b-second", provider.Id));
        Assert.Equal("a-first", registry.GetSearchConnectorId("fixture-comic"));
        var automatic = await registry.SearchAsync("fixture-comic", title);
        Assert.Equal("b-second", Assert.Single(automatic.Items).Reference.ConnectorId);
        Assert.Equal(ExpectedFallbackHosts, requests);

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
    public async Task FindOptionsGroupOperationsAndRouteOnlyToProvidersThatDeclareTheOption()
    {
        using var http = new HttpClient(new FixtureHandler(uri =>
        {
            Assert.Equal("first.example.test", uri.Host);
            Assert.Equal("/archives", uri.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"items":[{"id":"42","title":"Archive edition"}]}""")
            };
        }));
        WriteManifest("a-first", "first.example.test");
        WriteManifest("b-second", "second.example.test");
        var path = Path.Combine(_fixture.FullName, "a-first", "connector.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        manifest["mediaKinds"]!.AsArray().Add(JsonNode.Parse("""{"id":"fixture-archive","displayName":"Archive"}"""));
        manifest["findOptions"] = JsonNode.Parse("""
            [{"mediaType":"fixture-comic","kind":"fixture-archive","displayName":"Archive editions",
              "description":"Search archived comic editions."}]
            """);
        var operations = manifest["operations"]!.DeepClone();
        operations["search"]!["path"] = "/archives";
        manifest["operationsByKind"] = new JsonObject { ["fixture-archive"] = operations };
        File.WriteAllText(path, manifest.ToJsonString());

        var registry = new ConnectorRegistry(new DeclarativeConnectorTransport(http));
        registry.LoadDefinitions(_fixture.FullName);
        Assert.Collection(registry.CommunitySearchModes,
            mode => Assert.Equal("fixture-comic", mode.Id),
            mode => Assert.Equal(IconPackConnector.Kind, mode.Id));
        var option = Assert.Single(registry.GetFindOptions("fixture-comic"));
        Assert.Equal("Archive editions", option.DisplayName);
        Assert.Equal("Search archived comic editions.", registry.GetFindOption(option.Kind, "a-first").Description);
        Assert.Equal("a-first", Assert.Single(registry.GetSearchProviders(option.Kind)).Id);
        var title = new ParsedTitle("Fixture comic", IdType.None, "", 0);
        var result = await registry.SearchAsync(option.Kind, title);
        Assert.Equal(new MediaReference("a-first", "fixture-archive", "42"), Assert.Single(result.Items).Reference);
        Assert.Equal(ConnectorSearchStatus.Unavailable,
            (await registry.SearchAsync(option.Kind, title, preferredConnectorId: "b-second")).Status);
    }

    [Fact]
    public void ManifestDefaultTakesPrecedenceOverVolumes()
    {
        WriteManifest("fixture-comics", "comics.example.test");
        var path = Path.Combine(_fixture.FullName, "fixture-comics", "connector.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        manifest["mediaKinds"] = JsonNode.Parse("""
            [{"id":"comic","displayName":"Comics"},{"id":"comic-volume","displayName":"Volumes"}]
            """);
        manifest["findOptions"] = JsonNode.Parse("""
            [{"mediaType":"comic","kind":"comic","displayName":"Issues","isDefault":true},
             {"mediaType":"comic","kind":"comic-volume","displayName":"Volumes"}]
            """);
        File.WriteAllText(path, manifest.ToJsonString());

        var registry = new ConnectorRegistry();
        registry.LoadDefinitions(_fixture.FullName);

        Assert.Collection(registry.GetFindOptions("comic"),
            option => Assert.Equal("comic", option.Kind),
            option => Assert.Equal("comic-volume", option.Kind));
    }

    [Fact]
    public async Task FolderIconConnectorSelectsArtworkBySizeAndLooksUpSelectionsById()
    {
        const string source = "https://icons.example.test";
        const string record = """
            {"id":"books-1","title":"Books","assets":[
              {"size":256,"url":"https://icons.example.test/books/256.png"},
              {"size":32,"url":"https://icons.example.test/books/32.png"},
              {"size":128,"url":"https://icons.example.test/books/128.png"}]}
            """;
        WriteManifest("remote-icons", "first.example.test");
        var path = Path.Combine(_fixture.FullName, "remote-icons", "connector.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path))!;
        manifest["mediaKinds"]![0]!["id"] = IconPackConnector.Kind;
        manifest["artworkOrigins"] = new JsonArray(JsonValue.Create(source));
        var poster = JsonNode.Parse("""
            {"thumbnail":"/assets","thumbnailMatch":{"pointer":"/size","equalsValue":"128","valuePointer":"/url"},
             "full":"/assets","fullMatch":{"pointer":"/size","equalsValue":"256","valuePointer":"/url"}}
            """);
        manifest["operations"]!["search"]!["mapping"]!["posterUrl"] = poster!.DeepClone();
        manifest["operations"]!["lookupById"]!["mapping"]!["posterUrl"] = poster;
        File.WriteAllText(path, manifest.ToJsonString());

        using var http = new HttpClient(new FixtureHandler(uri => uri.AbsolutePath switch
        {
            "/search" when uri.Query == "?q=Books" =>
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"items\":[{record}]}}") },
            "/issue/books-1" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(record) },
            "/books/128.png" => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException($"Unexpected request {uri}")
        }));
        var registry = new ConnectorRegistry(new DeclarativeConnectorTransport(http));
        registry.LoadDefinitions(_fixture.FullName);
        Assert.Equal("remote-icons", Assert.Single(registry.GetSearchProviders(IconPackConnector.Kind)).Id);

        var search = await registry.SearchAsync(IconPackConnector.Kind, new("Books", IdType.None, "", 0), "remote-icons");
        var match = Assert.Single(search.Items);
        Assert.Equal(source + "/books/128.png", match.Poster.PreviewSourceUrl);
        Assert.Equal(source + "/books/256.png", match.Poster.FullUrl);
        Assert.False(registry.CanBrowseArtwork(match));
        var reopened = await registry.LookupAsync(match.Reference);
        Assert.Equal(match.Poster.FullUrl, Assert.Single(reopened.Items).Poster.FullUrl);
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
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(send(request.RequestUri!));
        }
    }
}
