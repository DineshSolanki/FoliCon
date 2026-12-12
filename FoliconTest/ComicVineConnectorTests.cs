#nullable enable

using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FoliCon.Models.Constants;
using FoliCon.Models.Data;
using FoliCon.Models.Enums;
using FoliCon.Modules.Connectors;

namespace FoliconTest;

public sealed class ComicVineConnectorTests
{
    private const string TestKey = "fixture-key-not-a-real-api-credential";
    private static readonly Uri ApiOrigin = new("https://comicvine.gamespot.com");
    private static readonly string ManifestPath =
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "Connectors", "comic-vine", "connector.json");

    private static DeclarativeConnectorDefinition LoadDefinition(string? volumeTitlePattern = null)
    {
        if (volumeTitlePattern == null)
        {
            return DeclarativeConnectorDefinition.Load(ManifestPath);
        }

        var manifest = JsonNode.Parse(File.ReadAllText(ManifestPath))!;
        manifest["operationsByKind"]!["comic-volume"]!["search"]!["titlePatterns"] = new JsonArray(volumeTitlePattern);
        return DeclarativeConnectorDefinition.Parse(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
    }

    [Fact]
    public async Task SearchesIssuesLooksUpSavedIdAndDownloadsCoverWithoutSendingKeyToCdn()
    {
        var calls = new List<Uri>();
        var cdnHeaders = new List<string>();
        using var http = new HttpClient(new RequestFixtureHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "comicvine1.cbsistatic.com")
            {
                cdnHeaders.Add(request.Headers.ToString());
            }
            calls.Add(uri);
            if (uri.Host == "comicvine1.cbsistatic.com")
            {
                var content = new ByteArrayContent(Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/pnQAAAAASUVORK5CYII="));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            if (uri.Host == ApiOrigin.Host)
            {
                var variants = string.Join(",", Enumerable.Range(1, 9).Select(index =>
                    $$"""{"original_url":"https://comicvine1.cbsistatic.com/a/uploads/original/variant-{{index}}.png"}"""));
                var issue = $$$"""
                    {
                      "id": 14582,
                      "name": null,
                      "volume": {"name": "Master of Kung Fu"},
                      "issue_number": "30",
                      "cover_date": "1975-07-01",
                      "deck": "Brief synopsis",
                      "description": "<p>An issue &amp; its <b>story</b>.</p>",
                      "image": {
                        "small_url": "https://comicvine1.cbsistatic.com/a/uploads/scale_small/sample.png",
                        "original_url": "https://comicvine1.cbsistatic.com/a/uploads/original/sample.png"
                      },
                      "associated_images": [
                        {"original_url": "https://comicvine1.cbsistatic.com/a/uploads/original/sample.png"},
                        {{{variants}}},
                        {"original_url": "https://comicvine1.cbsistatic.com/a/uploads/original/variant-1.png"},
                        {"original_url": "https://unapproved.example.org/unknown.png"}
                      ],
                      "site_detail_url": "https://comicvine.gamespot.com/example/4000-14582/"
                    }
                    """;
                var payload = uri.AbsolutePath == "/api/search/"
                    ? $$"""{"status_code":1,"number_of_total_results":1,"results":[{{issue}}]}"""
                    : $$"""{"status_code":1,"results":{{issue}}}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }

            throw new InvalidOperationException("Unexpected fixture host.");
        }));
        var connector = new DeclarativeMediaConnector(LoadDefinition(), new DeclarativeConnectorTransport(http), () => TestKey);
        Assert.True(connector.HasCredentials);

        var results = await connector.SearchAsync("comic", new ParsedTitle("Master of Kung Fu & allies", IdType.None, "", 0));
        var issueItem = Assert.Single(results.Items);
        Assert.Equal("Master of Kung Fu #30", issueItem.Title);
        Assert.Equal(1975, issueItem.Year);
        Assert.Equal("Brief synopsis", issueItem.Overview);
        Assert.Equal(new MediaReference("comic-vine", "comic", "14582"), issueItem.Reference);
        Assert.Equal("Comic Vine", issueItem.SourceName);
        Assert.Equal("https://comicvine.gamespot.com/example/4000-14582/", issueItem.SourceUrl);
        Assert.NotNull(issueItem.Poster);
        Assert.Empty(issueItem.Poster.ThumbnailUrl);
        Assert.NotNull(issueItem.Poster.PreviewSourceUrl);
        Assert.Single(calls);

        var details = Assert.Single((await connector.LookupAsync(issueItem.Reference)).Items);
        Assert.Equal(issueItem.Reference, details.Reference);
        Assert.Equal("An issue & its story.", details.Overview);

        var artwork = await connector.GetArtworkAsync(issueItem);
        const string artworkBase = "https://comicvine1.cbsistatic.com/a/uploads/original/";
        Assert.Equal(Enumerable.Range(1, 9).Select(index => $"{artworkBase}variant-{index}.png")
            .Prepend(artworkBase + "sample.png"), artwork.Select(image => image.FullUrl));
        Assert.All(artwork.Skip(1), image =>
        {
            Assert.Empty(image.ThumbnailUrl);
            Assert.Equal(image.FullUrl, image.PreviewSourceUrl);
        });
        Assert.DoesNotContain(calls, uri => uri.AbsolutePath.Contains("/variant-", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, uri => uri.Host == "unapproved.example.org");

        var folder = Directory.CreateTempSubdirectory("folicon-comic-vine-");
        try
        {
            var posterFile = Path.Combine(folder.FullName, "cover.png");
            await connector.DownloadPosterAsync(new Uri(details.Poster.FullUrl), posterFile, CancellationToken.None);
            Assert.True(new FileInfo(posterFile).Length > 0);
        }
        finally
        {
            folder.Delete(recursive: true);
        }

        Assert.Contains(calls, uri => uri.AbsolutePath == "/api/search/" &&
            Uri.UnescapeDataString(uri.Query).Contains("query=Master of Kung Fu & allies", StringComparison.Ordinal));
        Assert.Contains(calls, uri => uri.AbsolutePath == "/api/issue/4000-14582/" &&
            Uri.UnescapeDataString(uri.Query).Contains("associated_images", StringComparison.Ordinal));
        Assert.All(calls.Where(uri => uri.AbsolutePath.StartsWith("/api/")), uri => Assert.Contains("api_key=" + TestKey, uri.Query));
        Assert.All(calls.Where(uri => uri.AbsolutePath.StartsWith("/a/uploads/")), uri => Assert.DoesNotContain(TestKey, uri.Query));
        Assert.NotEmpty(cdnHeaders);
        Assert.All(cdnHeaders, headers => Assert.DoesNotContain(TestKey, headers));
    }

    [Theory]
    [InlineData("Batman #50", "675944")]
    [InlineData("Batman #50 (2016)", "521301")]
    public async Task NumberedIssueSearchRanksExactIssuesAndKeepsAllCandidates(string query, string expectedId)
    {
        var candidates = Enumerable.Range(1, 15)
            .Select(id => new { id, name = (string?)null, volume = new { name = "Batman" }, issue_number = "50", cover_date = "2022-06-30" })
            .Concat(new[]
            {
                new { id = 675944, name = (string?)"The Wedding of Batman & Catwoman", volume = new { name = "Batman" }, issue_number = "50", cover_date = "2018-09-01" },
                new { id = 521301, name = (string?)"Superheavy Part Ten", volume = new { name = "Batman" }, issue_number = "50", cover_date = "2016-05-31" }
            });

        using var http = new HttpClient(new FixtureHandler(uri =>
        {
            Assert.Equal("/api/search/", uri.AbsolutePath);
            Assert.Contains("limit=32", uri.Query);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { status_code = 1, results = candidates }))
            };
        }));
        var connector = new DeclarativeMediaConnector(LoadDefinition(), new DeclarativeConnectorTransport(http), () => TestKey);

        var result = await connector.SearchAsync("comic", new ParsedTitle(query, IdType.None, "", 0));
        Assert.Equal(17, result.Items.Count);
        Assert.Equal(expectedId, result.Items[0].Reference.ItemId);
    }

    [Fact]
    public void FindTranslationsUseRegionalParentAndBaseTextIndependently()
    {
        var manifest = JsonNode.Parse(File.ReadAllText(ManifestPath))!;
        var option = manifest["findOptions"]!.AsArray().Single(node =>
            node!["kind"]!.GetValue<string>() == MediaTypes.comicPublisher)!;
        option["translations"] = JsonNode.Parse("""
            {
              "es": { "displayName": "Editorial y series", "description": "Selecciona la carpeta." },
              "es-mx": { "description": "Elige la carpeta." },
              "hi": { "displayName": "प्रकाशक और शृंखलाएँ" }
            }
            """);

        var definition = DeclarativeConnectorDefinition.Parse(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
        var publisher = Assert.Single(definition.FindOptions!, entry => entry.Kind == MediaTypes.comicPublisher);
        var spanish = publisher.Localize(CultureInfo.GetCultureInfo("es-MX"));
        Assert.Equal("Editorial y series", spanish.DisplayName);
        Assert.Equal("Elige la carpeta.", spanish.Description);
        Assert.Equal("Selecciona la carpeta.", publisher.Localize(CultureInfo.GetCultureInfo("es-ES")).Description);
        var hindi = publisher.Localize(CultureInfo.GetCultureInfo("hi-IN"));
        Assert.Equal("प्रकाशक और शृंखलाएँ", hindi.DisplayName);
        Assert.Equal(publisher.Description, hindi.Description);
        Assert.Equal(publisher.DisplayName, publisher.Localize(CultureInfo.GetCultureInfo("pt-PT")).DisplayName);
    }

    [Fact]
    public async Task PublisherRestrictionStaysInEffectAfterAnEmptyPage()
    {
        var reference = new MediaReference("comic-vine", MediaTypes.comicVolume, "796");
        var belonging = new ConnectorMedia(reference, "Batman", 1940, null, "", null, PublisherId: "10");
        var other = belonging with { Reference = reference with { ItemId = "123" }, PublisherId = "40" };
        var first = ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty) with
        {
            NextPage = _ => Task.FromResult(ConnectorSearchResult.FromItems([other, belonging]))
        };

        var filtered = first.RestrictToPublisher("10");

        Assert.Equal(belonging, Assert.Single((await filtered.NextPage!(CancellationToken.None)).Items));
    }

    [Fact]
    public async Task PublisherArtworkUsesPublisherLookupAndLimitsSeriesCoversToTheSelectedPublisher()
    {
        using var http = new HttpClient(new FixtureHandler(uri =>
        {
            const string publisher = """
                {"id":10,"name":"DC Comics","image":{"original_url":"https://comicvine1.cbsistatic.com/a/uploads/original/dc.png"}}
                """;
            string response;
            switch (uri.AbsolutePath)
            {
                case "/api/publishers/":
                    Assert.Contains("filter=name%3ADC%20%26%20Partners&", uri.Query, StringComparison.Ordinal);
                    response = $$"""{"status_code":1,"results":[{{publisher}}]}""";
                    break;
                case "/api/publisher/4010-10/":
                    response = $$"""{"status_code":1,"results":{{publisher}}}""";
                    break;
                case "/a/uploads/original/dc.png":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/api/search/":
                    response = """
                        {"status_code":1,"number_of_total_results":170,"results":[
                          {"id":796,"name":"Batman","start_year":"1940","publisher":{"id":10,"name":"DC Comics"}},
                          {"id":900,"name":"Batman","start_year":"2016","publisher":{"id":40,"name":"Other"}},
                          {"id":901,"name":"Batman","start_year":"2016"}
                        ]}
                        """;
                    break;
                default:
                    throw new InvalidOperationException(uri.AbsolutePath);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
        }));
        var connector = new DeclarativeMediaConnector(LoadDefinition(), new DeclarativeConnectorTransport(http), () => TestKey);

        var publisherResult = await connector.SearchAsync(MediaTypes.comicPublisher,
            new ParsedTitle("DC & Partners", IdType.None, "", 0));
        var selected = Assert.Single(publisherResult.Items);
        Assert.Equal(new MediaReference("comic-vine", MediaTypes.comicPublisher, "10"), selected.Reference);
        Assert.EndsWith("/dc.png", Assert.Single((await connector.LookupAsync(selected.Reference)).Items).Poster.FullUrl);

        var series = await connector.SearchAsync(MediaTypes.comicVolume, new ParsedTitle("Batman", IdType.None, "", 0));
        var matches = series.RestrictToPublisher(selected.Reference.ItemId);
        Assert.Equal(1, matches.TotalCount);
        Assert.Equal("796", Assert.Single(matches.Items).Reference.ItemId);
        var option = Assert.Single(connector.FindOptions, option => option.Kind == MediaTypes.comicPublisher);
        Assert.Equal(MediaTypes.comicVolume, option.SeriesKind);
        Assert.True(connector.MatchesExcludedTitle(option, "Batman v2016"));
        Assert.False(connector.MatchesExcludedTitle(option, "Batman"));
    }

    [Theory]
    [InlineData("Batman v1940", "796", 1940, 716, null)]
    [InlineData("Batman v2016", "91273", 2016, 163, null)]
    [InlineData("Batman (2016)", "91273", 2016, 163, null)]
    [InlineData("2016 - Batman", "91273", 2016, 163, @"(?<year>[0-9]{4})\s*-\s*(?<title>.+)")]
    public async Task VolumeSearchUsesManifestTitlePatternsAndKeepsVolumeReferencesSeparate(
        string title, string id, int year, int issueCount, string? volumeTitlePattern)
    {
        var requests = new List<Uri>();
        var volumes = """
            [
              {"id":796,"name":"Batman","start_year":"1940","publisher":{"name":"DC Comics"},"count_of_issues":716},
              {"id":123,"name":"Batman: Other title","start_year":"2016","publisher":{"name":"Other"},"count_of_issues":1},
              {"id":91273,"name":"Batman","start_year":"2016","publisher":{"name":"DC Comics"},"count_of_issues":163}
            ]
            """;
        using var document = JsonDocument.Parse(volumes);
        using var http = new HttpClient(new FixtureHandler(uri =>
        {
            requests.Add(uri);
            var payload = uri.AbsolutePath == "/api/search/"
                ? $$"""{"status_code":1,"number_of_total_results":2293,"results":{{volumes}}}"""
                : $$"""{"status_code":1,"results":{{document.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetRawText() == id).GetRawText()}}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) };
        }));
        var connector = new DeclarativeMediaConnector(LoadDefinition(volumeTitlePattern), new DeclarativeConnectorTransport(http), () => TestKey);

        var result = await connector.SearchAsync(MediaTypes.comicVolume, new ParsedTitle(title, IdType.None, "", 0));
        var first = result.Items[0];
        Assert.All(result.Items, item => Assert.Equal(year, item.Year));
        Assert.Equal(result.Items.Count, result.TotalCount);
        Assert.Equal(new MediaReference("comic-vine", MediaTypes.comicVolume, id), first.Reference);
        Assert.Equal("DC Comics", first.Publisher);
        Assert.Equal(issueCount, first.IssueCount);
        Assert.Contains("query=Batman&", Uri.UnescapeDataString(Assert.Single(requests).Query), StringComparison.Ordinal);
        Assert.Contains("resources=volume", requests[0].Query, StringComparison.Ordinal);

        var saved = Assert.Single((await connector.LookupAsync(first.Reference)).Items);
        Assert.Equal(first.Reference, saved.Reference);
        Assert.Equal($"/api/volume/4050-{id}/", requests[1].AbsolutePath);
        Assert.Empty(await connector.GetArtworkAsync(saved));
        Assert.Equal(2, requests.Count);
    }

    [Theory]
    [InlineData(@"(?<name>.+)")]
    [InlineData(@"(?<title>.+)(?=v2016)")]
    public void RejectsInvalidManifestTitlePatterns(string pattern)
    {
        Assert.Throws<InvalidDataException>(() => LoadDefinition(pattern));
    }

    [Theory]
    [InlineData(100, HttpStatusCode.Unauthorized)]
    [InlineData(101, HttpStatusCode.NotFound)]
    [InlineData(107, HttpStatusCode.TooManyRequests)]
    public void HandlesProviderErrorsInsideSuccessfulHttpResponses(int code, HttpStatusCode expected)
    {
        using var json = JsonDocument.Parse($$"""{"status_code":{{code}}}""");
        var error = Assert.Throws<HttpRequestException>(
            () => DeclarativeMediaConnector.ValidateResponseStatus(json.RootElement, LoadDefinition().ResponseStatus!));
        Assert.Equal(expected, error.StatusCode);
    }

    [Fact]
    public async Task MissingKeyPreventsNetworkRequests()
    {
        using var http = new HttpClient(new FixtureHandler(_ => throw new InvalidOperationException("Unexpected request.")));
        var connector = new DeclarativeMediaConnector(LoadDefinition(), new DeclarativeConnectorTransport(http), () => null);
        Assert.False(connector.HasCredentials);

        await Assert.ThrowsAsync<ConnectorCredentialsMissingException>(() =>
            connector.SearchAsync("comic", new ParsedTitle("Batman", IdType.None, "", 0)));
    }

    [Fact]
    public async Task AuthenticatedRedirectsAreRejectedAndTransportErrorsRedactCredentials()
    {
        using var http = new HttpClient(new FixtureHandler(uri =>
            uri.AbsolutePath.EndsWith("search/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Redirect)
                {
                    Headers = { Location = new Uri("https://comicvine.gamespot.com/api/elsewhere/") }
                }
                : throw new HttpRequestException("Mock HTTP failure at " + uri, null, HttpStatusCode.Forbidden)));
        var transport = new DeclarativeConnectorTransport(http);
        await Assert.ThrowsAsync<InvalidDataException>(() => transport.GetAuthenticatedJsonAsync(
            new Uri(ApiOrigin, "/api/search/"), ApiOrigin, LoadDefinition().Auth, TestKey, CancellationToken.None));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => transport.GetAuthenticatedJsonAsync(
            new Uri(ApiOrigin, "/api/issue/4000-14582/"), ApiOrigin, LoadDefinition().Auth, TestKey, CancellationToken.None));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.DoesNotContain(TestKey, error.ToString());
    }

    private sealed class FixtureHandler(Func<Uri, HttpResponseMessage> respond) : RequestFixtureHandler(request => respond(request.RequestUri!));

    private class RequestFixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }
}
