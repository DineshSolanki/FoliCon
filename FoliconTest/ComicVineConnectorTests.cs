#nullable enable

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using FoliCon.Models.Data;
using FoliCon.Models.Enums;
using FoliCon.Modules.Connectors;

namespace FoliconTest;

public sealed class ComicVineConnectorTests
{
    private const string TestKey = "fixture-key-not-a-real-api-credential";
    private static readonly Uri ApiOrigin = new("https://comicvine.gamespot.com");
    private static DeclarativeConnectorDefinition LoadDefinition() => DeclarativeConnectorDefinition.Load(
        Path.Combine(AppContext.BaseDirectory, "ConnectorDefinitions", "comic-vine", "connector.json"));

    [Fact]
    public async Task SearchesIssuesLooksUpSavedIdAndDownloadsCoverWithoutSendingKeyToCdn()
    {
        var calls = new List<Uri>();
        using var http = new HttpClient(new FixtureHandler(uri =>
        {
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
                var issue = """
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

        var details = Assert.Single((await connector.LookupAsync(issueItem.Reference)).Items);
        Assert.Equal(issueItem.Reference, details.Reference);
        Assert.Equal("An issue & its story.", details.Overview);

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
        Assert.Contains(calls, uri => uri.AbsolutePath == "/api/issue/4000-14582/");
        Assert.All(calls.Where(uri => uri.AbsolutePath.StartsWith("/api/")), uri => Assert.Contains("api_key=" + TestKey, uri.Query));
        Assert.All(calls.Where(uri => uri.AbsolutePath.StartsWith("/a/uploads/")), uri => Assert.DoesNotContain(TestKey, uri.Query));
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

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            connector.SearchAsync("comic", new ParsedTitle("Batman", IdType.None, "", 0)));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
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

    private sealed class FixtureHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!));
    }
}
