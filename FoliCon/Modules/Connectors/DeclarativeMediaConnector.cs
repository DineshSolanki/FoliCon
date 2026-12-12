#nullable enable

using JsonException = System.Text.Json.JsonException;

namespace FoliCon.Modules.Connectors;

internal sealed class DeclarativeMediaConnector(DeclarativeConnectorDefinition definition,
    DeclarativeConnectorTransport? transport = null, Func<string?>? getApiKey = null) : IMediaConnector
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly DeclarativeConnectorTransport _transport = transport ?? new();
    private readonly Func<string?> _readApiKey = getApiKey ?? (() => definition.RequiresApiKey
        ? Services.Settings.ReadConnectorKey(ConnectorCredentialScope.From(definition.Id, definition.ApiOrigin, definition.Auth))
        : null);
    private readonly Uri _apiOrigin = new(definition.ApiOrigin);
    private readonly Uri[] _artworkOrigins =
    [
        .. definition.ArtworkOrigins.Select(origin => new Uri(origin))
    ];
    private readonly IReadOnlyList<ConnectorArtworkRedirect> _artworkRedirects = definition.ArtworkRedirects ?? [];
    private readonly SemaphoreSlim _apiGate = new(1);
    private long _lastApiRequest;
    private readonly Dictionary<(ConnectorOperation Operation, Uri Uri, string? Body), CachedResponse> _responseCache = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _requestsByOperation = new();
    private string? _activeApiKey;
    private sealed record CachedResponse(JsonElement Document, DateTimeOffset ExpiresAt);
    private sealed record SearchQuery(string Kind, ConnectorOperation Operation, string Title,
        ConnectorTitleMatch? ParsedTitle, int? RequestedYear);

    public string Id => definition.Id;
    public string Name => definition.DisplayName;
    public bool HasCredentials => !definition.RequiresApiKey || !string.IsNullOrWhiteSpace(_readApiKey());
    public ConnectorCredentialOption? CredentialOption => definition.RequiresApiKey
        ? new(ConnectorCredentialScope.From(Id, definition.ApiOrigin, definition.Auth), Name, definition.Auth.PortalUrl)
        : null;
    public IReadOnlyList<ConnectorMode> Modes => definition.MediaKinds;

    internal IReadOnlyList<ConnectorFindOption> FindOptions { get; } =
        definition.FindOptions ?? LegacyFindOptions(definition);

    internal bool MatchesExcludedTitle(ConnectorFindOption option, string title) =>
        option.SkipTitleKinds?.Any(kind => definition.ForKind(kind).Search.TitleParser?.Parse(title) != null) == true;

    private static ConnectorFindOption[] LegacyFindOptions(DeclarativeConnectorDefinition definition)
    {
        var kinds = definition.MediaKinds.Select(mode => mode.Id).ToHashSet(StringComparer.Ordinal);
        var options = new List<ConnectorFindOption>();
        if (kinds.Contains(MediaTypes.comicVolume))
        {
            options.Add(new(MediaTypes.comic, MediaTypes.comicVolume, "Volumes", IsDefault: true));
        }

        if (kinds.Contains(MediaTypes.comic))
        {
            options.Add(new(MediaTypes.comic, MediaTypes.comic, "Issues"));
        }

        if (kinds.Contains(MediaTypes.comicPublisher) && kinds.Contains(MediaTypes.comicVolume))
        {
            var titleKinds = new[] { MediaTypes.comicVolume, MediaTypes.comic }.Where(kinds.Contains).ToArray();
            options.Add(new(MediaTypes.comic, MediaTypes.comicPublisher, "Publisher & series",
                SeriesKind: MediaTypes.comicVolume, SkipTitleKinds: titleKinds));
        }

        return
        [
            .. options
        ];
    }

    public Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title) =>
        SearchAsync(mode, title, CancellationToken.None);

    public Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title, CancellationToken token)
    {
        if (!Modes.Any(kind => kind.Id == mode))
        {
            return Task.FromResult(ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Unavailable));
        }

        var operation = definition.ForKind(mode).Search;
        var parsed = operation.TitleParser?.Parse(title.Title);
        var query = parsed is { Issue: null } ? parsed.Title : title.Title;
        var requestedYear = operation.MatchTitleYear && parsed?.Issue == null ? parsed?.Year : null;
        return SearchPageAsync(new SearchQuery(mode, operation, query, parsed, requestedYear), 1, token);
    }

    private async Task<ConnectorSearchResult> SearchPageAsync(SearchQuery search, int page, CancellationToken token)
    {
        var (mode, operation, query, parsed, requestedYear) = search;
        try
        {
            var root = await FetchJsonAsync(operation, query, null, page, token).ConfigureAwait(false);
            var items = Select(root, operation.ItemsPointer);
            if (items.ValueKind != JsonValueKind.Array)
            {
                return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Failed);
            }

            var ranked = operation.MatchTitleYear && parsed?.Issue == null
                ? RankYearResults(items, operation.Mapping, query, requestedYear)
                : RankIssueResults(items, operation.Mapping, parsed);
            var results = ranked
                .Select(item => Map(item, operation.Mapping, mode))
                .OfType<ConnectorMedia>().ToArray();
            var total = Select(root, operation.TotalPointer);
            var totalCount = total.ValueKind == JsonValueKind.Number && total.TryGetInt32(out var count) && count >= 0
                ? count : (int?)null;
            var result = ConnectorSearchResult.FromItems(results, requestedYear == null ? totalCount : null);
            if (HasNextSearchPage(operation, root, items.GetArrayLength(), page, totalCount))
            {
                return result with { NextPage = nextToken => SearchPageAsync(search, page + 1, nextToken) };
            }

            return result;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.BadRequest)
        {
            Logger.Debug(ex, "Search request rejected by connector {ConnectorId}", Id);
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.InvalidQuery);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            Logger.Warn(ex, "Invalid search response from connector {ConnectorId}", Id);
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Failed);
        }
    }

    private static bool HasNextSearchPage(ConnectorOperation operation, JsonElement root, int itemCount, int page,
        int? totalCount) =>
        operation.Pagination is { } paging && page < int.MaxValue &&
        (operation.NextPagePointer is { } pointer
            ? Select(root, pointer).ValueKind == JsonValueKind.True
            : itemCount >= paging.PageSize && (totalCount == null || (long)page * paging.PageSize < totalCount));

    public Task<ConnectorSearchResult> LookupAsync(MediaReference reference) =>
        LookupAsync(reference, CancellationToken.None);

    public async Task<ConnectorSearchResult> LookupAsync(MediaReference reference, CancellationToken token)
    {
        var lookup = definition.LookupForKind(reference.Kind);
        if (lookup == null || !IsItemId(reference.ItemId))
        {
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty);
        }

        try
        {
            var root = await GetLookupAsync(lookup, reference.ItemId, token).ConfigureAwait(false);
            var result = Map(root, lookup.Mapping, reference.Kind);
            if (result?.Reference != reference)
            {
                return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty);
            }

            var poster = await CacheArtworkPreviewAsync(result.Poster, token).ConfigureAwait(false);
            return ConnectorSearchResult.FromItems([result with { Poster = poster }]);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            Logger.Warn(ex, "Invalid lookup response from connector {ConnectorId}", Id);
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Failed);
        }
    }

    internal bool HasArtworkGallery(string kind) => definition.ForKind(kind).LookupById.Mapping.AlternateArtwork != null;

    public Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item) =>
        GetArtworkAsync(item, CancellationToken.None);

    public async Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item, CancellationToken token)
    {
        var lookup = definition.LookupForKind(item.Reference.Kind);
        var mapping = lookup?.Mapping.AlternateArtwork;
        IReadOnlyList<ConnectorArtwork> primary = item.Poster == null ? [] : [item.Poster];
        if (mapping == null || !IsItemId(item.Reference.ItemId))
        {
            return primary;
        }

        if (mapping.Source is { } source)
        {
            var gallery = await GetArtworkGalleryAsync(source, item.Reference.ItemId, mapping, token).ConfigureAwait(false);
            if (gallery.Length <= 1 && mapping.Related is { } related)
            {
                gallery = await AddRelatedArtworkAsync(lookup!, item.Reference.ItemId, mapping, related, gallery, token)
                    .ConfigureAwait(false);
            }

            return gallery.Length == 0 ? primary : gallery;
        }

        var root = await GetLookupAsync(lookup!, item.Reference.ItemId, token).ConfigureAwait(false);
        var values = Select(root, mapping.ItemsPointer);
        if (values.ValueKind != JsonValueKind.Array || GetItemId(root, lookup!.Mapping) != item.Reference.ItemId)
        {
            return primary;
        }

        if (mapping.Url is { } urls)
        {
            var variants = ReadArtworkUrls(values, urls);
            return item.Poster == null ? variants : [item.Poster, .. variants.Where(artwork => artwork.FullUrl != item.Poster.FullUrl)];
        }

        var artwork = values.EnumerateArray()
            .Select(value => CreateArtworkReference(value, mapping.Thumbnail!, mapping.Full!))
            .OfType<ConnectorArtwork>()
            .DistinctBy(cover => cover.FullUrl, StringComparer.Ordinal)
            .ToArray();
        return artwork.Length == 0 ? primary : artwork;
    }

    private ConnectorArtwork[] ReadArtworkUrls(JsonElement values, ConnectorArtworkUrlMapping urls) =>
        values.ValueKind != JsonValueKind.Array ? [] :
        [
            .. values.EnumerateArray()
                .Select(value => MapArtworkUrl(value, urls, requireFull: true))
                .OfType<ConnectorArtwork>()
                .DistinctBy(artwork => artwork.FullUrl, StringComparer.Ordinal)
        ];

    private async Task<ConnectorArtwork[]> GetArtworkGalleryAsync(ConnectorArtworkSource source, string itemId,
        ConnectorArtworkMapping mapping, CancellationToken token)
    {
        var origin = new Uri(source.Origin);
        var path = source.Path.Replace("{id}", Uri.EscapeDataString(itemId), StringComparison.Ordinal);
        try
        {
            var bytes = await _transport.GetArtworkJsonAsync(new Uri(origin, path), origin, _artworkRedirects, token)
                .ConfigureAwait(false);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            return ReadArtworkUrls(Select(document.RootElement, mapping.ItemsPointer), mapping.Url!);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException)
        {
            Logger.Debug(ex, "Artwork gallery unavailable for connector {ConnectorId}", Id);
            return [];
        }
    }

    private async Task<ConnectorArtwork[]> AddRelatedArtworkAsync(ConnectorOperation lookup, string itemId,
        ConnectorArtworkMapping mapping, ConnectorRelatedArtwork related, ConnectorArtwork[] gallery, CancellationToken token)
    {
        try
        {
            var root = await GetLookupAsync(lookup, itemId, token).ConfigureAwait(false);
            var items = Select(root, related.ItemsPointer);
            if (GetItemId(root, lookup.Mapping) != itemId || items.ValueKind != JsonValueKind.Array)
            {
                return gallery;
            }

            var ids = items.EnumerateArray().Select(entry => GetText(Select(entry, related.IdPointer)))
                .Where(IsItemId).Distinct(StringComparer.Ordinal).Take(3);
            var editions = await Task.WhenAll(ids.Select(id => GetArtworkGalleryAsync(related.Source, id!, mapping, token)))
                .ConfigureAwait(false);
            return
            [
                .. gallery.Concat(editions.SelectMany(images => images))
                    .DistinctBy(image => image.FullUrl, StringComparer.Ordinal)
            ];
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException or ConnectorCredentialsMissingException)
        {
            Logger.Debug(ex, "Related artwork unavailable for connector {ConnectorId}", Id);
            return gallery;
        }
    }

    public async Task<string?> GetOverviewAsync(MediaReference reference, CancellationToken token)
    {
        var lookup = definition.LookupForKind(reference.Kind);
        if (lookup?.Mapping.Overview == null || !IsItemId(reference.ItemId))
        {
            return null;
        }

        var root = await GetLookupAsync(lookup, reference.ItemId, token).ConfigureAwait(false);
        var mapping = lookup.Mapping;
        return GetItemId(root, mapping) == reference.ItemId ? ReadOverview(root, mapping.Overview, mapping.OverviewFormat) : null;
    }

    public async Task<List<MediaVideo>> GetVideosAsync(MediaReference reference)
    {
        var lookup = definition.LookupForKind(reference.Kind);
        if (lookup?.Mapping.Trailer is not { } trailer || !IsItemId(reference.ItemId))
        {
            return [];
        }

        var root = await GetLookupAsync(lookup, reference.ItemId, CancellationToken.None).ConfigureAwait(false);
        var site = GetText(Select(root, trailer.Site));
        var video = GetText(Select(root, trailer.Id))?.Trim();
        return GetItemId(root, lookup.Mapping) == reference.ItemId &&
            string.Equals(site, "YouTube", StringComparison.OrdinalIgnoreCase) &&
            video is { Length: 11 } && video.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                ? [new MediaVideo("Trailer", $"https://www.youtube.com/embed/{video}")]
                : [];
    }

    public Task DownloadPosterAsync(Uri uri, string destination, CancellationToken token) =>
        _transport.DownloadPosterAsync(uri, GetArtworkOrigin(uri), destination, _artworkRedirects, token);

    public Task<string> PreviewPosterAsync(Uri uri, CancellationToken token, bool original = false) =>
        _transport.CachePreviewAsync(uri, GetArtworkOrigin(uri), _artworkRedirects, token, original);

    private Uri GetArtworkOrigin(Uri uri) =>
        _artworkOrigins.FirstOrDefault(origin => DeclarativeConnectorTransport.IsOnOrigin(uri, origin))
        ?? throw new InvalidDataException("The artwork URL left its declared HTTPS origin.");

    private async Task<JsonElement> GetLookupAsync(ConnectorOperation lookup, string itemId, CancellationToken token)
    {
        var root = await FetchJsonAsync(lookup, null, itemId, 1, token).ConfigureAwait(false);
        return SelectLookupResult(root, lookup);
    }
    private static JsonElement SelectLookupResult(JsonElement root, ConnectorOperation operation) =>
        operation.ResultPointer == null ? root : Select(root, operation.ResultPointer);

    private static bool IsCacheableResponse(JsonElement root, ConnectorOperation operation, string? itemId)
    {
        if (itemId == null)
        {
            return Select(root, operation.ItemsPointer).ValueKind == JsonValueKind.Array;
        }

        var result = SelectLookupResult(root, operation);
        return result.ValueKind == JsonValueKind.Object && GetItemId(result, operation.Mapping) == itemId &&
            !string.IsNullOrWhiteSpace(GetResultTitle(result, operation.Mapping));
    }

    private async Task<JsonElement> FetchJsonAsync(ConnectorOperation operation, string? title, string? itemId, int page,
        CancellationToken token)
    {
        var body = operation.GraphQl == null ? null : BuildGraphQlBody(operation, title, itemId, page);
        var uri = body == null ? BuildUri(operation, title, itemId, page) : new Uri(_apiOrigin, operation.Path);
        var cacheKey = (operation, uri, body);
        await _apiGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var key = definition.RequiresApiKey ? _readApiKey() : null;
            if (definition.RequiresApiKey && string.IsNullOrWhiteSpace(key))
            {
                throw new ConnectorCredentialsMissingException();
            }

            if (!string.Equals(_activeApiKey, key, StringComparison.Ordinal))
            {
                _activeApiKey = key;
                _responseCache.Clear();
            }

            if (_responseCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return cached.Document;
            }

            var bytes = await FetchResponseAsync(operation, uri, body, key, token).ConfigureAwait(false);

            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            if (body != null && document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                throw new InvalidDataException("The GraphQL API reported an error.");
            }
            if (definition.ResponseStatus is { } status)
            {
                ValidateResponseStatus(document.RootElement, status);
            }
            var root = document.RootElement.Clone();
            if (!IsCacheableResponse(root, operation, itemId))
            {
                return root;
            }

            if (_responseCache.Count >= 32)
            {
                _responseCache.Clear();
            }

            _responseCache[cacheKey] = new CachedResponse(root, DateTimeOffset.UtcNow.AddMinutes(5));
            return root;
        }
        finally
        {
            _apiGate.Release();
        }
    }

    private async Task<byte[]> FetchResponseAsync(ConnectorOperation operation, Uri uri, string? body,
        string? key, CancellationToken token)
    {
        if (_lastApiRequest != 0)
        {
            var wait = TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(_lastApiRequest);
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, token).ConfigureAwait(false);
            }
        }

        TrackRequest(operation);
        _lastApiRequest = Stopwatch.GetTimestamp();
        if (body != null)
        {
            return await _transport.PostGraphQlAsync(uri, _apiOrigin, body, token).ConfigureAwait(false);
        }

        return key == null
            ? await _transport.GetJsonAsync(uri, _apiOrigin, token).ConfigureAwait(false)
            : await _transport.GetAuthenticatedJsonAsync(uri, _apiOrigin, definition.Auth, key, token).ConfigureAwait(false);
    }

    private void TrackRequest(ConnectorOperation operation)
    {
        if (operation.RequestsPerHour is not { } quota)
        {
            return;
        }

        if (!_requestsByOperation.TryGetValue(operation.Path, out var requests))
        {
            requests = new Queue<DateTimeOffset>();
            _requestsByOperation.Add(operation.Path, requests);
        }

        var now = DateTimeOffset.UtcNow;
        while (requests.TryPeek(out var oldest) && now - oldest >= TimeSpan.FromHours(1))
        {
            requests.Dequeue();
        }

        if (requests.Count >= quota)
        {
            throw new HttpRequestException("Connector request quota reached.", null, System.Net.HttpStatusCode.TooManyRequests);
        }

        requests.Enqueue(now);
    }

    internal static void ValidateResponseStatus(JsonElement root, ConnectorResponseStatus mapping)
    {
        var code = Select(root, mapping.Pointer);
        if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var status))
        {
            throw new InvalidDataException("The connector response is missing a status code.");
        }

        if (status == mapping.Success)
        {
            return;
        }

        var errorStatus = status switch
        {
            _ when mapping.AuthenticationErrors?.Contains(status) == true => System.Net.HttpStatusCode.Unauthorized,
            _ when mapping.NotFound?.Contains(status) == true => System.Net.HttpStatusCode.NotFound,
            _ when mapping.RateLimited?.Contains(status) == true => System.Net.HttpStatusCode.TooManyRequests,
            _ => System.Net.HttpStatusCode.BadGateway
        };
        throw new HttpRequestException("The connector provider returned an API error.", null, errorStatus);
    }
    private static string BuildGraphQlBody(ConnectorOperation operation, string? title, string? itemId, int page)
    {
        var graphQl = operation.GraphQl!;
        var variables = new Dictionary<string, object?>();
        foreach (var (name, input) in graphQl.Variables)
        {
            variables[name] = input switch
            {
                "title" => title,
                "id" => itemId,
                "integerId" when int.TryParse(itemId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) => id,
                _ => throw new InvalidDataException("Invalid GraphQL variable value.")
            };
        }

        if (operation.Pagination is { } paging)
        {
            variables[paging.PositionParameter] = paging.Position(page);
            variables[paging.PageSizeParameter] = paging.PageSize;
        }

        return System.Text.Json.JsonSerializer.Serialize(new { operationName = "FoliCon", query = graphQl.Document, variables });
    }

    private Uri BuildUri(ConnectorOperation operation, string? title, string? itemId, int page)
    {
        var path = itemId == null ? operation.Path
            : operation.Path.Replace("{id}", Uri.EscapeDataString(itemId), StringComparison.Ordinal);
        var uri = new UriBuilder(new Uri(_apiOrigin, path));
        var query = (operation.Query ?? []).Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value.Literal ?? (pair.Value.Prefix + title))}");
        if (operation.Pagination is { } paging)
        {
            query = query.Concat([
                string.Create(CultureInfo.InvariantCulture, $"{paging.PositionParameter}={paging.Position(page)}"),
                string.Create(CultureInfo.InvariantCulture, $"{paging.PageSizeParameter}={paging.PageSize}")
            ]);
        }

        uri.Query = string.Join("&", query);
        return uri.Uri;
    }

    private static IEnumerable<JsonElement> RankIssueResults(JsonElement items, ConnectorResultMapping mapping,
        ConnectorTitleMatch? parsed)
    {
        var candidates = items.EnumerateArray();
        if (mapping.SeriesTitle == null || mapping.IssueNumber == null || parsed?.Issue == null)
        {
            return candidates;
        }

        return candidates.OrderByDescending(item =>
        {
            var seriesName = GetText(Select(item, mapping.SeriesTitle))?.Trim();
            var issueNumber = GetText(Select(item, mapping.IssueNumber))?.Trim();
            if (!string.Equals(seriesName, parsed.Title, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(issueNumber, parsed.Issue, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            var matchesYear = parsed.Year.HasValue && GetYear(Select(item, mapping.Year)) == parsed.Year;
            var issueTitle = ReadMappedTitle(item, mapping);
            var hasDistinctTitle = !string.IsNullOrWhiteSpace(issueTitle) &&
                !string.Equals(issueTitle, seriesName, StringComparison.OrdinalIgnoreCase);
            return 1 + (matchesYear ? 2 : 0) + (hasDistinctTitle ? 1 : 0);
        });
    }

    private static IEnumerable<JsonElement> RankYearResults(JsonElement items, ConnectorResultMapping mapping, string title, int? year) =>
        items.EnumerateArray()
            .Where(item => year == null || GetYear(Select(item, mapping.Year)) == year)
            .OrderByDescending(item => string.Equals(ReadMappedTitle(item, mapping)?.Trim(), title.Trim(),
                StringComparison.OrdinalIgnoreCase));

    private ConnectorMedia? Map(JsonElement item, ConnectorResultMapping mapping, string mode)
    {
        var id = GetItemId(item, mapping);
        var title = GetResultTitle(item, mapping);

        if (!IsItemId(id) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var year = GetYear(Select(item, mapping.Year));
        var overview = ReadOverview(item, mapping.Overview, mapping.OverviewFormat);
        var source = GetPublicUri(Select(item, mapping.SourceUrl));
        if (source != null && !DeclarativeConnectorTransport.IsOnOrigin(source, _apiOrigin))
        {
            source = null;
        }

        var poster = mapping switch
        {
            { Poster: { } cover } => MapCover(item, cover),
            { PosterUrl: { } urls } => MapArtworkUrl(item, urls),
            _ => null
        };
        var count = int.TryParse(GetText(Select(item, mapping.IssueCount)), NumberStyles.None,
            CultureInfo.InvariantCulture, out var issues) ? issues : (int?)null;
        return new ConnectorMedia(new MediaReference(Id, mode, id!), title, year, null, overview ?? "", poster,
            SourceUrl: source?.AbsoluteUri, SourceName: source == null ? null : Name,
            Publisher: GetText(Select(item, mapping.Publisher)), IssueCount: count,
            PublisherId: GetText(Select(item, mapping.PublisherId)));
    }

    internal static string? GetResultTitle(JsonElement item, ConnectorResultMapping mapping)
    {
        var title = ReadMappedTitle(item, mapping);
        var series = GetText(Select(item, mapping.SeriesTitle));
        var issue = GetText(Select(item, mapping.IssueNumber));
        if (string.IsNullOrWhiteSpace(series))
        {
            return title;
        }

        var heading = string.IsNullOrWhiteSpace(issue) ? series : $"{series} #{issue}";
        return string.IsNullOrWhiteSpace(title) || title == series ? heading : $"{heading} · {title}";
    }

    private static string? ReadMappedTitle(JsonElement item, ConnectorResultMapping mapping)
    {
        var title = GetText(Select(item, mapping.Title));
        return string.IsNullOrWhiteSpace(title) && mapping.TitleFallbacks is { } fallbacks
            ? fallbacks.Select(pointer => ReadFallbackTitle(Select(item, pointer))).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            : title;
    }

    private static string? ReadFallbackTitle(JsonElement value) => value.ValueKind == JsonValueKind.Object
        ? value.EnumerateObject().Select(entry => GetText(entry.Value)).FirstOrDefault(title => !string.IsNullOrWhiteSpace(title))
        : GetText(value);

    internal static int? GetYear(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var year))
        {
            return year;
        }

        var text = GetText(value);
        if (text is { Length: 4 } && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out year) &&
            year is > 0 and <= 9999)
        {
            return year;
        }

        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date.Year : null;
    }

    private static Uri? GetPublicUri(JsonElement value)
    {
        if (!Uri.TryCreate(GetText(value), UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Scheme == Uri.UriSchemeHttp && uri.IsDefaultPort)
        {
            uri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
        }

        return DeclarativeConnectorTransport.IsPublicHttpsUri(uri) ? uri : null;
    }

    private ConnectorArtwork? MapArtworkUrl(JsonElement item, ConnectorArtworkUrlMapping urls, bool requireFull = false) =>
        CreateArtworkReference(
            GetPublicUri(SelectArtworkValue(item, urls.Thumbnail, urls.ThumbnailMatch)),
            GetPublicUri(SelectArtworkValue(item, urls.Full, urls.FullMatch)),
            requireFull: requireFull,
            originalUri: GetPublicUri(SelectArtworkValue(item, urls.Original, urls.OriginalMatch)));

    private static JsonElement SelectArtworkValue(JsonElement item, string? pointer, ConnectorArrayMatch? match)
    {
        var value = Select(item, pointer);
        if (match == null)
        {
            return value;
        }

        return value.ValueKind == JsonValueKind.Array
            ? Select(value.EnumerateArray().FirstOrDefault(entry =>
                GetText(Select(entry, match.Pointer)) == match.EqualsValue), match.ValuePointer)
            : default;
    }

    private ConnectorArtwork? MapCover(JsonElement item, ConnectorCoverMapping cover)
    {
        if (cover.Values == null)
        {
            return CreateArtworkReference(Select(item, cover.ValuePointer), cover.Thumbnail, cover.Full, cover.Original);
        }

        var thumbnail = cover.Thumbnail;
        var full = cover.Full;
        var original = cover.Original;
        foreach (var (name, selector) in cover.Values)
        {
            var value = SelectArtworkValue(item, selector.Pointer, selector.FirstMatch);
            var key = GetArtworkKey(value);
            if (key == null)
            {
                return null;
            }

            var placeholder = "{" + name + "}";
            thumbnail = thumbnail.Replace(placeholder, key, StringComparison.Ordinal);
            full = full.Replace(placeholder, key, StringComparison.Ordinal);
            original = original?.Replace(placeholder, key, StringComparison.Ordinal);
        }

        return CreateArtworkReference(new Uri(thumbnail), new Uri(full),
            originalUri: original == null ? null : new Uri(original));
    }

    private static string? GetArtworkKey(JsonElement value)
    {
        var key = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) && number > 0 =>
                number.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String => value.GetString(),
            _ => null
        };
        return IsItemId(key) ? Uri.EscapeDataString(key!) : null;
    }

    private ConnectorArtwork? CreateArtworkReference(JsonElement value, string thumbnail, string full, string? original = null)
    {
        var key = GetArtworkKey(value);
        if (key == null)
        {
            return null;
        }

        return CreateArtworkReference(
            new Uri(thumbnail.Replace("{value}", key, StringComparison.Ordinal)),
            new Uri(full.Replace("{value}", key, StringComparison.Ordinal)),
            originalUri: original == null ? null : new Uri(original.Replace("{value}", key, StringComparison.Ordinal)));
    }

    private ConnectorArtwork? CreateArtworkReference(Uri? thumbnailUri, Uri? fullUri, bool requireFull = false,
        Uri? originalUri = null)
    {
        thumbnailUri = GetAllowedArtworkUri(thumbnailUri);
        fullUri = GetAllowedArtworkUri(fullUri) ?? (requireFull ? null : thumbnailUri);
        return fullUri == null ? null : new ConnectorArtwork("", fullUri.AbsoluteUri, (thumbnailUri ?? fullUri).AbsoluteUri,
            GetAllowedArtworkUri(originalUri)?.AbsoluteUri);
    }

    private async Task<ConnectorArtwork?> CacheArtworkPreviewAsync(ConnectorArtwork? artwork, CancellationToken token)
    {
        if (artwork == null)
        {
            return null;
        }

        try
        {
            var preview = await PreviewPosterAsync(new Uri(artwork.PreviewSourceUrl), token).ConfigureAwait(false);
            return artwork with { ThumbnailUrl = preview };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or
                                  NotSupportedException or FormatException)
        {
            // A failed thumbnail does not prevent searching or choosing the full-size cover.
            Logger.Debug(ex, "Preview unavailable for connector {ConnectorId}", Id);
            return artwork;
        }
    }

    private Uri? GetAllowedArtworkUri(Uri? uri) =>
        uri != null && _artworkOrigins.Any(origin => DeclarativeConnectorTransport.IsOnOrigin(uri, origin)) ? uri : null;

    private static string? GetItemId(JsonElement item, ConnectorResultMapping mapping)
    {
        var id = GetText(Select(item, mapping.Id));
        return mapping.IdPrefix is { } prefix && id?.StartsWith(prefix, StringComparison.Ordinal) == true
            ? id[prefix.Length..] : id;
    }

    internal static string? ReadOverview(JsonElement item, string? pointer, string? format = null)
    {
        var value = Select(item, pointer);
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("value", out var nested))
        {
            value = nested;
        }

        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (text == null || format != "html")
        {
            return text;
        }

        var withSeparators = Regex.Replace(text, @"</?(?:p|br|div|ul|ol|li|h[1-6]|blockquote)\b[^>]*>", " ",
            RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
        var plain = Regex.Replace(withSeparators, "<[^>]*>", "",
            RegexOptions.NonBacktracking);
        return Regex.Replace(System.Net.WebUtility.HtmlDecode(plain), @"\s+", " ",
            RegexOptions.NonBacktracking).Trim();
    }

    private static bool IsItemId(string? value) => value is { Length: > 0 and <= 200 } &&
        value is not ("." or "..") && value == value.Trim() &&
        !value.Any(c => char.IsControl(c) || c is '"' or '/' or '\\');

    private static string? GetText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null
    };

    internal static JsonElement Select(JsonElement value, string? pointer)
    {
        if (string.IsNullOrEmpty(pointer))
        {
            return default;
        }

        foreach (var encoded in pointer[1..].Split('/'))
        {
            var segment = encoded.Replace("~1", "/").Replace("~0", "~");
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(segment, out var child))
            {
                value = child;
            }
            else if (value.ValueKind == JsonValueKind.Array &&
                     int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                     index >= 0 && index < value.GetArrayLength())
            {
                value = value[index];
            }
            else
            {
                return default;
            }
        }

        return value;
    }
}
