#nullable enable

using System.IO;
using System.Net;
using System.Text.Json;
using FoliCon.Modules.Connectors;

namespace FoliconTest;

public sealed class DeclarativeConnectorTests
{
    private static string ReferencePath => Path.Combine(AppContext.BaseDirectory,
        "Fixtures", "Connectors", "open-library", "connector.json");

    [Fact]
    public async Task DiscoversTheReferenceDefinitionAndPreservesItsOpaqueSavedId()
    {
        var definition = DeclarativeConnectorDefinition.Load(ReferencePath);
        Assert.Equal("Open Library", definition.DisplayName);
        Assert.Equal("book", Assert.Single(definition.MediaKinds).Id);

        var registry = new ConnectorRegistry();
        registry.LoadDefinitions(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Connectors"));
        Assert.Equal("open-library", registry.GetSearchConnectorId("book"));
        Assert.True(registry.IsConfigured("book"));
        Assert.False(registry.KnowsSearchMode("unknown"));

        var folder = Directory.CreateTempSubdirectory("folicon-book-metadata-");
        try
        {
            var selected = new MediaReference("open-library", "book", "OL27482W");
            Assert.True(ConnectorFolderMetadata.TrySave(folder.FullName, selected));
            Assert.Equal((true, selected), ConnectorFolderMetadata.Read(folder.FullName));
            var unavailable = await new ConnectorRegistry().LookupAsync(selected);
            Assert.Equal(ConnectorSearchStatus.Unavailable, unavailable.Status);
            Assert.Equal("open-library", unavailable.ConnectorId);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("\"schemaVersion\": 1", "\"schemaVersion\": 2")]
    [InlineData("\"id\": \"open-library\"", "\"id\": \"tmdb\"")]
    [InlineData("\"method\": \"GET\"", "\"method\": \"POST\"")]
    [InlineData("\"path\": \"/search.json\"", "\"path\": \"https://example.test/search.json\"")]
    [InlineData("\"path\": \"/works/{id}.json\"", "\"path\": \"/works/missing-id.json\"")]
    [InlineData("\"https://covers.openlibrary.org\"", "\"https://other.example\"")]
    [InlineData("\"type\": \"none\"", "\"type\": \"apiKey\"")]
    public void RejectsInvalidDefinitions(string original, string invalid)
    {
        var folder = Directory.CreateTempSubdirectory("folicon-connector-schema-");
        try
        {
            var path = Path.Combine(folder.FullName, "connector.json");
            var json = File.ReadAllText(ReferencePath);
            Assert.Contains(original, json);
            File.WriteAllText(path, json.Replace(original, invalid, StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => DeclarativeConnectorDefinition.Load(path));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SelectsJsonPointerFieldsAndArrayElements()
    {
        using var document = JsonDocument.Parse("""{ "a/b": { "~field": [ { "title": "The Hobbit" } ] } }""");
        var root = document.RootElement;
        Assert.Equal("The Hobbit", DeclarativeMediaConnector.Select(root, "/a~1b/~0field/0/title").GetString());
        Assert.Equal(JsonValueKind.Undefined, DeclarativeMediaConnector.Select(root, "/a~1b/~0field/3/title").ValueKind);
    }

    [Theory]
    [InlineData("""{"description":"A test synopsis."}""", "A test synopsis.")]
    [InlineData("""{"description":{"type":"/type/text","value":"A test synopsis."}}""", "A test synopsis.")]
    [InlineData("""{"description":null}""", null)]
    [InlineData("""{"title":"A book with no description"}""", null)]
    public void ReadsOverviewInBothProviderFormats(string json, string? expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, DeclarativeMediaConnector.ReadOverview(document.RootElement, "/description"));
    }

    [Theory]
    [InlineData("https://archive.org/download/l_covers_0008/covers.zip/0008315603-L.jpg", true, true)]
    [InlineData("https://ia802809.us.archive.org/view_archive.php?file=0008315603-L.jpg", true, true)]
    [InlineData("https://ia802809.us.archive.org/view_archive.php?file=0008315603-L.jpg", false, false)]
    [InlineData("https://archive.org/about", true, false)]
    [InlineData("https://ia802809.us.archive.org/other", true, false)]
    [InlineData("https://example.org/view_archive.php", true, false)]
    [InlineData("https://host.us.archive.org/view_archive.php", true, false)]
    [InlineData("http://archive.org/download/book-cover.jpg", true, false)]
    public void RestrictsCoverRedirectsToDeclaredArchiveDestinations(string url, bool isRedirect, bool expected)
    {
        var definition = DeclarativeConnectorDefinition.Load(ReferencePath);
        var origin = new Uri("https://covers.openlibrary.org");
        Assert.Equal(expected, DeclarativeConnectorTransport.IsAllowedDestination(
            new Uri(url), origin, isRedirect, definition.ArtworkRedirects!));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("192.168.0.1")]
    [InlineData("169.254.1.2")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    public void DisallowsNonpublicAddresses(string address) =>
        Assert.False(DeclarativeConnectorTransport.IsPublicAddress(IPAddress.Parse(address)));
}
