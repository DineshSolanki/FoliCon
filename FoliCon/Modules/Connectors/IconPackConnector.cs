#nullable enable

namespace FoliCon.Modules.Connectors;

internal sealed class IconPackConnector(IconPackStore store, IconPackSnapshot pack) : IMediaConnector
{
    internal const string Kind = "folder-icon";
    internal static string Name => LangProvider.GetLang("StoreIconPacksTab");
    internal static string ProviderId(string packId) => "icon-pack:" + packId;
    internal string Id => ProviderId(store.Repository is { } repository
        ? $"{repository.ToLowerInvariant()}:{pack.Pack.Id}" : pack.Pack.Id);
    internal string DisplayName => pack.Pack.Name;
    internal string? Repository => store.Repository;
    internal IconPackSnapshot Snapshot => pack;

    internal static string Normalize(string name) =>
        string.Concat(name.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    internal static bool IsExact(ConnectorMedia item, string key) =>
        Normalize(item.Title) == key || Normalize(item.Reference.ItemId) == key;

    internal IEnumerable<ConnectorMedia> Items => pack.Icons.Select(ToMedia);

    public Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title) =>
        Task.FromResult(Search(Items, title.Title));

    internal static ConnectorSearchResult Search(IEnumerable<ConnectorMedia> items, string title)
    {
        var key = Normalize(title);
        var browse = string.IsNullOrWhiteSpace(title);
        if (!browse && key.Length == 0)
        {
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty);
        }

        var matches = items.Where(item => browse || IsExact(item, key) ||
                                          Normalize(item.Title).Contains(key, StringComparison.Ordinal))
            .OrderByDescending(item => IsExact(item, key))
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        return ConnectorSearchResult.FromItems(matches);
    }

    public Task<ConnectorSearchResult> LookupAsync(MediaReference reference) =>
        Task.FromResult(ConnectorSearchResult.FromItems(reference.Kind != Kind ? [] :
            [.. pack.Icons.Where(icon => icon.Id == reference.ItemId).Select(ToMedia)]));

    public Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item) =>
        Task.FromResult<IReadOnlyList<ConnectorArtwork>>(item.Poster is { } poster ? [poster] : []);

    public Task<List<MediaVideo>> GetVideosAsync(MediaReference reference) => Task.FromResult<List<MediaVideo>>([]);

    internal async Task CopyArtworkAsync(Uri uri, string destination, CancellationToken token)
    {
        var raster = await PreviewAsync(uri, token).ConfigureAwait(false);
        var staging = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var output = File.Open(staging, FileMode.CreateNew))
            {
                await using var source = File.OpenRead(raster);
                await source.CopyToAsync(output, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staging, destination, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    internal Task<string> PreviewAsync(Uri uri, CancellationToken token)
    {
        var icon = pack.Icons.FirstOrDefault(icon => ArtworkUri(icon) == uri);
        if (icon is null)
        {
            throw new InvalidDataException("The artwork does not belong to the selected icon pack.");
        }

        return store.RenderAsync(pack, icon, token);
    }

    internal MediaReference Reference(IconPackItem icon) => new(Id, Kind, icon.Id);

    private Uri ArtworkUri(IconPackItem icon) => IconPackStore.ArtworkUri(pack, icon);

    private ConnectorMedia ToMedia(IconPackItem icon)
    {
        var uri = ArtworkUri(icon).AbsoluteUri;
        return new ConnectorMedia(Reference(icon), icon.Name, null, null, DisplayName,
            new ConnectorArtwork(null!, uri, uri), SourceUrl: $"https://github.com/{pack.Pack.Source.Repository}",
            SourceName: DisplayName);
    }
}
