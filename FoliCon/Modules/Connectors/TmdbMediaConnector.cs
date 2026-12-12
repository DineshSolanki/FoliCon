namespace FoliCon.Modules.Connectors;

internal sealed class TmdbMediaConnector(TMDbClient client) : IMediaConnector
{
    // TMDB image URLs are the documented CDN base, a size, and the returned image path.
    private static readonly Uri ImageBaseUri = new UriBuilder(Uri.UriSchemeHttps, "image.tmdb.org") { Path = "t/p/" }.Uri;
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly TmdbService _service = new(client);

    public async Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title)
    {
        var response = await TmdbService.ExecuteWithTransportRetryAsync(() =>
            DataUtils.ShouldUseParsedTitle(title)
                ? _service.SearchWithParamsAsync(title, mode)
                : _service.SearchAsync(title.Title, mode));
        return Normalize(response, mode == MediaTypes.tv ? title.Season : 0);
    }

    public async Task<ConnectorSearchResult> LookupAsync(MediaReference reference)
    {
        if (!int.TryParse(reference.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id <= 0 || ConnectorRegistry.GetBuiltInId(reference.Kind) != ConnectorRegistry.TmdbId)
        {
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty);
        }

        var response = await TmdbService.ExecuteWithTransportRetryAsync(
            () => _service.SearchByIdAsync(id, reference.Kind));
        if (reference.Season is > 0 && (object)response.Result is TvShow show)
        {
            try
            {
                var season = await client.GetTvSeasonAsync(id, reference.Season.Value);
                if (!string.IsNullOrEmpty(season?.PosterPath))
                {
                    show.PosterPath = season.PosterPath;
                }
            }
            catch (HttpRequestException ex)
            {
                Logger.Debug(ex, "Could not load the season poster for TMDB show {Id}", id);
            }
        }

        return Normalize(response, reference.Season ?? 0);
    }
    internal static ConnectorSearchResult Normalize(ResultResponse response, int season)
    {
        return (object)response?.Result switch
        {
            SearchContainer<SearchMovie> movies => NormalizePage(movies, item => ToMedia(item, season)),
            SearchContainer<SearchTv> shows => NormalizePage(shows, item => ToMedia(item, season)),
            SearchContainer<SearchCollection> collections => NormalizePage(collections, item => ToMedia(item, season)),
            SearchContainer<TmdbEntity> mixed => NormalizePage(mixed, item => ToMedia(item, season)),
            object item when ToMedia(item, season) is { } media => ConnectorSearchResult.FromItems([media]),
            _ => ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty)
        };
    }

    private static ConnectorSearchResult NormalizePage<T>(SearchContainer<T> page, Func<T, ConnectorMedia> map) =>
        ConnectorSearchResult.FromItems(page.Results?.Select(map).OfType<ConnectorMedia>().ToArray() ?? [],
            page.TotalResults);

    private static ConnectorMedia ToMedia(object item, int season) => item switch
    {
        SearchMovie value => Create(Reference(MediaTypes.movie, value.Id), value.Title, value.ReleaseDate,
            value.VoteAverage, value.Overview, value.PosterPath),
        Movie value => Create(Reference(MediaTypes.movie, value.Id), value.Title, value.ReleaseDate,
            value.VoteAverage, value.Overview, value.PosterPath),
        SearchTv value => Create(Reference(MediaTypes.tv, value.Id, season), value.Name, value.FirstAirDate,
            value.VoteAverage, value.Overview, value.PosterPath),
        TvShow value => Create(Reference(MediaTypes.tv, value.Id, season), value.Name, value.FirstAirDate,
            value.VoteAverage, value.Overview, value.PosterPath),
        SearchCollection value => Create(Reference(MediaTypes.collection, value.Id), value.Name, null,
            null, value.Overview, value.PosterPath),
        Collection value => Create(Reference(MediaTypes.collection, value.Id), value.Name, null,
            null, value.Overview, value.PosterPath),
        _ => null
    };

    private static MediaReference Reference(string kind, int id, int season = 0) => new(ConnectorRegistry.TmdbId, kind,
        id.ToString(CultureInfo.InvariantCulture), season > 0 ? season : null);

    private static ConnectorMedia Create(MediaReference reference, string title, DateTime? date, double? rating,
        string overview, string posterPath)
    {
        return new ConnectorMedia(reference, title, date?.Year, rating, overview,
            string.IsNullOrWhiteSpace(posterPath) ? null : CreateArtwork(posterPath, PosterSize.W185));
    }

    private static ConnectorArtwork CreateArtwork(string path, string thumbnailSize)
    {
        var filePath = path.TrimStart('/');
        return new ConnectorArtwork(new Uri(ImageBaseUri, $"{thumbnailSize}/{filePath}").AbsoluteUri,
            new Uri(ImageBaseUri, $"{PosterSize.Original}/{filePath}").AbsoluteUri);
    }
    public async Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item)
    {
        var id = int.Parse(item.Reference.ItemId, CultureInfo.InvariantCulture);
        var images = item.Reference.Kind switch
        {
            MediaTypes.movie => await _service.SearchMovieImages(id),
            MediaTypes.tv => await _service.SearchTvImages(id),
            MediaTypes.collection => await _service.SearchCollectionImages(id),
            _ => null
        };

        return images?.Posters?
            .Where(image => !string.IsNullOrWhiteSpace(image.FilePath))
            .Select(image => CreateArtwork(image.FilePath, PosterSize.W92)).ToArray() ?? [];
    }

    public async Task<List<MediaVideo>> GetVideosAsync(MediaReference reference)
    {
        var id = int.Parse(reference.ItemId, CultureInfo.InvariantCulture);
        var response = reference.Kind switch
        {
            MediaTypes.movie => await client.GetMovieVideosAsync(id),
            MediaTypes.tv => await client.GetTvShowVideosAsync(id),
            _ => null
        };

        return response?.Results?
            .Where(video => string.Equals(video.Site, "YouTube", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(video.Key))
            .OrderByDescending(video => video.Type == "Trailer")
            .Select(video => new MediaVideo(video.Name, $"https://www.youtube.com/embed/{video.Key}"))
            .ToList() ?? [];
    }
}
