namespace FoliCon.Modules.Connectors;

internal sealed record MediaReference(string ConnectorId, string Kind, string ItemId, int? Season = null);

internal sealed record ConnectorArtwork(string ThumbnailUrl, string FullUrl, string PreviewSourceUrl = null,
    string OriginalUrl = null);

internal sealed record SearchProvider(string Id, string Name, bool IsConfigured);

internal sealed record ConnectorMedia(MediaReference Reference, string Title, int? Year, double? Rating,
    string Overview, ConnectorArtwork Poster, IReadOnlyList<ConnectorArtwork> EmbeddedArtwork = null,
    string SourceUrl = null, string SourceName = null, string Publisher = null, int? IssueCount = null,
    string PublisherId = null);

internal enum ConnectorSearchStatus
{
    Found,
    Empty,
    Unavailable,
    CredentialsMissing,
    AuthenticationRequired,
    RateLimited,
    Failed,
    InvalidQuery
}

internal sealed record ConnectorSearchResult(IReadOnlyList<ConnectorMedia> Items, int TotalCount,
    ConnectorSearchStatus Status, string ConnectorId = null,
    Func<CancellationToken, Task<ConnectorSearchResult>> NextPage = null)
{
    public static ConnectorSearchResult FromItems(IReadOnlyList<ConnectorMedia> items, int? totalCount = null) =>
        items.Count == 0
            ? WithoutItems(ConnectorSearchStatus.Empty)
            : new(items, Math.Max(items.Count, totalCount ?? 0), ConnectorSearchStatus.Found);

    public static ConnectorSearchResult WithoutItems(ConnectorSearchStatus status) => new([], 0, status);

    public ConnectorSearchResult RestrictToPublisher(string publisherId)
    {
        if (publisherId == null)
        {
            return this;
        }

        var result = Items.Count == 0 ? this : FromItems([
            .. Items.Where(item => item.PublisherId == publisherId)
        ]);
        return result with
        {
            ConnectorId = ConnectorId,
            NextPage = NextPage == null ? null : async token => (await NextPage(token)).RestrictToPublisher(publisherId)
        };
    }
}

[SuppressMessage("Sonar", "S3871:Exception types should be public",
    Justification = "The connector registry converts this internal control-flow signal to a search status.")]
internal sealed class ConnectorCredentialsMissingException : Exception { }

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
    private volatile Dictionary<string, IconPackConnector> _iconPacks = new(StringComparer.Ordinal);
    internal bool IconPacksPartiallyLoaded { get; private set; }

    public const string TmdbId = "tmdb";
    public const string IgdbId = "igdb";

    public IMediaConnector Tmdb { get; set; }
    public IMediaConnector Igdb { get; set; }

    internal ConnectorRegistry CaptureWorkflow() => new(communityTransport)
    {
        _community = _community,
        _iconPacks = _iconPacks,
        IconPacksPartiallyLoaded = IconPacksPartiallyLoaded,
        Tmdb = Tmdb,
        Igdb = Igdb
    };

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
        LoadDefinitions(localRoot);
        var store = ConnectorStore.ForCurrentUser();
        store.RecoverStaging();
        LoadInstalledDefinitions(store);
    }

    internal async Task LoadIconPacksAsync(IconPackStore store, CancellationToken token,
        IReadOnlyList<string> additionalRepositories = null)
    {
        var sources = additionalRepositories ?? [];
        var external = Task.WhenAll(sources.Select(LoadExternalIconPacksAsync));
        (IconPackConnector[] Entries, bool IsPartial) official = ([], false);
        Exception officialFailure = null;
        try
        {
            official = await LoadIconPackSourceAsync(store, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IconPackStore.Recoverable(ex, token))
        {
            officialFailure = ex;
            Logger.Debug(ex, "The Icon Packs catalog is unavailable");
        }

        var catalogs = (await external.ConfigureAwait(false)).Prepend(official).ToArray();
        var packs = catalogs.SelectMany(catalog => catalog.Entries)
            .OrderBy(pack => pack.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToDictionary(pack => pack.Id, StringComparer.Ordinal);
        token.ThrowIfCancellationRequested();
        if (packs.Count == 0 && officialFailure != null && !HasFolderIconConnectors)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(officialFailure);
        }
        _iconPacks = packs;
        IconPacksPartiallyLoaded = officialFailure != null || catalogs.Any(catalog => catalog.IsPartial);

        async Task<(IconPackConnector[] Entries, bool IsPartial)> LoadExternalIconPacksAsync(string repository)
        {
            try
            {
                return await LoadIconPackSourceAsync(IconPackStore.ForGitHubRepository(repository), token)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return ([], false);
            }
            catch (Exception ex) when (IconPackStore.Recoverable(ex, token))
            {
                Logger.Debug(ex, "Icon packs unavailable in {StoreRepository}", repository);
                return ([], true);
            }
        }
    }

    private async Task<(IconPackConnector[] Entries, bool IsPartial)> LoadIconPackSourceAsync(
        IconPackStore store, CancellationToken token)
    {
        var previous = IconPacksPartiallyLoaded
            ? _iconPacks.Values.Where(pack => pack.Repository == store.Repository)
                .ToDictionary(pack => pack.Snapshot.Pack.Id, pack => pack.Snapshot, StringComparer.Ordinal)
            : null;
        var catalog = await store.GetSearchPacksAsync(token, previous).ConfigureAwait(false);
        return (catalog.Packs.Select(pack => new IconPackConnector(store, pack)).ToArray(), catalog.IsPartial);
    }

    internal bool HasFolderIconConnectors => FindCommunitySearchConnectors(IconPackConnector.Kind).Any();

    internal void LoadInstalledDefinitions(ConnectorStore store, string changedId = null)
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

        var connectors = new Dictionary<string, DeclarativeMediaConnector>(_community, StringComparer.Ordinal);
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
                    if (!connectors.TryAdd(definition.Id, new DeclarativeMediaConnector(definition, communityTransport)))
                    {
                        Logger.Warn("Duplicate connector ID {ConnectorId} in {Definition}", definition.Id, path);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    Logger.Warn(ex, "Could not read connector definition {Definition}", path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not enumerate connector definitions in {Directory}", root);
        }

        _community = connectors;
    }

    public IReadOnlyList<ConnectorMode> GetCommunityModes() =>
    [
        .. _community.Values
            .SelectMany(connector => connector.Modes).DistinctBy(mode => mode.Id)
    ];

    public IEnumerable<ConnectorMode> CommunitySearchModes
    {
        get
        {
            var options = FindOptions.ToArray();
            return GetCommunityModes()
                .Where(mode => mode.Id != IconPackConnector.Kind && KnowsSearchMode(mode.Id) && !options.Any(option =>
                    option.Kind == mode.Id || option.SeriesKind == mode.Id))
                .Concat(options.Select(option => new ConnectorMode(option.MediaType,
                    MediaKindName(option.MediaType) ?? (option.MediaType == MediaTypes.comic ? "Comics" : option.MediaType))))
                .Append(new ConnectorMode(IconPackConnector.Kind, IconPackConnector.Name))
                .DistinctBy(mode => mode.Id);
        }
    }

    private IEnumerable<ConnectorFindOption> FindOptions => _community.Values
        .SelectMany(connector => connector.FindOptions).DistinctBy(option => option.Kind);

    internal ConnectorFindOption GetFindOption(string kind) => FindOptions.FirstOrDefault(option => option.Kind == kind);

    internal ConnectorFindOption GetFindOption(string kind, string connectorId) =>
        _community.TryGetValue(connectorId, out var connector) && SupportsCommunitySearch(connector, kind)
            ? connector.FindOptions.FirstOrDefault(option => option.Kind == kind)
            : null;

    internal IReadOnlyList<ConnectorFindOption> GetFindOptions(string mediaType) =>
    [
        .. FindOptions
            .Where(option => option.MediaType == mediaType)
            .OrderByDescending(option => option.IsDefault)
            .ThenByDescending(option => mediaType == MediaTypes.comic && option.Kind == MediaTypes.comicVolume)
    ];

    public string MediaKindName(string id) => id == IconPackConnector.Kind
        ? IconPackConnector.Name
        : GetCommunityModes().FirstOrDefault(mode => mode.Id == id)?.DisplayName;

    public IReadOnlyList<ConnectorCredentialOption> GetCredentialOptions() =>
    [
        .. _community.Values
            .Select(connector => connector.CredentialOption).OfType<ConnectorCredentialOption>()
    ];

    public string ProviderName(string id) => id switch
    {
        TmdbId => "TMDB",
        IgdbId => "IGDB/Twitch",
        not null when _iconPacks.TryGetValue(id, out var pack) => pack.DisplayName,
        _ => id != null && _community.TryGetValue(id, out var connector) ? connector.Name : id
    };

    public bool IsCommunity(string id) => id != null && _community.ContainsKey(id);

    internal bool IsIconPack(string id) => id != null && _iconPacks.ContainsKey(id);

    internal bool IsSelectedIconPackUnavailable(string mode, string preferred) =>
        mode == IconPackConnector.Kind && preferred != null && !SupportsSearch(mode, preferred);

    internal bool MatchesExcludedTitle(string connectorId, ConnectorFindOption option, string title) =>
        _community.TryGetValue(connectorId, out var connector) &&
        connector.MatchesExcludedTitle(option, title);

    public Task DownloadPosterAsync(string id, Uri uri, string destination, CancellationToken token)
    {
        if (_iconPacks.TryGetValue(id, out var pack))
        {
            return pack.CopyArtworkAsync(uri, destination, token);
        }

        if (!_community.TryGetValue(id, out var connector))
        {
            throw new InvalidDataException("The artwork connector is unavailable.");
        }

        return connector.DownloadPosterAsync(uri, destination, token);
    }

    public Task<string> PreviewPosterAsync(string id, string url, CancellationToken token, bool original = false)
    {
        if (_iconPacks.TryGetValue(id, out var pack))
        {
            return pack.PreviewAsync(new Uri(url), token);
        }

        return _community.TryGetValue(id, out var connector)
            ? connector.PreviewPosterAsync(new Uri(url), token, original)
            : Task.FromResult(url);
    }

    private IMediaConnector GetConnector(string id) => id switch
    {
        TmdbId => Tmdb,
        IgdbId => Igdb,
        null => null,
        _ when _iconPacks.TryGetValue(id, out var pack) => pack,
        _ => _community.GetValueOrDefault(id)
    };

    public bool KnowsSearchMode(string mode) =>
        mode == IconPackConnector.Kind ||
        (mode != MediaTypes.collection && GetBuiltInSearchId(mode) != null) || FindCommunitySearchConnectors(mode).Any();

    public IReadOnlyList<SearchProvider> GetSearchProviders(string mode)
    {
        if (mode == IconPackConnector.Kind)
        {
            return
            [
                .. _iconPacks.Values.Select(pack => new SearchProvider(pack.Id, pack.DisplayName, true)),
                .. FindCommunitySearchConnectors(mode).Select(connector => new SearchProvider(connector.Id, connector.Name, connector.HasCredentials))
            ];
        }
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

        if (mode == IconPackConnector.Kind && _iconPacks.Count > 0)
        {
            return _iconPacks.Keys.FirstOrDefault();
        }
        return GetBuiltInSearchId(mode) ??
            FindCommunitySearchConnectors(mode).OrderByDescending(connector => connector.HasCredentials).FirstOrDefault()?.Id;
    }

    private bool SupportsSearch(string mode, string id)
    {
        if (mode == IconPackConnector.Kind && _iconPacks.ContainsKey(id))
        {
            return true;
        }
        var builtIn = GetBuiltInSearchId(mode);
        return builtIn != null
            ? builtIn == id
            : _community.TryGetValue(id, out var connector) && SupportsCommunitySearch(connector, mode);
    }

    private IEnumerable<DeclarativeMediaConnector> FindCommunitySearchConnectors(string mode) =>
        _community.Values.Where(connector => SupportsCommunitySearch(connector, mode));

    private bool SupportsCommunitySearch(DeclarativeMediaConnector connector, string mode)
    {
        if (!connector.Modes.Any(kind => kind.Id == mode))
        {
            return false;
        }

        var option = GetFindOption(mode);
        if (option == null)
        {
            return mode != MediaTypes.comicPublisher;
        }

        if (connector.FindOptions.Count == 0)
        {
            return option.MediaType == mode && option.SeriesKind == null;
        }

        return connector.FindOptions.Any(candidate => candidate.Kind == mode && candidate.MediaType == option.MediaType &&
            (candidate.SeriesKind == null) == (option.SeriesKind == null));
    }

    public bool IsConfigured(string mode, string preferredConnectorId = null) => GetConnector(GetSearchConnectorId(mode, preferredConnectorId)) switch
    {
        DeclarativeMediaConnector connector => connector.HasCredentials,
        { } => true,
        _ => false
    };

    private static string GetBuiltInSearchId(string mode) => mode == MediaTypes.mtv ? TmdbId : GetBuiltInId(mode);

    internal Task<ConnectorSearchResult> SearchOperationAsync(string kind, ParsedTitle title, string connectorId,
        CancellationToken token) => SearchWithAsync(connectorId, connector =>
        connector is DeclarativeMediaConnector declarative && declarative.Modes.Any(mode => mode.Id == kind)
            ? declarative.SearchAsync(kind, title, token)
            : Task.FromResult(ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Unavailable)));

    public async Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title, string preferredConnectorId = null,
        CancellationToken token = default)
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

        if (mode == IconPackConnector.Kind && _iconPacks.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            return IconPackConnector.Search(_iconPacks.Values.SelectMany(pack => pack.Items), title.Title);
        }

        var candidates = FindCommunitySearchConnectors(mode).ToArray();
        var outcome = candidates.Length == 0
            ? ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Unavailable)
            : ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.CredentialsMissing) with { ConnectorId = candidates[0].Id };
        foreach (var connector in candidates.Where(item => item.HasCredentials))
        {
            token.ThrowIfCancellationRequested();
            outcome = await SearchWithAsync(connector.Id, _ => connector.SearchAsync(mode, title, token));
            if (outcome.NextPage != null || outcome.Status is not (ConnectorSearchStatus.Empty or ConnectorSearchStatus.RateLimited))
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

    internal bool CanBrowseArtwork(ConnectorMedia item) => item.Reference.Kind != IconPackConnector.Kind &&
        (item.Poster != null || item.EmbeddedArtwork?.Count > 0 ||
        GetConnector(item.Reference.ConnectorId) is DeclarativeMediaConnector connector && connector.HasArtworkGallery(item.Reference.Kind));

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

    private Task<ConnectorSearchResult> SearchWithAsync(string id,
        Func<IMediaConnector, Task<ConnectorSearchResult>> search)
    {
        var connector = GetConnector(id);
        return connector == null
            ? Task.FromResult(ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Unavailable) with { ConnectorId = id })
            : ReadResultsAsync(id, () => search(connector));
    }

    private static async Task<ConnectorSearchResult> ReadResultsAsync(string id, Func<Task<ConnectorSearchResult>> read)
    {
        try
        {
            var result = await read();
            return result with
            {
                ConnectorId = id,
                NextPage = result.NextPage == null ? null : token => ReadResultsAsync(id, () => result.NextPage(token))
            };
        }
        catch (ConnectorCredentialsMissingException)
        {
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.CredentialsMissing) with { ConnectorId = id };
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
