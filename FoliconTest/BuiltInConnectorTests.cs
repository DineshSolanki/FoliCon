#nullable enable
using System.IO;
using FoliCon.Models.Constants;
using FoliCon.Models.Data;
using FoliCon.Modules.Connectors;
using FoliCon.Modules.utils;
using IGDB.Models;
using TMDbLib.Objects.General;
using TMDbLib.Objects.General.Schema;
using TMDbLib.Objects.Search;

namespace FoliconTest;

public sealed class BuiltInConnectorTests
{
    [Theory]
    [InlineData(MediaTypes.movie, ConnectorRegistry.TmdbId)]
    [InlineData(MediaTypes.tv, ConnectorRegistry.TmdbId)]
    [InlineData(MediaTypes.collection, ConnectorRegistry.TmdbId)]
    [InlineData(MediaTypes.game, ConnectorRegistry.IgdbId)]
    public void ReadsExistingFolderMetadata(string kind, string connectorId)
    {
        using var folder = new TestFolder();
        FileUtils.SaveMediaInfo(42, kind, folder.Path);

        var (exists, reference) = ConnectorFolderMetadata.Read(folder.Path);

        Assert.True(exists);
        Assert.Equal(new MediaReference(connectorId, kind, "42"), reference);
    }

    [Fact]
    public void ReplacesMetadataAndPreservesTheLegacyKeys()
    {
        using var folder = new TestFolder();
        FileUtils.SaveMediaInfo(7, MediaTypes.movie, folder.Path);
        var selected = new MediaReference(ConnectorRegistry.TmdbId, MediaTypes.tv, "42", 2);

        Assert.True(ConnectorFolderMetadata.TrySave(folder.Path, selected));
        Assert.Equal((true, selected), ConnectorFolderMetadata.Read(folder.Path));
        Assert.Equal(("42", MediaTypes.tv), FileUtils.ReadMediaInfo(folder.Path));
        Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public void FailedReplacementPreservesExistingMetadata()
    {
        using var folder = new TestFolder();
        FileUtils.SaveMediaInfo(7, MediaTypes.movie, folder.Path);
        var selected = new MediaReference(ConnectorRegistry.TmdbId, MediaTypes.tv, "42");
        var metadataPath = Assert.Single(Directory.GetFiles(folder.Path));

        using (File.Open(metadataPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(ConnectorFolderMetadata.TrySave(folder.Path, selected));
        }

        Assert.Equal(("7", MediaTypes.movie), FileUtils.ReadMediaInfo(folder.Path));
        Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public void IgdbLookupKeepsLongIdsAndTreatsEmptyArraysAsNoMatch()
    {
        var response = new ResultResponse { Result = new[] { new Game { Id = 3_000_000_000, Name = "Game" } } };

        var normalized = IgdbMediaConnector.Normalize(response);

        Assert.Equal(new MediaReference(ConnectorRegistry.IgdbId, MediaTypes.game, "3000000000"),
            Assert.Single(normalized.Items).Reference);
        response.Result = Array.Empty<Game>();
        Assert.Equal(ConnectorSearchStatus.Empty, IgdbMediaConnector.Normalize(response).Status);
    }

    [Fact]
    public void AutoResultsKeepEachItemsActualKindAfterFiltering()
    {
        var response = new ResultResponse
        {
            Result = new SearchContainer<TmdbEntity>
            {
                Results = [
                    new SearchMovie { Id = 42, Title = "Movie", PosterPath = "/cover.jpg" },
                    new SearchPerson { Id = 3, Name = "Person" },
                    new SearchTv { Id = 42, Name = "Show" }
                ],
                TotalResults = 3
            }
        };

        var normalized = TmdbMediaConnector.Normalize(response, 0);

        Assert.Collection(normalized.Items,
            movie =>
            {
                Assert.Equal(new MediaReference(ConnectorRegistry.TmdbId, MediaTypes.movie, "42"), movie.Reference);
                Assert.Equal(new ConnectorArtwork("https://image.tmdb.org/t/p/w185/cover.jpg",
                    "https://image.tmdb.org/t/p/original/cover.jpg"), movie.Poster);
            },
            show =>
            {
                Assert.Equal(new MediaReference(ConnectorRegistry.TmdbId, MediaTypes.tv, "42"), show.Reference);
                Assert.Null(show.Poster);
            });
    }

    [Fact]
    public async Task LookupKeepsTheSavedProviderWhenOtherProviderIsAvailable()
    {
        var registry = new ConnectorRegistry { Tmdb = new LookupConnector() };
        var saved = new MediaReference(ConnectorRegistry.IgdbId, MediaTypes.game, "42");

        var unavailable = await registry.LookupAsync(saved);
        Assert.Equal(ConnectorSearchStatus.Unavailable, unavailable.Status);

        registry.Igdb = new LookupConnector();
        var available = await registry.LookupAsync(saved);
        Assert.Equal(saved, Assert.Single(available.Items).Reference);
    }

    private sealed class LookupConnector : IMediaConnector
    {
        Task<ConnectorSearchResult> IMediaConnector.LookupAsync(MediaReference reference) =>
            Task.FromResult(ConnectorSearchResult.FromItems([new ConnectorMedia(reference, "Title", null, null, null, null)]));

        Task<ConnectorSearchResult> IMediaConnector.SearchAsync(string mode, ParsedTitle title) =>
            throw new NotSupportedException($"Unexpected search of {mode} for {title.Title}.");

        Task<IReadOnlyList<ConnectorArtwork>> IMediaConnector.GetArtworkAsync(ConnectorMedia item) =>
            throw new NotSupportedException($"Unexpected artwork lookup for {item.Reference}.");

        Task<List<MediaVideo>> IMediaConnector.GetVideosAsync(MediaReference reference) =>
            throw new NotSupportedException($"Unexpected video lookup for {reference}.");
    }

    private sealed class TestFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("folicon-connector-").FullName;

        public void Dispose() => Directory.Delete(Path, true);
    }
}
