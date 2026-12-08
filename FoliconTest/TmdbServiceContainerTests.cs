#nullable enable
using FoliCon.Models.Constants;
using FoliCon.Models.Data;
using FoliCon.Modules.TMDB;
using FoliCon.Modules.utils;
using TMDbLib.Objects.Collections;
using TMDbLib.Objects.Find;
using TMDbLib.Objects.General;
using TMDbLib.Objects.General.Schema;
using TMDbLib.Objects.Movies;
using TMDbLib.Objects.Search;
using TMDbLib.Objects.TvShows;

namespace FoliconTest;

public class TmdbServiceContainerTests
{
    [Fact]
    public void GetMovieSearchContainer_WhenMovieIsNull_ReturnsZeroTotalResultsAndEmptyList()
    {
        var container = TmdbService.GetMovieSearchContainer((Movie?)null);

        Assert.Equal(0, container.TotalResults);
        Assert.NotNull(container.Results);
        Assert.Empty(container.Results);
    }

    [Fact]
    public void GetMovieSearchContainer_WhenMovieIsNotNull_ReturnsOneTotalResultAndConvertedItem()
    {
        var movie = new Movie
        {
            Id = 3021,
            Title = "1408",
            ReleaseDate = new DateTime(2007, 6, 22),
            VoteAverage = 6.6,
            Overview = "A man who specializes in debunking paranormal occurrences..."
        };

        var container = TmdbService.GetMovieSearchContainer(movie);

        Assert.Equal(1, container.TotalResults);
        Assert.NotNull(container.Results);
        var single = Assert.Single(container.Results);
        Assert.Equal(3021, single.Id);
        Assert.Equal("1408", single.Title);
    }

    [Fact]
    public void GetCollectionSearchContainer_WhenCollectionIsNull_ReturnsZeroTotalResultsAndEmptyList()
    {
        var container = TmdbService.GetCollectionSearchContainer((Collection?)null);

        Assert.Equal(0, container.TotalResults);
        Assert.NotNull(container.Results);
        Assert.Empty(container.Results);
    }

    [Fact]
    public void GetTvSearchContainer_WhenTvShowIsNull_ReturnsZeroTotalResultsAndEmptyList()
    {
        var container = TmdbService.GetTvSearchContainer((TvShow?)null);

        Assert.Equal(0, container.TotalResults);
        Assert.NotNull(container.Results);
        Assert.Empty(container.Results);
    }

    [Fact]
    public void GetMultiSearchContainer_WhenFindContainerIsNull_ReturnsZeroTotalResultsAndEmptyTmdbEntityList()
    {
        var container = TmdbService.GetMultiSearchContainer(null);

        Assert.Equal(0, container.TotalResults);
        Assert.NotNull(container.Results);
        Assert.Empty(container.Results);
    }

    [Fact]
    public void GetMultiSearchContainer_WhenMoviesAndTvExist_CombinesAllIntoTmdbEntityContainer()
    {
        var findContainer = new FindContainer
        {
            MovieResults = [new SearchMovie { Id = 10, Title = "Inception", MediaType = MediaType.Movie }],
            TvResults = [new SearchTv { Id = 20, Name = "Dark", MediaType = MediaType.Tv }]
        };

        var container = TmdbService.GetMultiSearchContainer(findContainer);

        Assert.Equal(2, container.TotalResults);
        Assert.NotNull(container.Results);
        Assert.Equal(2, container.Results.Count);
        Assert.IsType<SearchMovie>(container.Results[0]);
        Assert.IsType<SearchTv>(container.Results[1]);
    }

    [Fact]
    public void ExtractResourceDetailsIntoListItem_WithTmdbEntityContainer_ExtractsMoviesAndTvAndSkipsPeople()
    {
        var container = new SearchContainer<TmdbEntity>
        {
            TotalResults = 3,
            Results =
            [
                new SearchMovie
                {
                    Id = 27205,
                    Title = "Inception",
                    ReleaseDate = new DateTime(2010, 7, 16),
                    VoteAverage = 8.4,
                    MediaType = MediaType.Movie
                },
                new SearchPerson
                {
                    Id = 525,
                    Name = "Christopher Nolan",
                    MediaType = MediaType.Person
                },
                new SearchTv
                {
                    Id = 70523,
                    Name = "Dark",
                    FirstAirDate = new DateTime(2017, 12, 1),
                    VoteAverage = 8.4,
                    MediaType = MediaType.Tv
                }
            ]
        };

        var items = Tmdb.ExtractResourceDetailsIntoListItem(container);

        Assert.Equal(2, items.Count);
        Assert.Equal("Inception", items[0].Title);
        Assert.Equal("2010", items[0].Year);
        Assert.Equal(MediaType.Movie, items[0].MediaType);
        Assert.Equal("Dark", items[1].Title);
        Assert.Equal("2017", items[1].Year);
        Assert.Equal(MediaType.Tv, items[1].MediaType);
    }

    [Fact]
    public void FetchAndAddDetailsToListView_WithMtvTmdbEntityContainer_SucceedsWithoutInvalidCast()
    {
        var findContainer = new FindContainer
        {
            MovieResults =
            [
                new SearchMovie
                {
                    Id = 550,
                    Title = "Fight Club",
                    ReleaseDate = new DateTime(1999, 10, 15),
                    VoteAverage = 8.4,
                    MediaType = MediaType.Movie
                }
            ]
        };
        var response = new ResultResponse
        {
            MediaType = MediaTypes.mtv,
            Result = TmdbService.GetMultiSearchContainer(findContainer)
        };

        var items = FileUtils.FetchAndAddDetailsToListView(response, "Fight Club", isPickedById: false);

        var single = Assert.Single(items);
        Assert.Equal("Fight Club", single.Title);
        Assert.Equal(MediaType.Movie, single.MediaType);
    }
}
