#nullable enable

using System.Text.Json;
using JsonException = System.Text.Json.JsonException;

namespace FoliCon.Modules.Connectors;

internal sealed class DeclarativeMediaConnector(DeclarativeConnectorDefinition definition,
    DeclarativeConnectorTransport? transport = null, Func<string?>? getApiKey = null) : IMediaConnector
{
    private const int MaxResults = 8;
    private const int MaxAlternateCovers = 6;
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly DeclarativeConnectorTransport _transport = transport ?? new();
    private readonly Func<string?> _readApiKey = getApiKey ?? (() => definition.RequiresApiKey
        ? Services.Settings.ReadConnectorKey(ConnectorCredentialScope.From(definition.Id, definition.ApiOrigin, definition.Auth))
        : null);
    private readonly Uri _apiOrigin = new(definition.ApiOrigin);
    private readonly Uri[] _artworkOrigins = definition.ArtworkOrigins.Select(origin => new Uri(origin)).ToArray();
    private readonly IReadOnlyList<ConnectorArtworkRedirect> _artworkRedirects = definition.ArtworkRedirects ?? [];
    private readonly SemaphoreSlim _apiGate = new(1);
    private long _lastApiRequest;
    private readonly Dictionary<Uri, CachedResponse> _responseCache = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _requestsByOperation = new();
    private string? _activeApiKey;
    private sealed record CachedResponse(JsonElement Document, DateTimeOffset ExpiresAt);

    public string Id => definition.Id;
    public string Name => definition.DisplayName;
    public bool HasCredentials => !definition.RequiresApiKey || !string.IsNullOrWhiteSpace(_readApiKey());
    public ConnectorCredentialOption? CredentialOption => definition.RequiresApiKey
        ? new(ConnectorCredentialScope.From(Id, definition.ApiOrigin, definition.Auth), Name, definition.Auth.PortalUrl)
        : null;
    public IReadOnlyList<ConnectorMode> Modes => definition.MediaKinds;

    public Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title) =>
        SearchAsync(mode, title, CancellationToken.None);

    public async Task<ConnectorSearchResult> SearchAsync(string mode, ParsedTitle title, CancellationToken token)
    {
        var operation = definition.Operations.Search;
        try
        {
            var root = await FetchJsonAsync(operation, BuildUri(operation, title.Title, null), token).ConfigureAwait(false);
            var items = Select(root, operation.ItemsPointer);
            if (items.ValueKind != JsonValueKind.Array)
            {
                return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Failed);
            }

            var results = await Task.WhenAll(items.EnumerateArray().Take(MaxResults)
                .Select(item => MapAsync(item, operation.Mapping, mode, token))).ConfigureAwait(false);
            var total = Select(root, operation.TotalPointer);
            return ConnectorSearchResult.FromItems(results.OfType<ConnectorMedia>().ToArray(),
                total.ValueKind == JsonValueKind.Number && total.TryGetInt32(out var count) ? count : null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            Logger.Warn("Invalid search response from connector {ConnectorId} ({Error})", Id, ex.GetType().Name);
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Failed);
        }
    }

    public Task<ConnectorSearchResult> LookupAsync(MediaReference reference) =>
        LookupAsync(reference, CancellationToken.None);

    public async Task<ConnectorSearchResult> LookupAsync(MediaReference reference, CancellationToken token)
    {
        if (!Modes.Any(mode => mode.Id == reference.Kind) || !IsItemId(reference.ItemId))
        {
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty);
        }

        try
        {
            var root = await GetLookupAsync(reference, token).ConfigureAwait(false);
            var result = await MapAsync(root, definition.Operations.LookupById.Mapping, reference.Kind,
                token).ConfigureAwait(false);
            return result?.Reference == reference
                ? ConnectorSearchResult.FromItems([result])
                : ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Empty);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            Logger.Warn("Invalid lookup response from connector {ConnectorId}", Id);
            return ConnectorSearchResult.WithoutItems(ConnectorSearchStatus.Failed);
        }
    }

    public Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item) =>
        GetArtworkAsync(item, CancellationToken.None);

    public async Task<IReadOnlyList<ConnectorArtwork>> GetArtworkAsync(ConnectorMedia item, CancellationToken token)
    {
        var mapping = definition.Operations.LookupById.Mapping.AlternateArtwork;
        if (mapping == null || !IsItemId(item.Reference.ItemId))
        {
            return item.Poster == null ? [] : [item.Poster];
        }

        var root = await GetLookupAsync(item.Reference, token).ConfigureAwait(false);
        var values = Select(root, mapping.ItemsPointer);
        if (values.ValueKind != JsonValueKind.Array)
        {
            return item.Poster == null ? [] : [item.Poster];
        }

        var covers = await Task.WhenAll(values.EnumerateArray().Take(MaxAlternateCovers)
            .Select(value => MapArtworkAsync(value, mapping.Thumbnail, mapping.Full, token))).ConfigureAwait(false);
        var artwork = covers.OfType<ConnectorArtwork>().ToArray();
        return artwork.Length == 0 && item.Poster != null ? [item.Poster] : artwork;
    }

    public async Task<string?> GetOverviewAsync(MediaReference reference, CancellationToken token)
    {
        var mapping = definition.Operations.LookupById.Mapping;
        if (mapping.Overview == null || !IsItemId(reference.ItemId))
        {
            return null;
        }

        var root = await GetLookupAsync(reference, token).ConfigureAwait(false);
        return GetItemId(root, mapping) == reference.ItemId ? ReadOverview(root, mapping.Overview, mapping.OverviewFormat) : null;
    }

    public Task<List<MediaVideo>> GetVideosAsync(MediaReference reference) => Task.FromResult<List<MediaVideo>>([]);

    public Task DownloadPosterAsync(Uri uri, string destination, CancellationToken token) =>
        _transport.DownloadImageAsync(uri, GetArtworkOrigin(uri), destination, _artworkRedirects, token);

    public Task<string> PreviewPosterAsync(Uri uri, CancellationToken token) =>
        _transport.CachePreviewAsync(uri, GetArtworkOrigin(uri), _artworkRedirects, token);

    private Uri GetArtworkOrigin(Uri uri) =>
        _artworkOrigins.FirstOrDefault(origin => DeclarativeConnectorTransport.IsOnOrigin(uri, origin))
        ?? throw new InvalidDataException("The artwork URL left its declared HTTPS origin.");

    private async Task<JsonElement> GetLookupAsync(MediaReference reference, CancellationToken token)
    {
        var lookup = definition.Operations.LookupById;
        var root = await FetchJsonAsync(lookup, BuildUri(lookup, null, reference.ItemId), token).ConfigureAwait(false);
        return lookup.ResultPointer == null ? root : Select(root, lookup.ResultPointer);
    }
    private async Task<JsonElement> FetchJsonAsync(ConnectorOperation operation, Uri uri, CancellationToken token)
    {
        await _apiGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var key = definition.RequiresApiKey ? _readApiKey() : null;
            if (definition.RequiresApiKey && string.IsNullOrWhiteSpace(key))
            {
                throw new HttpRequestException("A connector API key is required.", null, System.Net.HttpStatusCode.Unauthorized);
            }

            if (!string.Equals(_activeApiKey, key, StringComparison.Ordinal))
            {
                _activeApiKey = key;
                _responseCache.Clear();
            }

            if (_responseCache.TryGetValue(uri, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return cached.Document;
            }

            if (_lastApiRequest != 0)
            {
                var wait = TimeSpan.FromSeconds(1) - System.Diagnostics.Stopwatch.GetElapsedTime(_lastApiRequest);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, token).ConfigureAwait(false);
                }
            }

            TrackRequest(operation);
            _lastApiRequest = System.Diagnostics.Stopwatch.GetTimestamp();
            var bytes = key == null
                ? await _transport.GetJsonAsync(uri, _apiOrigin, token).ConfigureAwait(false)
                : await _transport.GetAuthenticatedJsonAsync(uri, _apiOrigin, definition.Auth, key, token).ConfigureAwait(false);

            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            if (definition.ResponseStatus is { } status)
            {
                ValidateResponseStatus(document.RootElement, status);
            }
            var root = document.RootElement.Clone();
            if (_responseCache.Count >= 32)
            {
                _responseCache.Clear();
            }

            _responseCache[uri] = new CachedResponse(root, DateTimeOffset.UtcNow.AddMinutes(5));
            return root;
        }
        finally
        {
            _apiGate.Release();
        }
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

        var errorStatus = mapping.AuthenticationErrors?.Contains(status) == true ? System.Net.HttpStatusCode.Unauthorized
            : mapping.NotFound?.Contains(status) == true ? System.Net.HttpStatusCode.NotFound
            : mapping.RateLimited?.Contains(status) == true ? System.Net.HttpStatusCode.TooManyRequests
            : System.Net.HttpStatusCode.BadGateway;
        throw new HttpRequestException("The connector provider returned an API error.", null, errorStatus);
    }
    private Uri BuildUri(ConnectorOperation operation, string? title, string? itemId)
    {
        var path = itemId == null ? operation.Path
            : operation.Path.Replace("{id}", Uri.EscapeDataString(itemId), StringComparison.Ordinal);
        var uri = new UriBuilder(new Uri(_apiOrigin, path));
        if (operation.Query is { Count: > 0 } query)
        {
            uri.Query = string.Join("&", query.Select(pair =>
                $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value.Literal ?? title ?? "")}"));
        }

        return uri.Uri;
    }

    private async Task<ConnectorMedia?> MapAsync(JsonElement item, ConnectorResultMapping mapping, string mode,
        CancellationToken token)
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

        var poster = mapping.Poster is { } cover
            ? await MapArtworkAsync(Select(item, cover.ValuePointer), cover.Thumbnail, cover.Full, token).ConfigureAwait(false)
            : mapping.PosterUrl is { } urls
                ? await MapArtworkUrlsAsync(GetPublicUri(Select(item, urls.Thumbnail)),
                    GetPublicUri(Select(item, urls.Full)), token).ConfigureAwait(false)
                : null;
        return new ConnectorMedia(new MediaReference(Id, mode, id!), title, year, null, overview ?? "", poster,
            SourceUrl: source?.AbsoluteUri, SourceName: source == null ? null : Name);
    }

    internal static string? GetResultTitle(JsonElement item, ConnectorResultMapping mapping)
    {
        var title = GetText(Select(item, mapping.Title));
        var series = GetText(Select(item, mapping.SeriesTitle));
        var issue = GetText(Select(item, mapping.IssueNumber));
        if (string.IsNullOrWhiteSpace(series))
        {
            return title;
        }

        var heading = string.IsNullOrWhiteSpace(issue) ? series : $"{series} #{issue}";
        return string.IsNullOrWhiteSpace(title) || title == series ? heading : $"{heading} · {title}";
    }

    internal static int? GetYear(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var year))
        {
            return year;
        }

        return DateOnly.TryParseExact(GetText(value), "yyyy-MM-dd", CultureInfo.InvariantCulture,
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
    private async Task<ConnectorArtwork?> MapArtworkAsync(JsonElement value, string thumbnail, string full,
        CancellationToken token)
    {
        var key = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) && number > 0 =>
                number.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String => value.GetString(),
            _ => null
        };
        if (!IsItemId(key))
        {
            return null;
        }

        var encodedKey = Uri.EscapeDataString(key!);
        var thumbnailUri = new Uri(thumbnail.Replace("{value}", encodedKey, StringComparison.Ordinal));
        var fullUri = new Uri(full.Replace("{value}", encodedKey, StringComparison.Ordinal));
        return await MapArtworkUrlsAsync(thumbnailUri, fullUri, token).ConfigureAwait(false);
    }

    private async Task<ConnectorArtwork?> MapArtworkUrlsAsync(Uri? thumbnailUri, Uri? fullUri, CancellationToken token)
    {
        thumbnailUri = GetAllowedArtworkUri(thumbnailUri);
        fullUri = GetAllowedArtworkUri(fullUri) ?? thumbnailUri;
        if (fullUri == null)
        {
            return null;
        }

        thumbnailUri ??= fullUri;
        try
        {
            var preview = await _transport.CachePreviewAsync(thumbnailUri, GetArtworkOrigin(thumbnailUri), _artworkRedirects, token)
                .ConfigureAwait(false);
            return new ConnectorArtwork(preview, fullUri.AbsoluteUri);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or
                                  NotSupportedException or FormatException)
        {
            // A failed thumbnail does not prevent searching or choosing the full-size cover.
            Logger.Debug("Preview unavailable for connector {ConnectorId}: {Reason}", Id, ex.Message);
            return new ConnectorArtwork("", fullUri.AbsoluteUri);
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

        var withSeparators = System.Text.RegularExpressions.Regex.Replace(text, @"</?(?:p|br|div|ul|ol|li|h[1-6]|blockquote)\b[^>]*>", " ",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        var plain = System.Text.RegularExpressions.Regex.Replace(withSeparators, "<[^>]*>", "",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        return System.Text.RegularExpressions.Regex.Replace(System.Net.WebUtility.HtmlDecode(plain), @"\s+", " ",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking).Trim();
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
