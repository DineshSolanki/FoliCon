namespace FoliCon.Modules.Connectors;

internal sealed class IgdbMediaConnector : IMediaConnector
{
    private readonly IgdbService _service;

    public IgdbMediaConnector(IGDBClient client) => _service = new IgdbService(ref client);

    public async Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title)
    {
        var response = await _service.SearchGameAsync(title.Title);
        return Normalize(response);
    }

    public async Task<ConnectorSearchResult> LookupAsync(MediaReference reference)
    {
        if (reference.Kind != MediaTypes.game ||
            !long.TryParse(reference.ItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty);
        }

        var response = await _service.SearchGameByIdAsync(id.ToString(CultureInfo.InvariantCulture));
        return Normalize(response);
    }

    internal static ConnectorSearchResult Normalize(ResultResponse response)
    {
        var games = (object)response?.Result as Game[] ?? [];
        var items = games.Where(game => game.Id is > 0).Select(game =>
        {
            var coverId = game.Cover?.Value?.ImageId;
            var artwork = game.Artworks?.Values?
                .Where(image => !string.IsNullOrWhiteSpace(image?.ImageId))
                .Select(image => CreateArtwork(image.ImageId)).ToArray() ?? [];
            var reference = new MediaReference(ConnectorRegistry.IgdbId, MediaTypes.game,
                game.Id.GetValueOrDefault().ToString(CultureInfo.InvariantCulture));
            return new ConnectorMedia(reference, game.Name, game.FirstReleaseDate?.Year, null,
                game.Summary, string.IsNullOrWhiteSpace(coverId) ? null : CreateArtwork(coverId, ImageSize.HD720), artwork);
        }).ToArray();

        return ConnectorSearchResult.FromItems(items);
    }

    private static ConnectorArtwork CreateArtwork(string id, ImageSize thumbnailSize = ImageSize.ScreenshotMed) => new(
        IgdbDataTransformer.GetPosterUrl(id, thumbnailSize),
        IgdbDataTransformer.GetPosterUrl(id, ImageSize.HD720));

    public Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item) =>
        Task.FromResult(item.EmbeddedArtwork ?? []);

    public async Task<List<MediaVideo>> GetVideosAsync(MediaReference reference)
    {
        var videos = await _service.GetGameVideo(reference.ItemId);
        return videos?
            .Where(video => !string.IsNullOrWhiteSpace(video.VideoId))
            .OrderByDescending(video => video.Name == "Trailer")
            .Select(video => new MediaVideo(video.Name, $"https://www.youtube.com/embed/{video.VideoId}"))
            .ToList() ?? [];
    }
}
