#nullable enable

using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using FoliCon.Models.Data;
using FoliCon.Models.Enums;
using FoliCon.Modules.Connectors;
using FoliCon.Modules.Overlays;
using FoliCon.ViewModels;

namespace FoliconTest;

public sealed class IconPackStoreTests : IDisposable
{
    private const string Latest = "0123456789abcdef0123456789abcdef01234567";
    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"><rect width="32" height="32" fill="red"/></svg>""";
    private static readonly IconPackEntry Pack = new("fluent", "Fluent", "Community", "Folder icons", "GPL-3.0-only",
        new("owner/fluent", "main", "icons", "LICENSE", "README.md", "custom-folder-"));
    private static readonly IconPackSnapshot Index = new(Pack, Latest,
    [
        new("books", "Books", "icons/custom-folder-books.svg"),
        new("audiobooks", "Audiobooks", "icons/custom-folder-audiobooks.svg")
    ]);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] ExpectedSearchTitles = ["Books", "Audiobooks"];
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"folicon-icon-pack-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task ExplicitUnavailablePackBlocksBatchEvenWhenAutomaticHasAnExactMatch()
    {
        using var handler = new TestHandler(uri => uri.Host == "store.example" ? Catalog(Index) : null);
        using var client = new HttpClient(handler);
        var store = new IconPackStore(client, new Uri("https://store.example/catalog.json"), _root);
        var registry = new ConnectorRegistry();
        await registry.LoadIconPacksAsync(store, CancellationToken.None);

        const string mode = IconPackConnector.Kind;
        var books = new ParsedTitle("Books", IdType.None, "", 0);
        var automatic = await registry.SearchAsync(mode, books);
        Assert.Single(automatic.Items, item => IconPackConnector.IsExact(item, "BOOKS"));
        Assert.False(registry.IsSelectedIconPackUnavailable(mode, null));
        Assert.False(registry.IsSelectedIconPackUnavailable(mode, automatic.Items[0].Reference.ConnectorId));
        Assert.True(registry.IsSelectedIconPackUnavailable(mode, "icon-pack:unavailable"));
    }

    [Fact]
    public async Task PendingAssignmentUsesOriginalArtworkAfterCatalogRetryChangesRevision()
    {
        const string updated = "abcdef0123456789abcdef0123456789abcdef01";
        var revision = Latest;
        var blockRefresh = true;
        var pending = Pack with
        {
            Id = "pending",
            Source = Pack.Source with { Repository = "owner/pending" }
        };
        using var handler = new TestHandler(uri => uri.Host switch
        {
            "store.example" when blockRefresh => Json(new IconPackCatalog(1, [Pack, pending], [Index])),
            "store.example" => Catalog(Index),
            "api.github.com" when blockRefresh => null,
            "api.github.com" when uri.AbsolutePath.EndsWith("/git/ref/heads/main") =>
                Json(new { @object = new { sha = revision } }),
            "api.github.com" => Json(new
            {
                truncated = false,
                tree = Index.Icons.Select(icon => new { path = icon.Path, type = "blob", mode = "100644", size = Svg.Length })
            }),
            "raw.githubusercontent.com" => new StringContent(Svg),
            _ => null
        });
        using var client = new HttpClient(handler);
        var store = new IconPackStore(client, new Uri("https://store.example/catalog.json"), _root);
        var registry = new ConnectorRegistry();
        await registry.LoadIconPacksAsync(store, CancellationToken.None);
        Assert.True(registry.IconPacksPartiallyLoaded);
        var originalSource = registry.CaptureWorkflow();
        var result = await originalSource.SearchAsync(IconPackConnector.Kind, new ParsedTitle("Books", IdType.None, "", 0));
        var chosen = result.Items[0];
        var row = new CustomIconControlViewModel.IconPackAssignment("Books");
        row.SetSelection(new CustomIconControlViewModel.AssignedIcon(chosen, originalSource));

        revision = updated;
        blockRefresh = false;
        await registry.LoadIconPacksAsync(store, CancellationToken.None);

        Assert.False(registry.IconPacksPartiallyLoaded);
        await Assert.ThrowsAsync<InvalidDataException>(() => registry.PreviewPosterAsync(chosen.Reference.ConnectorId,
            chosen.Poster.FullUrl, CancellationToken.None));
        var path = await row.Selection!.ResolveAsync(CancellationToken.None);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task OnlineSearchUsesBranchRevisionAndRanksExactMatchesFirst()
    {
        var requests = new List<Uri>();
        using var handler = new TestHandler(uri =>
        {
            requests.Add(uri);
            return uri.Host switch
            {
                "store.example" => Catalog(Index with { Revision = new string('a', 40) }),
                "api.github.com" when uri.AbsolutePath.EndsWith("/git/ref/heads/main") =>
                    Json(new { @object = new { sha = Latest } }),
                "api.github.com" => Json(new
                {
                    truncated = false,
                    tree = Index.Icons.Select(icon => new { path = icon.Path, type = "blob", mode = "100644", size = Svg.Length })
                }),
                "raw.githubusercontent.com" => new StringContent(Svg),
                _ => null
            };
        });
        using var client = new HttpClient(handler);
        var store = new IconPackStore(client, new Uri("https://store.example/catalog.json"), _root);
        var registry = new ConnectorRegistry();
        await registry.LoadIconPacksAsync(store, CancellationToken.None);
        var batch = registry.CaptureWorkflow();
        var result = await batch.SearchAsync(IconPackConnector.Kind, new ParsedTitle("Books", IdType.None, "", 0));

        Assert.Equal(ExpectedSearchTitles, result.Items.Select(item => item.Title));
        var book = result.Items[0];
        Assert.Contains(Latest, book.Poster.PreviewSourceUrl);
        var png = await batch.PreviewPosterAsync(book.Reference.ConnectorId, book.Poster.PreviewSourceUrl, CancellationToken.None);
        Assert.True(File.Exists(png));
        Assert.Contains(requests, uri => uri.Host == "raw.githubusercontent.com" && uri.AbsolutePath.Contains(Latest));
        Assert.Empty(store.GetOffline());
    }

    [Fact]
    public async Task DownloadUsesVerifiedIndexAndSupportsAnOfflineSearch()
    {
        var offline = false;
        using var handler = new TestHandler(uri =>
        {
            if (offline)
            {
                throw new HttpRequestException("Offline");
            }
            return uri.Host switch
            {
                "store.example" => Catalog(Index),
                "codeload.github.com" => Archive(),
                _ => null
            };
        });
        using var client = new HttpClient(handler);
        var store = new IconPackStore(client, new Uri("https://store.example/catalog.json"), _root);
        await store.DownloadOfflineAsync(Pack, CancellationToken.None);
        offline = true;
        var snapshot = Assert.Single((await store.GetSearchPacksAsync(CancellationToken.None)).Packs);
        var icon = Assert.Single(snapshot.Icons, item => item.Id == "books");
        var png = await store.RenderAsync(snapshot, icon, CancellationToken.None);
        Assert.True(File.Exists(png));
    }

    [Fact]
    public async Task DownloadRepairsAnIncompleteSnapshotAndSearchPrefersItOverAnUnavailableNewRevision()
    {
        var catalogIndex = Index;
        var archives = 0;
        using var client = new HttpClient(new TestHandler(uri =>
        {
            if (uri.Host == "codeload.github.com")
            {
                archives++;
                return Archive();
            }
            return uri.Host == "store.example" ? Catalog(catalogIndex) : null;
        }));
        var store = new IconPackStore(client, new Uri("https://store.example/catalog.json"), _root);
        await store.DownloadOfflineAsync(Pack, CancellationToken.None);
        var snapshotFile = Assert.Single(Directory.EnumerateFiles(_root, "snapshot.json", SearchOption.AllDirectories));
        File.Delete(snapshotFile);
        Assert.Empty(store.GetOffline());

        await store.DownloadOfflineAsync(Pack, CancellationToken.None);
        Assert.Equal(2, archives);
        Assert.Equal(Latest, Assert.Single(store.GetOffline()).Revision);

        catalogIndex = Index with { Revision = new string('a', 40) };
        var fallback = Assert.Single((await store.GetSearchPacksAsync(CancellationToken.None)).Packs);
        Assert.Equal(Latest, fallback.Revision);
        Assert.True(File.Exists(await store.RenderAsync(fallback, fallback.Icons[0], CancellationToken.None)));
    }

    [Fact]
    public void OnlyBlankQueriesBrowseAllIcons()
    {
        using var client = new HttpClient();
        var store = new IconPackStore(client, new Uri("https://store.example/catalog.json"), _root);
        var icons = new IconPackConnector(store, Index).Items;

        Assert.Equal(2, IconPackConnector.Search(icons, " ").Items.Count);
        Assert.Empty(IconPackConnector.Search(icons, "🎮").Items);
    }

    [Fact]
    public async Task RetryPrioritizesPacksMissingFromAnEarlierPartialLoad()
    {
        var other = Pack with { Id = "other", Source = Pack.Source with { Repository = "owner/other" } };
        var retrying = false;
        using var client = new HttpClient(new TestHandler(uri =>
        {
            if (uri.Host == "store.example")
            {
                return Json(new IconPackCatalog(1, [Pack, other]));
            }
            if (!retrying && uri.AbsolutePath.StartsWith("/repos/owner/other/", StringComparison.Ordinal))
            {
                return null;
            }
            if (uri.AbsolutePath.EndsWith("/git/ref/heads/main", StringComparison.Ordinal))
            {
                return Json(new { @object = new { sha = Latest } });
            }
            return Json(new
            {
                truncated = false,
                tree = Index.Icons.Select(icon => new { path = icon.Path, type = "blob", mode = "100644", size = Svg.Length })
            });
        }));
        var store = new IconPackStore(client, new Uri("https://store.example/catalog.json"), _root);
        var first = await store.GetSearchPacksAsync(CancellationToken.None);
        Assert.True(first.IsPartial);
        Assert.Equal(Pack.Id, Assert.Single(first.Packs).Pack.Id);

        retrying = true;
        var repeated = await store.GetSearchPacksAsync(CancellationToken.None, first.Packs.ToDictionary(pack => pack.Pack.Id));
        Assert.False(repeated.IsPartial);
        Assert.Collection(repeated.Packs, pack => Assert.Equal(other.Id, pack.Pack.Id), pack => Assert.Equal(Pack.Id, pack.Pack.Id));
    }

    [Fact]
    public void RendererRejectsExternalEntities()
    {
        Directory.CreateDirectory(_root);
        var target = Path.Combine(_root, "blocked.png");
        var content = """<!DOCTYPE svg [<!ENTITY external SYSTEM "file:///unavailable">]><svg xmlns="http://www.w3.org/2000/svg">&external;</svg>""";
        Assert.Throws<InvalidDataException>(() => IconPackSvgRenderer.Render(Encoding.UTF8.GetBytes(content), target));
        Assert.False(File.Exists(target));
    }

    private static StringContent Catalog(params IconPackSnapshot[] index) => Json(new IconPackCatalog(1, [Pack], index));

    private static StringContent Json<T>(T value) => new(JsonSerializer.Serialize(value, JsonOptions));

    private static ByteArrayContent Archive()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var path in Index.Icons.Select(icon => icon.Path).Concat(["LICENSE", "README.md"]))
            {
                using var writer = new StreamWriter(archive.CreateEntry($"fluent-{Latest}/{path}").Open());
                writer.Write(path.EndsWith(".svg") ? Svg : "Notice");
            }
        }
        return new ByteArrayContent(buffer.ToArray());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class TestHandler(Func<Uri, HttpContent?> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = respond(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(content == null ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
            {
                Content = content
            });
        }
    }
}
