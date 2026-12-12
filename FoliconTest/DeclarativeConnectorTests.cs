#nullable enable

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using FoliCon.Models.Data;
using FoliCon.Models.Enums;
using FoliCon.Modules.Connectors;

namespace FoliconTest;

public sealed class DeclarativeConnectorTests
{
    private static string ReferencePath => Path.Combine(AppContext.BaseDirectory,
        "Fixtures", "Connectors", "open-library", "connector.json");

    private static string DirectDefinition(string id) => Path.Combine(AppContext.BaseDirectory,
        "Fixtures", "DirectConnectors", id, "connector.json");

    [Fact]
    public async Task SearchRetriesWhenProviderReturnsInvalidItems()
    {
        var requests = 0;
        using var http = new HttpClient(new FixtureHandler((_, _) => Task.FromResult(JsonResponse(
            ++requests == 1 ? "{}" : """{"docs":[{"key":"/works/OL1W","title":"Recovered"}]}"""))));
        var connector = new DeclarativeMediaConnector(DeclarativeConnectorDefinition.Load(ReferencePath),
            new DeclarativeConnectorTransport(http));
        var title = new ParsedTitle("Recovered", IdType.None, "", 0);

        Assert.Equal(ConnectorSearchStatus.Failed, (await connector.SearchAsync("book", title)).Status);
        Assert.Equal("Recovered", Assert.Single((await connector.SearchAsync("book", title)).Items).Title);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"key":"/works/OL2W","title":"Wrong work"}""")]
    [InlineData("""{"key":"/works/OL1W"}""")]
    public async Task InvalidLookupResponsesAreRetriedAndValidResultsAreCached(string invalidResponse)
    {
        var requests = 0;
        using var http = new HttpClient(new FixtureHandler((_, _) => Task.FromResult(JsonResponse(
            ++requests == 1 ? invalidResponse : """{"key":"/works/OL1W","title":"Recovered"}"""))));
        var connector = new DeclarativeMediaConnector(DeclarativeConnectorDefinition.Load(ReferencePath),
            new DeclarativeConnectorTransport(http));
        var reference = new MediaReference("open-library", "book", "OL1W");

        Assert.Equal(ConnectorSearchStatus.Empty, (await connector.LookupAsync(reference)).Status);
        Assert.Equal("Recovered", Assert.Single((await connector.LookupAsync(reference)).Items).Title);
        Assert.Equal(reference, Assert.Single((await connector.LookupAsync(reference)).Items).Reference);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OversizedDimensionsAreAllowedForOriginalPreviewsButRejectedForIconCreation()
    {
        const int side = 3500;
        var pixels = System.Windows.Media.Imaging.BitmapSource.Create(side, side, 96, 96,
            System.Windows.Media.PixelFormats.Gray8, null, new byte[side * side], side);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(pixels));
        using var png = new MemoryStream();
        encoder.Save(png);
        using var http = new HttpClient(new FixtureHandler((_, _) =>
        {
            var content = new ByteArrayContent(png.ToArray());
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        var transport = new DeclarativeConnectorTransport(http);
        var origin = new Uri("https://covers.example.test");
        var cover = new Uri(origin, $"{Guid.NewGuid():N}.png");
        var preview = await transport.CachePreviewAsync(cover, origin, [], CancellationToken.None, original: true);
        var destination = Path.Combine(Path.GetDirectoryName(preview)!, $"{Guid.NewGuid():N}.png");
        try
        {
            Assert.True(File.Exists(preview));
            await Assert.ThrowsAsync<InvalidDataException>(
                () => transport.DownloadPosterAsync(cover, origin, destination, [], CancellationToken.None));
            Assert.False(File.Exists(destination));
        }
        finally
        {
            File.Delete(preview);
            File.Delete(destination);
        }
    }

    [Fact]
    public async Task AniListBindsTypedGraphQlVariablesAndKeepsQueriesAndPagesDistinct()
    {
        const string title = "Cowboy \"Bebop\"";
        const string cover = "https://s4.anilist.co/file/folicon-test/cover-1.png";
        const string item = """{"id":1,"title":{"english":null,"romaji":"Cowboy Bebop"},"startDate":{"year":1998},"description":"<p>A bounty hunter.</p>","coverImage":{"large":"https://s4.anilist.co/file/folicon-test/cover-1.png","extraLarge":"https://s4.anilist.co/file/folicon-test/cover-1.png"},"trailer":{"id":"OhNwckCLzis\t","site":"youtube"}}""";
        const string mangaItem = """{"id":2,"title":{"english":"Berserk"}}""";
        var calls = new List<(string Type, int Page)>();
        using var http = new HttpClient(new FixtureHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsoluteUri == cover)
            {
                return ImageResponse();
            }

            Assert.Equal("https://graphql.anilist.co/", request.RequestUri.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            var root = doc.RootElement;
            Assert.Equal("FoliCon", root.GetProperty("operationName").GetString());
            var query = root.GetProperty("query").GetString()!;
            var fields = root.GetProperty("variables");
            var manga = query.Contains("type: MANGA", StringComparison.Ordinal);
            if (fields.TryGetProperty("id", out var id))
            {
                if (manga)
                {
                    Assert.Equal(2, id.GetInt32());
                    calls.Add(("manga lookup", 0));
                    return JsonResponse("{\"data\":{\"Media\":" + mangaItem + "}}");
                }

                Assert.Equal(1, id.GetInt32());
                Assert.Contains("trailer { id site }", query);
                calls.Add(("lookup", 0));
                return JsonResponse("{\"data\":{\"Media\":" + item + "}}");
            }

            Assert.Equal(manga ? "Berserk" : title, fields.GetProperty("title").GetString());
            var page = fields.GetProperty("page").GetInt32();
            Assert.Equal(12, fields.GetProperty("perPage").GetInt32());
            Assert.Contains(manga ? "type: MANGA" : "type: ANIME", query);
            calls.Add((manga ? "manga" : "anime", page));
            var more = !manga && page == 1 ? "true" : "false";
            return JsonResponse("{\"data\":{\"Page\":{\"pageInfo\":{\"hasNextPage\":" + more + "},\"media\":[" +
                (manga ? mangaItem : item) + "]}}}");
        }));
        var connector = new DeclarativeMediaConnector(DeclarativeConnectorDefinition.Load(DirectDefinition("anilist")),
            new DeclarativeConnectorTransport(http));
        var parsed = new ParsedTitle(title, IdType.None, "", 0);
        var first = await connector.SearchAsync("anime", parsed);
        var match = Assert.Single(first.Items);
        Assert.Equal(new MediaReference("anilist", "anime", "1"), match.Reference);
        Assert.Equal("Cowboy Bebop", match.Title);
        Assert.Equal(1998, match.Year);
        Assert.Equal(cover, match.Poster.FullUrl);
        Assert.Equal("A bounty hunter.", match.Overview);
        Assert.NotNull(first.NextPage);
        Assert.Null((await first.NextPage!(CancellationToken.None)).NextPage);
        var mangaMatch = Assert.Single((await connector.SearchAsync("manga",
            new ParsedTitle("Berserk", IdType.None, "", 0))).Items);
        Assert.Equal(new MediaReference("anilist", "manga", "2"), mangaMatch.Reference);
        Assert.Equal("Berserk", mangaMatch.Title);
        Assert.Equal("https://www.youtube.com/embed/OhNwckCLzis",
            Assert.Single(await connector.GetVideosAsync(match.Reference)).Url);
        var reopened = Assert.Single((await connector.LookupAsync(match.Reference)).Items);
        Assert.Equal(match.Reference, reopened.Reference);
        Assert.True(File.Exists(reopened.Poster.ThumbnailUrl));
        Assert.Equal(mangaMatch.Reference, Assert.Single((await connector.LookupAsync(mangaMatch.Reference)).Items).Reference);
        Assert.Empty(await connector.GetVideosAsync(mangaMatch.Reference));
        Assert.Equal([("anime", 1), ("anime", 2), ("manga", 1), ("lookup", 0), ("manga lookup", 0)], calls);

        var registry = new ConnectorRegistry();
        registry.LoadDefinitions(Path.Combine(AppContext.BaseDirectory, "Fixtures", "DirectConnectors"));
        Assert.Equal(["anilist", "mangadex"], registry.GetSearchProviders("manga").Select(provider => provider.Id).ToArray());
    }

    [Fact]
    public async Task MangaDexSelectsTheCoverRelationshipAndReopensByStableId()
    {
        const string id = "259dfd8a-f06a-4825-8fa6-a2dcd7274230";
        const int originalLength = 9 * 1024 * 1024;
        var filename = Guid.NewGuid().ToString("N") + ".png";
        var cover = $"https://uploads.mangadex.org/covers/{id}/{filename}";
        var item = $$$"""{"id":"{{{id}}}","attributes":{"title":{"ja-ro":"Berserk"}},"relationships":[{"type":"author","attributes":{"fileName":"wrong.jpg"}},{"type":"cover_art","attributes":{"fileName":"{{{filename}}}"}}]}""";
        using var http = new HttpClient(new FixtureHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            HttpResponseMessage response;
            if (uri.AbsoluteUri == cover + ".256.jpg" || uri.AbsoluteUri == cover + ".512.jpg")
            {
                response = ImageResponse();
            }
            else if (uri.AbsoluteUri == cover)
            {
                response = ImageResponse(originalLength);
            }
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("api.mangadex.org", uri.Host);
                Assert.Contains("includes%5B%5D=cover_art", uri.Query, StringComparison.Ordinal);
                if (uri.AbsolutePath == "/manga")
                {
                    Assert.Contains("title=Berserk", uri.Query, StringComparison.Ordinal);
                    Assert.Contains("offset=0", uri.Query, StringComparison.Ordinal);
                    response = JsonResponse("{\"total\":1,\"data\":[" + item + "]}");
                }
                else
                {
                    Assert.Equal($"/manga/{id}", uri.AbsolutePath);
                    response = JsonResponse("{\"data\":" + item + "}");
                }
            }

            return Task.FromResult(response);
        }));
        var connector = new DeclarativeMediaConnector(DeclarativeConnectorDefinition.Load(DirectDefinition("mangadex")),
            new DeclarativeConnectorTransport(http));

        var result = await connector.SearchAsync("manga", new ParsedTitle("Berserk", IdType.None, "", 0));
        var match = Assert.Single(result.Items);
        Assert.Equal(new MediaReference("mangadex", "manga", id), match.Reference);
        Assert.Equal("Berserk", match.Title);
        Assert.Equal(cover + ".512.jpg", match.Poster.FullUrl);
        var reopened = Assert.Single((await connector.LookupAsync(match.Reference)).Items);
        Assert.Equal(match.Reference, reopened.Reference);
        Assert.Equal(cover + ".512.jpg", reopened.Poster.FullUrl);
        Assert.Equal(cover, match.Poster.OriginalUrl);
        Assert.Equal(cover, reopened.Poster.OriginalUrl);
        Assert.True(File.Exists(reopened.Poster.ThumbnailUrl));
        var original = new Uri(reopened.Poster.OriginalUrl);
        var preview = await connector.PreviewPosterAsync(original, CancellationToken.None, original: true);
        Assert.Equal(originalLength, new FileInfo(preview).Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => connector.PreviewPosterAsync(original, CancellationToken.None));

        var iconArtwork = Path.Combine(Path.GetDirectoryName(preview)!, $"{Guid.NewGuid():N}.jpg");
        try
        {
            await connector.DownloadPosterAsync(original, iconArtwork, CancellationToken.None);
            Assert.Equal(originalLength, new FileInfo(iconArtwork).Length);
        }
        finally
        {
            File.Delete(iconArtwork);
        }
    }

    [Theory]
    [InlineData("mutation FoliCon { mutate }")]
    [InlineData("query Arbitrary { data }")]
    public void RejectsGraphQlDocumentsWithoutTheReadOnlyOperation(string document)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(DirectDefinition("anilist")))!;
        manifest["operations"]!["search"]!["graphQl"]!["document"] = document;
        Assert.Throws<InvalidDataException>(() => DeclarativeConnectorDefinition.Parse(JsonSerializer.SerializeToUtf8Bytes(manifest)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MusicBrainzSearchesReleaseGroupsPagesAndReopensWithArchiveArtwork(bool singleGroupImage)
    {
        const string title = "Abbey Road";
        var id = Guid.NewGuid().ToString();
        const string editionId = "00112233-4455-6677-8899-aabbccddeeff";
        const string release = "/ws/2/release-group";
        var cover = "https://coverartarchive.org/release-group/" + id + "/front";
        var item = $$"""{"id":"{{id}}","title":"Abbey Road","first-release-date":"1969-09-26","artist-credit":[{"name":"The Beatles"}]}""";
        const string galleryBase = "https://coverartarchive.org/release/record/";
        const string front = """{"image":"http://coverartarchive.org/release/record/front.jpg","thumbnails":{"250":"http://coverartarchive.org/release/record/front-250.jpg","500":"http://coverartarchive.org/release/record/front-500.jpg"}}""";
        const string back = """{"image":"http://coverartarchive.org/release/record/back.jpg","thumbnails":{"250":"http://coverartarchive.org/release/record/back-250.jpg","500":"http://coverartarchive.org/release/record/back-500.jpg"}}""";
        const string editionIndex = "https://archive.org/download/mbid-fixture/index.json";
        var galleryRequests = 0;
        var editionRequests = 0;
        var offsets = new List<string>();
        var artwork = new List<Uri>();
        using var http = new HttpClient(new FixtureHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            Assert.Equal(HttpMethod.Get, request.Method);
            if (uri.Host == "musicbrainz.org")
            {
                var version = typeof(DeclarativeConnectorTransport).Assembly.GetName().Version!.ToString(3);
                Assert.Equal($"FoliCon/{version} (https://folicon.app)", request.Headers.UserAgent.ToString());
                Assert.Contains("fmt=json", uri.Query, StringComparison.Ordinal);
                if (uri.AbsolutePath == $"{release}/{id}")
                {
                    Assert.Contains("inc=releases", uri.Query, StringComparison.Ordinal);
                    return Task.FromResult(JsonResponse(item[..^1] + $$""","releases":[{"id":"{{editionId}}"}]}"""));
                }

                Assert.Equal(release, uri.AbsolutePath);
                Assert.Contains("query=Abbey%20Road", uri.Query, StringComparison.Ordinal);
                Assert.Contains("limit=12", uri.Query, StringComparison.Ordinal);
                offsets.Add(uri.Query);
                var rows = uri.Query.Contains("offset=0", StringComparison.Ordinal) ? 12 : 1;
                return Task.FromResult(JsonResponse("{\"count\":13,\"release-groups\":[" +
                    string.Join(",", Enumerable.Repeat(item, rows)) + "]}"));
            }

            if (uri.Host == "coverartarchive.org" && uri.AbsolutePath == $"/release-group/{id}/")
            {
                galleryRequests++;
                Assert.Null(request.Headers.Authorization);
                return Task.FromResult(JsonResponse("{\"images\":[" + front + (singleGroupImage ? "" : "," + back) + "]}"));
            }

            if (uri.Host == "coverartarchive.org" && uri.AbsolutePath == $"/release/{editionId}/")
            {
                editionRequests++;
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri(editionIndex);
                return Task.FromResult(redirect);
            }

            if (uri.AbsoluteUri == editionIndex)
            {
                return Task.FromResult(JsonResponse("{\"images\":[" + front + "," + back + "]}"));
            }

            artwork.Add(uri);
            var destination = uri.Host switch
            {
                "coverartarchive.org" => "https://archive.org/download/mbid-fixture/cover.jpg",
                "archive.org" => "https://ia801900.us.archive.org/7/items/mbid-fixture/cover.jpg",
                _ => null
            };
            if (destination == null)
            {
                Assert.Equal("ia801900.us.archive.org", uri.Host);
                return Task.FromResult(ImageResponse());
            }

            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri(destination);
            return Task.FromResult(response);
        }));
        var connector = new DeclarativeMediaConnector(DeclarativeConnectorDefinition.Load(DirectDefinition("musicbrainz")),
            new DeclarativeConnectorTransport(http));

        var first = await connector.SearchAsync("music", new ParsedTitle(title, IdType.None, "", 0));
        Assert.Contains("offset=0", Assert.Single(offsets), StringComparison.Ordinal);
        Assert.Equal(13, first.TotalCount);
        Assert.NotNull(first.NextPage);
        var match = Assert.Single((await first.NextPage!(CancellationToken.None)).Items);
        Assert.Contains("offset=12", offsets[1], StringComparison.Ordinal);
        Assert.Equal(new MediaReference("musicbrainz", "music", id), match.Reference);
        Assert.Equal(title, match.Title);
        Assert.Equal("The Beatles", match.Overview);
        Assert.Equal(1969, match.Year);
        Assert.Equal(cover + "-500", match.Poster.FullUrl);
        Assert.Equal(cover, match.Poster.OriginalUrl);
        Assert.Equal(0, galleryRequests);

        var gallery = await connector.GetArtworkAsync(match);
        Assert.Equal(1, galleryRequests);
        Assert.Equal(singleGroupImage ? 1 : 0, editionRequests);
        Assert.Equal([galleryBase + "front-500.jpg", galleryBase + "back-500.jpg"],
            gallery.Select(image => image.FullUrl).ToArray());
        Assert.Equal(galleryBase + "back-250.jpg", gallery[1].PreviewSourceUrl);
        Assert.Equal(galleryBase + "back.jpg", gallery[1].OriginalUrl);

        var reopened = Assert.Single((await connector.LookupAsync(match.Reference)).Items);
        Assert.Equal(match.Reference, reopened.Reference);
        Assert.True(File.Exists(reopened.Poster.ThumbnailUrl));
        Assert.Equal(cover + "-250", artwork[0].AbsoluteUri);
        Assert.Equal(["coverartarchive.org", "archive.org", "ia801900.us.archive.org"],
            artwork.Select(uri => uri.Host).ToArray());
    }

    [Theory]
    [InlineData("https://dn721805.ca.archive.org/0/items/mbid-fixture/cover.jpg", true)]
    [InlineData("https://ia801900.us.archive.org/12/items/mbid-fixture/cover.jpg", true)]
    [InlineData("https://ia801900.us.archive.org/a/items/mbid-fixture/cover.jpg", false)]
    [InlineData("https://ia801900.us.archive.org/12/other/cover.jpg", false)]
    [InlineData("https://ia801900.us.archive.org.example.org/12/items/cover.jpg", false)]
    public void MusicBrainzArtworkAllowsOnlyDeclaredArchiveShardPaths(string url, bool expected)
    {
        var definition = DeclarativeConnectorDefinition.Load(DirectDefinition("musicbrainz"));
        Assert.Equal(expected, DeclarativeConnectorTransport.IsAllowedDestination(
            new Uri(url), new Uri("https://coverartarchive.org"), true, definition.ArtworkRedirects!));
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static HttpResponseMessage ImageResponse(int minimumLength = 0)
    {
        var bytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/pnQAAAAASUVORK5CYII=");
        if (bytes.Length < minimumLength)
        {
            Array.Resize(ref bytes, minimumLength);
        }

        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return respond(request, cancellationToken);
        }
    }

    [Theory]
    [InlineData("pageParameter", "page", 1, 2)]
    [InlineData("offsetParameter", "offset", 0, 2)]
    public async Task SearchOnlyRequestsTheNextPageWhenInvoked(string binding, string parameter, int firstPosition, int secondPosition)
    {
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(ReferencePath))!;
        var search = manifest["operations"]!["search"]!;
        search["query"]!.AsObject().Remove("limit");
        search["pagination"] = JsonNode.Parse($$"""{"{{binding}}":"{{parameter}}","pageSizeParameter":"limit","pageSize":2}""");
        var definition = DeclarativeConnectorDefinition.Parse(JsonSerializer.SerializeToUtf8Bytes(manifest));
        var pages = new List<int>();
        using var http = new HttpClient(new PagingHandler(uri =>
        {
            Assert.Equal("openlibrary.org", uri.Host);
            Assert.Contains("title=The%20Hobbit", uri.Query, StringComparison.Ordinal);
            Assert.Contains("limit=2", uri.Query, StringComparison.Ordinal);
            var position = uri.Query.Contains($"{parameter}={firstPosition}", StringComparison.Ordinal)
                ? firstPosition : secondPosition;
            Assert.Contains($"{parameter}={position}", uri.Query, StringComparison.Ordinal);
            pages.Add(position);
            return position == firstPosition
                ? """{"numFound":3,"docs":[{"key":"/works/OL1W","title":"The Hobbit"},{"key":"/works/OL2W","title":"The Hobbit Companion"}]}"""
                : """{"numFound":3,"docs":[{"key":"/works/OL3W","title":"A Guide to The Hobbit"}]}""";
        }));
        var connector = new DeclarativeMediaConnector(definition, new DeclarativeConnectorTransport(http));

        var first = await connector.SearchAsync("book", new ParsedTitle("The Hobbit", IdType.None, "", 0));
        Assert.Equal([firstPosition], pages);
        Assert.Equal(3, first.TotalCount);
        Assert.Equal(2, first.Items.Count);
        Assert.NotNull(first.NextPage);

        var second = await first.NextPage!(CancellationToken.None);
        Assert.Equal([firstPosition, secondPosition], pages);
        Assert.Equal(new MediaReference("open-library", "book", "OL3W"), Assert.Single(second.Items).Reference);
        Assert.Null(second.NextPage);
    }

    [Fact]
    public void RejectsPageParametersThatCollideWithExistingQueryBindings()
    {
        var manifest = JsonNode.Parse(File.ReadAllText(ReferencePath))!;
        manifest["operations"]!["search"]!["pagination"] =
            JsonNode.Parse("""{"pageParameter":"page","pageSizeParameter":"limit","pageSize":2}""");
        Assert.Throws<InvalidDataException>(() => DeclarativeConnectorDefinition.Parse(JsonSerializer.SerializeToUtf8Bytes(manifest)));
    }

    private sealed class PagingHandler(Func<Uri, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(JsonResponse(respond(request.RequestUri!)));
        }
    }

    [Theory]
    [InlineData("OL27482W")]
    [InlineData("\u66F81")]
    [InlineData("'book-1'")]
    public async Task DiscoversTheReferenceDefinitionAndPreservesItsOpaqueSavedId(string itemId)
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
            var selected = new MediaReference("open-library", "book", itemId);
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
