namespace FoliCon.Modules.Connectors;

internal sealed record MediaReference(string ConnectorId, string Kind, string ItemId, int? Season = null);

internal sealed record ConnectorArtwork(string ThumbnailUrl, string FullUrl, string PreviewSourceUrl = null);

internal sealed record SearchProvider(string Id, string Name, bool IsConfigured);

internal sealed record ConnectorMedia(MediaReference Reference, string Title, int? Year, double? Rating,
    string Overview, ConnectorArtwork Poster, IReadOnlyList<ConnectorArtwork> EmbeddedArtwork = null,
    string SourceUrl = null, string SourceName = null, string Publisher = null, int? IssueCount = null);

internal enum ConnectorSearchStatus
{
    Found,
    Empty,
    Unavailable,
    AuthenticationRequired,
    RateLimited,
    Failed
}

internal sealed record ConnectorSearchResult(IReadOnlyList<ConnectorMedia> Items, int TotalCount,
    ConnectorSearchStatus Status, string ConnectorId = null)
{
    public static ConnectorSearchResult FromItems(IReadOnlyList<ConnectorMedia> items, int? totalCount = null) =>
        items.Count == 0
            ? WithoutItems(ConnectorSearchStatus.Empty)
            : new(items, Math.Max(items.Count, totalCount ?? 0), ConnectorSearchStatus.Found);

    public static ConnectorSearchResult WithoutItems(ConnectorSearchStatus status) => new([], 0, status);
}

internal interface IMediaConnector
{
    Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title);
    Task<ConnectorSearchResult> LookupAsync(MediaReference reference);
    Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item);
    Task<List<MediaVideo>> GetVideosAsync(MediaReference reference);
}

internal sealed class ConnectorRegistry(DeclarativeConnectorTransport communityTransport = null)
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private volatile Dictionary<string, DeclarativeMediaConnector> _community = new(StringComparer.Ordinal);

    public const string TmdbId = "tmdb";
    public const string IgdbId = "igdb";

    public IMediaConnector Tmdb { get; set; }
    public IMediaConnector Igdb { get; set; }

    public static string GetBuiltInId(string kind) => kind switch
    {
        MediaTypes.game => IgdbId,
        MediaTypes.movie or MediaTypes.tv or MediaTypes.collection => TmdbId,
        _ => null
    };

    public void LoadLocalDefinitions()
    {
        var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FoliCon", "Connectors");
        LoadDefinitions(Path.Combine(AppContext.BaseDirectory, "ConnectorDefinitions"));
        LoadDefinitions(localRoot);
        LoadInstalledDefinitions(ConnectorStore.ForCurrentUser());
    }

    internal void LoadInstalledDefinitions(ConnectorStore store, string? changedId = null)
    {
        var connectors = new Dictionary<string, DeclarativeMediaConnector>(_community, StringComparer.Ordinal);
        foreach (var (id, active) in store.ReadInstalled())
        {
            if (changedId != null && changedId != id)
            {
                continue;
            }

            if (active != null)
            {
                connectors[id] = new DeclarativeMediaConnector(active, communityTransport);
            }
            else
            {
                connectors.Remove(id);
            }
        }

        _community = connectors;
    }

    internal void LoadDefinitions(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
            {
                var path = Path.Combine(directory, "connector.json");
                if (!File.Exists(path))
                {
                    continue;
                }

                try
                {
                    var definition = DeclarativeConnectorDefinition.Load(path);
                    if (!_community.TryAdd(definition.Id, new DeclarativeMediaConnector(definition, communityTransport)))
                    {
                        Logger.Warn("Duplicate connector ID {ConnectorId} in {Definition}", definition.Id, path);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    Logger.Warn("Could not read connector definition {Definition} ({Error})", path, ex.GetType().Name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not enumerate connector definitions in {Directory}", root);
        }
    }

    public IReadOnlyList<ConnectorMode> CommunityModes => _community.Values
        .SelectMany(connector => connector.Modes).DistinctBy(mode => mode.Id).ToArray();

    public string MediaKindName(string id) => CommunityModes.FirstOrDefault(mode => mode.Id == id)?.DisplayName;

    public IReadOnlyList<ConnectorCredentialOption> CredentialOptions => _community.Values
        .Select(connector => connector.CredentialOption).OfType<ConnectorCredentialOption>().ToArray();

    public string ProviderName(string id) => id switch
    {
        TmdbId => "TMDB",
        IgdbId => "IGDB/Twitch",
        _ => id != null && _community.TryGetValue(id, out var connector) ? connector.Name : id
    };

    public bool IsCommunity(string id) => id != null && _community.ContainsKey(id);

    public Task DownloadPosterAsync(string id, Uri uri, string destination, CancellationToken token)
    {
        if (!_community.TryGetValue(id, out var connector))
        {
            throw new InvalidDataException("The artwork connector is unavailable.");
        }

        return connector.DownloadPosterAsync(uri, destination, token);
    }

    public Task<string> PreviewPosterAsync(string id, string url, CancellationToken token) =>
        _community.TryGetValue(id, out var connector)
            ? connector.PreviewPosterAsync(new Uri(url), token)
            : Task.FromResult(url);

    private IMediaConnector GetConnector(string id) => id switch
    {
        TmdbId => Tmdb,
        IgdbId => Igdb,
        null => null,
        _ => _community.GetValueOrDefault(id)
    };

    public bool KnowsSearchMode(string mode) =>
        (mode != MediaTypes.collection && GetBuiltInSearchId(mode) != null) || CommunityModes.Any(kind => kind.Id == mode);

    public IReadOnlyList<SearchProvider> GetSearchProviders(string mode)
    {
        var builtIn = GetBuiltInSearchId(mode);
        return builtIn == null
            ? FindCommunitySearchConnectors(mode)
                .Select(connector => new SearchProvider(connector.Id, connector.Name, connector.HasCredentials)).ToArray()
            : [new SearchProvider(builtIn, ProviderName(builtIn), GetConnector(builtIn) != null)];
    }

    public string GetSearchConnectorId(string mode, string preferredConnectorId = null)
    {
        if (preferredConnectorId != null)
        {
            return SupportsSearch(mode, preferredConnectorId) ? preferredConnectorId : null;
        }

        return GetBuiltInSearchId(mode) ??
            FindCommunitySearchConnectors(mode).OrderByDescending(connector => connector.HasCredentials).FirstOrDefault()?.Id;
    }

    private bool SupportsSearch(string mode, string id)
    {
        var builtIn = GetBuiltInSearchId(mode);
        return builtIn != null
            ? builtIn == id
            : _community.TryGetValue(id, out var connector) && connector.Modes.Any(kind => kind.Id == mode);
    }

    private IEnumerable<DeclarativeMediaConnector> FindCommunitySearchConnectors(string mode) =>
        _community.Values.Where(connector => connector.Modes.Any(kind => kind.Id == mode));

    public bool IsConfigured(string mode, string preferredConnectorId = null) => GetConnector(GetSearchConnectorId(mode, preferredConnectorId)) switch
    {
        DeclarativeMediaConnector connector => connector.HasCredentials,
        { } => true,
        _ => false
    };

    private static string GetBuiltInSearchId(string mode) => mode == MediaTypes.mtv ? TmdbId : GetBuiltInId(mode);

    public async Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title, CancellationToken token = default,
        string preferredConnectorId = null)
    {
        if (preferredConnectorId != null)
        {
            if (!SupportsSearch(mode, preferredConnectorId))
            {
                return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Unavailable) with { ConnectorId = preferredConnectorId };
            }

            return await SearchWithAsync(preferredConnectorId, connector => connector is DeclarativeMediaConnector declarative
                ? declarative.SearchAsync(mode, title, token)
                : connector.SearchAsync(mode, title));
        }

        var builtIn = GetBuiltInSearchId(mode);
        if (builtIn != null)
        {
            return await SearchWithAsync(builtIn, connector => connector.SearchAsync(mode, title));
        }

        var candidates = FindCommunitySearchConnectors(mode).ToArray();
        var outcome = candidates.Length == 0
            ? ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Unavailable)
            : ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.AuthenticationRequired) with { ConnectorId = candidates[0].Id };
        foreach (var connector in candidates.Where(item => item.HasCredentials))
        {
            token.ThrowIfCancellationRequested();
            outcome = await SearchWithAsync(connector.Id, _ => connector.SearchAsync(mode, title, token));
            if (outcome.Status is not (ConnectorSearchStatus.Empty or ConnectorSearchStatus.RateLimited))
            {
                break;
            }
        }

        return outcome;
    }
    public Task<ConnectorSearchResult> LookupAsync(MediaReference reference, CancellationToken token = default) =>
        SearchWithAsync(reference.ConnectorId, connector => connector is DeclarativeMediaConnector declarative
            ? declarative.LookupAsync(reference, token)
            : connector.LookupAsync(reference));

    public Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item, CancellationToken token = default) =>
        GetConnector(item.Reference.ConnectorId) switch
        {
            DeclarativeMediaConnector connector => connector.GetArtworkAsync(item, token),
            { } connector => connector.GetArtworkAsync(item),
            _ => Task.FromResult<IReadOnlyList<ConnectorArtwork>>([])
        };
    public Task<string> GetOverviewAsync(MediaReference reference, CancellationToken token) =>
        GetConnector(reference.ConnectorId) is DeclarativeMediaConnector connector
            ? connector.GetOverviewAsync(reference, token)
            : Task.FromResult<string>(null);

    public Task<List<MediaVideo>> GetVideosAsync(MediaReference reference) =>
        GetConnector(reference.ConnectorId)?.GetVideosAsync(reference) ?? Task.FromResult<List<MediaVideo>>([]);

    private async Task<ConnectorSearchResult> SearchWithAsync(string id,
        Func<IMediaConnector, Task<ConnectorSearchResult>> search)
    {
        var connector = GetConnector(id);
        if (connector == null)
        {
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Unavailable) with { ConnectorId = id };
        }

        try
        {
            return (await search(connector)) with { ConnectorId = id };
        }
        catch (HttpRequestException ex)
        {
            Logger.Warn(ex, "Request failed for connector {ConnectorId}", id);
            var status = ex.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                    ConnectorSearchStatus.AuthenticationRequired,
                System.Net.HttpStatusCode.TooManyRequests => ConnectorSearchStatus.RateLimited,
                System.Net.HttpStatusCode.NotFound => ConnectorSearchStatus.Empty,
                _ => ConnectorSearchStatus.Failed
            };
            return ConnectorSearchResult.WithoutItems(status) with { ConnectorId = id };
        }
    }
}
