#nullable enable

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using FoliCon.Models.Data;
using FoliCon.Models.Enums;
using FoliCon.Modules.Configuration;
using FoliCon.Modules.Connectors;

namespace FoliconTest;

public sealed class ConnectorAuthenticationTests
{
    private const string TestKey = "connector-fixture-key";

    [Fact]
    public void MissingKeyPointsToConnectorCredentialsAndRejectedKeyDoesNot()
    {
        const string connector = "fixture-connector";
        var registry = new ConnectorRegistry();
        var missing = ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.CredentialsMissing) with { ConnectorId = connector };
        var rejected = ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.AuthenticationRequired) with { ConnectorId = connector };

        var guidance = PosterSearchStatusMessage.Get(missing, "Search title", registry);
        Assert.Contains(connector, guidance, StringComparison.Ordinal);
        Assert.Contains("Connector credentials", guidance, StringComparison.Ordinal);
        Assert.DoesNotContain("Connector credentials", PosterSearchStatusMessage.Get(rejected, "Search title", registry),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-base64!")]
    [InlineData("bm90IGVuY3J5cHRlZA==")]
    public void UnreadableStoredKeyIsMissingWhileLegacyPlaintextStillLoads(string value)
    {
        var json = JsonSerializer.Serialize(new
        {
            ComicVineApiKey = value,
            ConnectorCredentials = new Dictionary<string, object> { ["fixture"] = new { ApiKey = value } }
        });
        var settings = JsonSerializer.Deserialize<AppConfig>(json)!;

        Assert.Null(settings.ConnectorCredentials["fixture"].ApiKey);
        var legacyScope = ConnectorCredentialScope.From("comic-vine", "https://comicvine.gamespot.com",
            new ConnectorAuthentication("apiKey", "query", "api_key"));
        Assert.Equal(value, settings.ReadConnectorKey(legacyScope));
    }

    [Fact]
    public void StoredConnectorKeyRoundTripsThroughDpapi()
    {
        var json = JsonSerializer.Serialize(new StoredConnectorCredential { ApiKey = TestKey });

        Assert.DoesNotContain(TestKey, json, StringComparison.Ordinal);
        Assert.Equal(TestKey, JsonSerializer.Deserialize<StoredConnectorCredential>(json)?.ApiKey);
    }

    [Fact]
    public async Task HeaderAuthenticationWorksForANewManifestWithoutProviderSpecificCode()
    {
        var folder = Directory.CreateTempSubdirectory("folicon-header-connector-");
        try
        {
            var manifest = Path.Combine(folder.FullName, "connector.json");
            await File.WriteAllTextAsync(manifest, """
                {
                  "schemaVersion": 1,
                  "id": "header-fixture",
                  "version": "1.0.0",
                  "displayName": "Header Fixture",
                  "mediaKinds": [{"id":"fixture-book","displayName":"Fixture Books"}],
                  "apiOrigin": "https://books.example.test",
                  "artworkOrigins": [],
                  "auth": {"type":"apiKey","placement":"header","name":"Authorization","valuePrefix":"Bearer "},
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

            var definition = DeclarativeConnectorDefinition.Load(manifest);
            var calls = 0;
            using var client = new HttpClient(new TestHandler(request =>
            {
                Assert.Equal("books.example.test", request.RequestUri!.Host);
                Assert.DoesNotContain(TestKey, request.RequestUri.Query);
                Assert.Equal("Bearer " + TestKey, Assert.Single(request.Headers.GetValues("Authorization")));
                Interlocked.Increment(ref calls);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"items":[{"id":"book-1","title":"Fixture Book"}]}""",
                        Encoding.UTF8, "application/json")
                };
            }));
            var connector = new DeclarativeMediaConnector(definition, new DeclarativeConnectorTransport(client), () => TestKey);

            var result = await connector.SearchAsync("fixture-book", new ParsedTitle("Fixture Book", IdType.None, "", 0));
            Assert.Equal(new MediaReference("header-fixture", "fixture-book", "book-1"),
                Assert.Single(result.Items).Reference);
            Assert.Equal(1, calls);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HeaderCredentialsAreNeverSentToAnotherOrigin()
    {
        using var client = new HttpClient(new TestHandler(_ => throw new InvalidOperationException("Unexpected request.")));
        var transport = new DeclarativeConnectorTransport(client);
        var auth = new ConnectorAuthentication("apiKey", "header", "X-API-Key");

        await Assert.ThrowsAsync<InvalidDataException>(() => transport.GetAuthenticatedJsonAsync(
            new Uri("https://other.example.test/search"), new Uri("https://books.example.test"), auth, TestKey,
            CancellationToken.None));
        Assert.False(new ConnectorAuthentication("apiKey", "header", "Host").IsValid());
    }

    [Fact]
    public void LegacyComicVineKeyMigratesOnlyToItsOriginalApiScope()
    {
        var settings = JsonSerializer.Deserialize<AppConfig>(
            """{"ComicVineApiKey":"fixture-key-from-older-settings"}""")!;
        var queryAuth = new ConnectorAuthentication("apiKey", "query", "api_key");

        Assert.Null(settings.ComicVineApiKey);
        Assert.Equal("fixture-key-from-older-settings", settings.ReadConnectorKey(
            ConnectorCredentialScope.From("comic-vine", "https://comicvine.gamespot.com/", queryAuth)));
        Assert.Null(settings.ReadConnectorKey(
            ConnectorCredentialScope.From("comic-vine", "https://other.example.test", queryAuth)));
        Assert.Null(settings.ReadConnectorKey(ConnectorCredentialScope.From("comic-vine", "https://comicvine.gamespot.com",
            new ConnectorAuthentication("apiKey", "header", "Authorization"))));
        Assert.Null(settings.ReadConnectorKey(
            ConnectorCredentialScope.From("another-connector", "https://comicvine.gamespot.com", queryAuth)));
    }

    private sealed class TestHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(send(request));
        }
    }
}
