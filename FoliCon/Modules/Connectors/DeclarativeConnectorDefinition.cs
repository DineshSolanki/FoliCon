#nullable enable

using System.Text.Json.Serialization;
using JsonSerializer = System.Text.Json.JsonSerializer;
using JsonException = System.Text.Json.JsonException;

namespace FoliCon.Modules.Connectors;

public sealed record ConnectorMode(string Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

internal sealed record ConnectorFindOption(string MediaType, string Kind, string DisplayName,
    bool IsDefault = false, string? SeriesKind = null, string[]? SkipTitleKinds = null, string? Description = null,
    Dictionary<string, ConnectorFindTranslation>? Translations = null)
{
    internal ConnectorFindTranslation Localize(CultureInfo culture)
    {
        string? name = null;
        string? description = null;
        for (var current = culture; Translations != null && current.Name.Length > 0; current = current.Parent)
        {
            var translation = Translations.FirstOrDefault(pair =>
                string.Equals(pair.Key, current.Name, StringComparison.OrdinalIgnoreCase)).Value;
            name ??= translation?.DisplayName;
            description ??= translation?.Description;
            if (name != null && description != null)
            {
                break;
            }
        }

        return new(name ?? DisplayName, description ?? Description);
    }
}

internal sealed record ConnectorFindTranslation(string? DisplayName = null, string? Description = null);

internal sealed partial record DeclarativeConnectorDefinition(
    int SchemaVersion, string Id, string Version, string DisplayName, ConnectorMode[] MediaKinds,
    string ApiOrigin, string[] ArtworkOrigins, ConnectorAuthentication Auth, ConnectorOperations Operations,
    ConnectorArtworkRedirect[]? ArtworkRedirects = null, ConnectorResponseStatus? ResponseStatus = null,
    Dictionary<string, ConnectorOperations>? OperationsByKind = null, ConnectorFindOption[]? FindOptions = null)
{
    internal const int MaxDefinitionBytes = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 20
    };

    public bool RequiresApiKey => Auth.Type == "apiKey";

    public ConnectorOperations ForKind(string kind) => OperationsByKind?.GetValueOrDefault(kind) ?? Operations;

    public ConnectorOperation? LookupForKind(string kind) => MediaKinds.Any(mode => mode.Id == kind)
        ? ForKind(kind).LookupById
        : null;

    public static DeclarativeConnectorDefinition Load(string filename)
    {
        using var file = File.OpenRead(filename);
        if (file.Length > MaxDefinitionBytes)
        {
            throw new InvalidDataException("The connector definition exceeds 64 KiB.");
        }

        return ValidateDefinition(JsonSerializer.Deserialize<DeclarativeConnectorDefinition>(file, JsonOptions));
    }

    internal static DeclarativeConnectorDefinition Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxDefinitionBytes)
        {
            throw new InvalidDataException("The connector definition exceeds 64 KiB.");
        }

        // Match the file loader for manifests saved with a UTF-8 byte-order mark.
        if (bytes.StartsWith(System.Text.Encoding.UTF8.Preamble))
        {
            bytes = bytes[System.Text.Encoding.UTF8.Preamble.Length..];
        }

        return ValidateDefinition(JsonSerializer.Deserialize<DeclarativeConnectorDefinition>(bytes, JsonOptions));
    }

    private static DeclarativeConnectorDefinition ValidateDefinition(DeclarativeConnectorDefinition? result)
    {
        var definition = result
            ?? throw new JsonException("The connector definition is empty.");
        definition.Validate();
        return definition;
    }

    private void Validate()
    {
        Require(SchemaVersion == 1 && IsConnectorId(Id),
            "Invalid connector schema version or reserved connector ID.");
        Require(System.Version.TryParse(Version, out var version) && version.Build >= 0 && version.Revision < 0,
            "Use a three-part connector version.");
        Require(IsLabel(DisplayName) && MediaKinds.Length is > 0 and <= 8,
            "A display name and at least one media kind are required.");
        Require(MediaKinds.All(mode => mode != null && IsMediaKind(mode.Id) && IsLabel(mode.DisplayName)) &&
            MediaKinds.Select(mode => mode.Id).Distinct().Count() == MediaKinds.Length,
            "Invalid or duplicate media kind.");
        Require(IsOrigin(ApiOrigin) && ArtworkOrigins.Length <= 8 && ArtworkOrigins.All(IsOrigin),
            "Use explicit public HTTPS origins.");
        Require(ArtworkRedirects == null || ArtworkRedirects.Length <= 8 &&
            ArtworkRedirects.All(rule => rule != null && rule.IsValid()), "Invalid artwork redirect rule.");
        Require(Auth.IsValid(), "Invalid API-key authentication declaration.");
        if (ResponseStatus is { } response)
        {
            var errors = (response.AuthenticationErrors ?? []).Concat(response.NotFound ?? [])
                .Concat(response.RateLimited ?? []).ToArray();
            Require(IsPointer(response.Pointer) && errors.Length <= 24 && !errors.Contains(response.Success) &&
                errors.Distinct().Count() == errors.Length, "Invalid response status mapping.");
        }
        ValidateOperation(Operations.Search, isSearch: true);
        ValidateOperation(Operations.LookupById, isSearch: false);
        foreach (var (kind, operations) in OperationsByKind ?? [])
        {
            Require(MediaKinds.Any(mode => mode.Id == kind) && operations != null,
                "Operation overrides require a declared media kind.");
            ValidateOperation(operations!.Search, isSearch: true);
            ValidateOperation(operations.LookupById, isSearch: false);
        }

        ValidateFindOptions();
    }

    private void ValidateFindOptions()
    {
        if (FindOptions == null)
        {
            return;
        }

        var kinds = MediaKinds.Select(mode => mode.Id).ToHashSet(StringComparer.Ordinal);
        Require(FindOptions.Length is > 0 and <= 8 && FindOptions.All(option => option != null &&
            IsMediaKind(option.MediaType) && (option.MediaType == MediaTypes.comic || kinds.Contains(option.MediaType)) &&
            kinds.Contains(option.Kind) && IsLabel(option.DisplayName)), "Invalid Find option.");
        Require(FindOptions.Select(option => option.Kind).Distinct(StringComparer.Ordinal).Count() == FindOptions.Length &&
            FindOptions.Where(option => option.IsDefault).GroupBy(option => option.MediaType).All(group => group.Count() == 1),
            "Find options must use distinct kinds and have at most one default per media type.");
        foreach (var option in FindOptions)
        {
            ValidateFindTranslations(option);
            if (option.SeriesKind is not { } seriesKind)
            {
                Require(option.SkipTitleKinds == null, "Title exclusions require a publisher and series Find option.");
                continue;
            }

            Require(seriesKind != option.Kind && kinds.Contains(seriesKind) &&
                ForKind(seriesKind).Search.Mapping.PublisherId != null &&
                ForKind(seriesKind).LookupById.Mapping.PublisherId != null,
                "Publisher and series Find options require a distinct series kind with publisher ID mappings.");
            Require(option.SkipTitleKinds == null || option.SkipTitleKinds.Length <= kinds.Count &&
                option.SkipTitleKinds.All(kind => kinds.Contains(kind) && ForKind(kind).Search.TitleParser != null) &&
                option.SkipTitleKinds.Distinct(StringComparer.Ordinal).Count() == option.SkipTitleKinds.Length,
                "Title exclusions must use distinct declared kinds with title patterns.");
        }
    }

    private static void ValidateFindTranslations(ConnectorFindOption option)
    {
        Require(IsFindDescription(option.Description),
            "Find option descriptions must contain up to 160 printable characters.");
        if (option.Translations is { } translations)
        {
            Require(translations.Count is > 0 and <= 32 &&
                translations.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == translations.Count &&
                translations.All(pair => IsLanguageTag(pair.Key) && pair.Value != null &&
                    (pair.Value.DisplayName != null || pair.Value.Description != null) &&
                    (pair.Value.DisplayName == null || IsLabel(pair.Value.DisplayName)) &&
                    IsFindDescription(pair.Value.Description)), "Invalid Find option translation.");
        }
    }

    private static bool IsFindDescription(string? value) => value == null ||
        value.Length <= 160 && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool IsLanguageTag(string value) => value.Length is >= 2 and <= 35 &&
        value.Split('-') is [var language, .. var subtags] &&
        language.Length is >= 2 and <= 8 && language.All(char.IsAsciiLetter) &&
        subtags.All(part => part.Length is >= 1 and <= 8 && part.All(char.IsAsciiLetterOrDigit));

    private void ValidateOperation(ConnectorOperation operation, bool isSearch)
    {
        var graphQl = operation.GraphQl;
        Require(operation.Method == (graphQl == null ? "GET" : "POST") && IsRelativeEndpointPath(operation.Path),
            "Use a relative HTTPS endpoint path.");
        var pathUsesId = operation.Path.Contains("{id}", StringComparison.Ordinal);
        Require(pathUsesId == (!isSearch && graphQl == null) &&
            !operation.Path.Replace("{id}", "", StringComparison.Ordinal).ContainsAnyBrace(),
            "GET lookup paths require an {id} placeholder.");
        if (graphQl != null)
        {
            var validInput = isSearch ? "title" : "id";
            Require(Auth.Type == "none" && operation.Query == null &&
                graphQl.Document.Length is > 0 and <= 4096 &&
                GraphQlDocumentPattern().IsMatch(graphQl.Document) &&
                graphQl.Variables.Count is >= 1 and <= 8 &&
                graphQl.Variables.Keys.All(IsGraphQlName) &&
                graphQl.Variables.Values.All(input => input == validInput || !isSearch && input == "integerId"),
                "GraphQL operations require an anonymous named FoliCon query and operation-specific variables.");
        }
        ValidateQuery(operation, isSearch);
        ValidatePagination(operation, isSearch);
        ValidateOperationSelectors(operation, isSearch);
        var mapping = operation.Mapping;
        ValidateResultSelectors(operation, isSearch);
        ValidatePrimaryMapping(mapping);
        ValidateAlternateArtwork(mapping, isSearch);
    }

    private static void ValidateOperationSelectors(ConnectorOperation operation, bool isSearch)
    {
        Require(isSearch ? IsPointer(operation.ItemsPointer) : operation.ItemsPointer == null,
            "Only search has an items selector.");
        Require(operation.TotalPointer == null || isSearch && IsPointer(operation.TotalPointer),
            "Invalid total count selector.");
        Require(operation.NextPagePointer == null || isSearch && operation.Pagination != null && IsPointer(operation.NextPagePointer),
            "Invalid next-page selector.");
        Require(operation.ResultPointer == null || !isSearch && IsPointer(operation.ResultPointer),
            "Only lookup supports a result object selector.");
    }

    private static void ValidateResultSelectors(ConnectorOperation operation, bool isSearch)
    {
        var mapping = operation.Mapping;
        Require(mapping.Trailer == null || !isSearch && IsPointer(mapping.Trailer.Id) && IsPointer(mapping.Trailer.Site),
            "Only lookup operations may map a trailer ID and site.");
        Require(!operation.MatchTitleYear || isSearch && mapping.Year != null,
            "Year matching requires a search result year selector.");
        Require(isSearch || operation.TitlePatterns == null, "Only search operations may declare title patterns.");
        if (isSearch)
        {
            operation.TitleParser = GetTitleParser(operation);
        }
    }

    private void ValidateQuery(ConnectorOperation operation, bool isSearch)
    {
        Require(operation.Query == null || operation.Query.Count <= 12 &&
            operation.Query.All(pair => IsBindingName(pair.Key)) &&
            operation.Query.Values.All(binding => binding != null &&
                (binding.Literal is { Length: <= 200 } && binding.Input == null && binding.Prefix == null ||
                 isSearch && binding.Literal == null && binding.Input == "title" &&
                 (binding.Prefix == null || binding.Prefix.Length <= 64 && !binding.Prefix.Any(char.IsControl)))),
            "Invalid query binding.");
        Require(operation.RequestsPerHour is null or (>= 1 and <= 3600), "Invalid connector request quota.");
        Require(Auth.Placement != "query" ||
            operation.Query?.Keys.Any(key => key.Equals(Auth.Name, StringComparison.OrdinalIgnoreCase)) != true,
            "API keys are injected by FoliCon and must not also appear in query bindings.");
        Require(!isSearch || operation.GraphQl != null || operation.Query?.Values.Any(binding => binding.Input == "title") == true,
            "GET search requires a title query binding.");
    }

    private void ValidatePagination(ConnectorOperation operation, bool isSearch)
    {
        if (operation.Pagination is { } paging)
        {
            var graphQl = operation.GraphQl;
            var fields = new[] { paging.PositionParameter, paging.PageSizeParameter };
            Require(isSearch && (paging.PageParameter == null) != (paging.OffsetParameter == null) &&
                paging.PageSize is >= 1 and <= 50 && fields.All(IsQueryName) &&
                fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() == fields.Length &&
                fields.All(field =>
                    (Auth.Placement != "query" || !field.Equals(Auth.Name, StringComparison.OrdinalIgnoreCase)) &&
                    operation.Query?.Keys.Contains(field, StringComparer.OrdinalIgnoreCase) != true &&
                    (graphQl == null || IsGraphQlName(field) && !graphQl.Variables.ContainsKey(field))),
                "Search pagination requires distinct, unused query parameters and a page size from 1 to 50.");
        }
    }

    private static ConnectorTitleParser? GetTitleParser(ConnectorOperation operation)
    {
        if (operation.TitlePatterns != null)
        {
            return ConnectorTitleParser.Create(operation.TitlePatterns);
        }

        if (operation.MatchTitleYear)
        {
            return ConnectorTitleParser.LegacyVolumeYear;
        }

        return operation.Mapping.SeriesTitle != null && operation.Mapping.IssueNumber != null
            ? ConnectorTitleParser.LegacyNumberedIssue
            : null;
    }

    private static bool IsOptionalPointer(string? value) => value == null || IsPointer(value);

    private void ValidatePrimaryMapping(ConnectorResultMapping mapping)
    {
        Require(IsPointer(mapping.Id) && IsPointer(mapping.Title) &&
            (mapping.TitleFallbacks == null || mapping.TitleFallbacks.Length is >= 1 and <= 4 &&
                mapping.TitleFallbacks.All(IsPointer)) &&
            (mapping.IdPrefix == null || mapping.IdPrefix.Length <= 64 && !mapping.IdPrefix.Any(char.IsControl)) &&
            IsOptionalPointer(mapping.Year) &&
            IsOptionalPointer(mapping.Overview) &&
            IsOptionalPointer(mapping.SeriesTitle) &&
            IsOptionalPointer(mapping.IssueNumber) &&
            IsOptionalPointer(mapping.Publisher) &&
            IsOptionalPointer(mapping.PublisherId) &&
            IsOptionalPointer(mapping.IssueCount) &&
            IsOptionalPointer(mapping.SourceUrl) &&
            mapping.OverviewFormat is null or "html" &&
            IsPrimaryArtworkMappingValid(mapping),
            "Invalid result mapping.");
        if (mapping.Poster is { } poster)
        {
            if (poster.Values is { } values)
            {
                Require(poster.ValuePointer == null && values.Count is >= 1 and <= 4 &&
                    values.All(pair => IsQueryName(pair.Key) && IsValueSelector(pair.Value)),
                    "Invalid named cover selectors.");
                ValidateTemplates(poster.Thumbnail, poster.Full, values.Keys, poster.Original);
            }
            else
            {
                Require(IsPointer(poster.ValuePointer), "Invalid cover selector.");
                ValidateTemplates(poster.Thumbnail, poster.Full, original: poster.Original);
            }
        }
    }

    private bool IsPrimaryArtworkMappingValid(ConnectorResultMapping mapping) =>
        mapping.PosterUrl is not { } urls || mapping.Poster == null && ArtworkOrigins.Length > 0 &&
        IsArtworkUrlMappingValid(urls);

    private static bool IsArtworkUrlMappingValid(ConnectorArtworkUrlMapping urls) =>
        IsPointer(urls.Full) && IsOptionalPointer(urls.Thumbnail) && IsOptionalPointer(urls.Original) &&
        IsOptionalArrayMatch(urls.FullMatch) &&
        (urls.ThumbnailMatch == null || urls.Thumbnail != null && IsOptionalArrayMatch(urls.ThumbnailMatch)) &&
        (urls.OriginalMatch == null || urls.Original != null && IsOptionalArrayMatch(urls.OriginalMatch));

    private void ValidateAlternateArtwork(ConnectorResultMapping mapping, bool isSearch)
    {
        if (mapping.AlternateArtwork is { } artwork)
        {
            Require(!isSearch && IsPointer(artwork.ItemsPointer), "Invalid alternate artwork selector.");
            if (artwork.Source is { } source)
            {
                Require(artwork.Url != null, "External artwork galleries require URL selectors.");
                ValidateArtworkSource(source);
            }

            if (artwork.Related is { } related)
            {
                Require(artwork.Source != null && IsPointer(related.ItemsPointer) && IsPointer(related.IdPointer),
                    "Related artwork requires an external gallery and selectors for related item IDs.");
                ValidateArtworkSource(related.Source);
            }

            if (artwork.Url is { } urls)
            {
                Require(artwork.Thumbnail == null && artwork.Full == null && ArtworkOrigins.Length > 0 &&
                    IsArtworkUrlMappingValid(urls),
                    "Invalid alternate artwork URL selectors.");
            }
            else
            {
                Require(artwork.Thumbnail != null && artwork.Full != null, "Missing alternate artwork templates.");
                ValidateTemplates(artwork.Thumbnail!, artwork.Full!);
            }
        }
    }

    private void ValidateArtworkSource(ConnectorArtworkSource source)
    {
        const string itemId = "{id}";
        var marker = source.Path.IndexOf(itemId, StringComparison.Ordinal);
        Require(ArtworkOrigins.Contains(source.Origin, StringComparer.OrdinalIgnoreCase) &&
            IsRelativeEndpointPath(source.Path) && marker >= 0 &&
            marker == source.Path.LastIndexOf(itemId, StringComparison.Ordinal) &&
            source.Path.Split('/').Contains(itemId, StringComparer.Ordinal) &&
            !source.Path.Replace(itemId, "", StringComparison.Ordinal).ContainsAnyBrace(),
            "Artwork galleries require a declared artwork origin and a relative path with an {id} segment.");
    }

    private static bool IsRelativeEndpointPath(string path) =>
        path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal) &&
        !path.Any(char.IsControl) && !path.Contains('\\') && !path.Contains('?') && !path.Contains('#') &&
        !path.Contains('%') && !path.Split('/').Any(segment => segment is "." or "..");

    private static bool IsValueSelector(ConnectorValueSelector? selector) => selector != null && IsPointer(selector.Pointer) &&
        IsOptionalArrayMatch(selector.FirstMatch);

    private static bool IsOptionalArrayMatch(ConnectorArrayMatch? match) =>
        match == null || IsPointer(match.Pointer) && IsPointer(match.ValuePointer) && match.EqualsValue.Length is > 0 and <= 100;

    private void ValidateTemplates(string thumbnail, string full, IEnumerable<string>? names = null, string? original = null)
    {
        var fields = (names ?? ["value"]).ToArray();
        Require(IsArtworkTemplate(thumbnail, fields) && IsArtworkTemplate(full, fields) &&
            (original == null || IsArtworkTemplate(original, fields)),
            "Artwork URLs must use a declared origin and bind each named value in the path.");
    }

    private bool IsArtworkTemplate(string template, string[] fields)
    {
        if (template.Any(char.IsControl) || template.Contains('\\'))
        {
            return false;
        }

        var expanded = template;
        foreach (var field in fields)
        {
            var placeholder = "{" + field + "}";
            var marker = expanded.IndexOf(placeholder, StringComparison.Ordinal);
            if (marker < 0 || marker != expanded.LastIndexOf(placeholder, StringComparison.Ordinal))
            {
                return false;
            }

            expanded = expanded.Replace(placeholder, "folicon-artwork-" + field, StringComparison.Ordinal);
        }

        return !expanded.ContainsAnyBrace() && Uri.TryCreate(expanded, UriKind.Absolute, out var uri) &&
            fields.All(field => uri.AbsolutePath.Contains("folicon-artwork-" + field, StringComparison.Ordinal)) &&
            ArtworkOrigins.Any(origin => DeclarativeConnectorTransport.IsOnOrigin(uri, new Uri(origin)));
    }

    [GeneratedRegex(@"\A\s*query\s+FoliCon\s*[(\{]")]
    private static partial Regex GraphQlDocumentPattern();

    [GeneratedRegex(@"\A(?:[^~\p{Cc}]|~[01])+\z")]
    private static partial Regex PointerPattern();

    [GeneratedRegex(@"\A[a-z0-9]+(?:-[a-z0-9]+)*\z")]
    private static partial Regex SlugPattern();

    private static bool IsOrigin(string? origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
        DeclarativeConnectorTransport.IsPublicHttpsUri(uri) && uri.AbsolutePath == "/" && uri.Query.Length == 0;

    private static bool IsPointer(string? value) => value is { Length: > 0 and <= 200 } && value[0] == '/' &&
        PointerPattern().IsMatch(value);

    private static bool IsSlug(string? value) => value is { Length: > 0 and <= 64 } &&
        SlugPattern().IsMatch(value);

    internal static bool IsConnectorId(string? value) =>
        IsSlug(value) && value is not ("tmdb" or "igdb" or "deviantart" or "professional") &&
        value is not ("con" or "prn" or "aux" or "nul" or "com1" or "com2" or "com3" or "com4" or "com5" or
            "com6" or "com7" or "com8" or "com9" or "lpt1" or "lpt2" or "lpt3" or "lpt4" or "lpt5" or
            "lpt6" or "lpt7" or "lpt8" or "lpt9");

    internal static bool IsMediaKind(string? value) =>
        IsSlug(value) && value is not ("game" or "movie" or "tv" or "auto" or "collection" or "professional");

    private static bool IsQueryName(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static bool IsBindingName(string name)
    {
        var key = name.EndsWith("[]", StringComparison.Ordinal) ? name[..^2] : name;
        return IsSlug(key) || IsQueryName(key);
    }

    private static bool IsGraphQlName(string? name) => IsQueryName(name) && !char.IsAsciiDigit(name![0]);

    private static bool IsLabel(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 60 && !value.Any(char.IsControl);

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }
}

internal sealed record ConnectorAuthentication(string Type, string? Placement = null, string? Name = null,
    string? ValuePrefix = null, string? PortalUrl = null)
{
    public bool IsValid()
    {
        if (Type == "none")
        {
            return Placement == null && Name == null && ValuePrefix == null && PortalUrl == null;
        }

        if (Type != "apiKey" || Name is not { Length: > 0 and <= 64 } ||
            !Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            PortalUrl != null && (!Uri.TryCreate(PortalUrl, UriKind.Absolute, out var portal) ||
                                  !DeclarativeConnectorTransport.IsPublicHttpsUri(portal)))
        {
            return false;
        }

        return Placement switch
        {
            "query" => ValuePrefix == null,
            "header" => IsCredentialHeader(Name) &&
                (ValuePrefix == null || ValuePrefix is { Length: > 1 and <= 24 } &&
                 ValuePrefix.EndsWith(' ') && ValuePrefix[..^1].All(char.IsAsciiLetterOrDigit)),
            _ => false
        };
    }

    private static bool IsCredentialHeader(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower is not ("host" or "cookie" or "set-cookie" or "authorization-info" or "origin" or "referer" or
            "range" or "connection" or "upgrade" or "expect" or "te" or "trailer" or "user-agent" or
            "transfer-encoding" or "forwarded" or "keep-alive" or "via" or "accept" or "accept-encoding") &&
            !lower.StartsWith("content-", StringComparison.Ordinal) &&
            !lower.StartsWith("proxy-", StringComparison.Ordinal) &&
            !lower.StartsWith("sec-", StringComparison.Ordinal) &&
            !lower.StartsWith("x-forwarded-", StringComparison.Ordinal);
    }
}

internal sealed record ConnectorResponseStatus(string Pointer, int Success, int[]? AuthenticationErrors = null,
    int[]? NotFound = null, int[]? RateLimited = null);
internal sealed record ConnectorOperations(ConnectorOperation Search, ConnectorOperation LookupById);
internal sealed record ConnectorPagination(string PageSizeParameter, int PageSize,
    string? PageParameter = null, string? OffsetParameter = null)
{
    internal string PositionParameter => PageParameter ?? OffsetParameter!;
    internal long Position(int page) => PageParameter != null ? page : (long)(page - 1) * PageSize;
}
internal sealed record ConnectorOperation(string Method, string Path, ConnectorResultMapping Mapping,
    Dictionary<string, ConnectorQueryBinding>? Query = null, string? ItemsPointer = null, string? TotalPointer = null,
    string? ResultPointer = null, int? RequestsPerHour = null, bool MatchTitleYear = false, string[]? TitlePatterns = null,
    ConnectorPagination? Pagination = null, ConnectorGraphQl? GraphQl = null, string? NextPagePointer = null)
{
    internal ConnectorTitleParser? TitleParser { get; set; }
}
internal sealed record ConnectorQueryBinding(string? Input = null, string? Literal = null, string? Prefix = null);
internal sealed record ConnectorGraphQl(string Document, Dictionary<string, string> Variables);
internal sealed record ConnectorResultMapping(string Id, string Title, string? IdPrefix = null, string? Year = null,
    string? Overview = null, ConnectorCoverMapping? Poster = null, ConnectorArtworkMapping? AlternateArtwork = null,
    ConnectorArtworkUrlMapping? PosterUrl = null, string? SeriesTitle = null, string? IssueNumber = null,
    string? SourceUrl = null, string? OverviewFormat = null, string? Publisher = null, string? IssueCount = null,
    string? PublisherId = null, string[]? TitleFallbacks = null, ConnectorTrailerMapping? Trailer = null);
internal sealed record ConnectorTrailerMapping(string Id, string Site);
internal sealed record ConnectorArtworkUrlMapping(string Full, string? Thumbnail = null, string? Original = null,
    ConnectorArrayMatch? FullMatch = null, ConnectorArrayMatch? ThumbnailMatch = null, ConnectorArrayMatch? OriginalMatch = null);
internal sealed record ConnectorCoverMapping(string Thumbnail, string Full, string? ValuePointer = null,
    Dictionary<string, ConnectorValueSelector>? Values = null, string? Original = null);
internal sealed record ConnectorValueSelector(string Pointer, ConnectorArrayMatch? FirstMatch = null);
internal sealed record ConnectorArrayMatch(string Pointer, string EqualsValue, string ValuePointer);
internal sealed record ConnectorArtworkMapping(string ItemsPointer, string? Thumbnail = null, string? Full = null,
    ConnectorArtworkUrlMapping? Url = null, ConnectorArtworkSource? Source = null, ConnectorRelatedArtwork? Related = null);
internal sealed record ConnectorArtworkSource(string Origin, string Path);
internal sealed record ConnectorRelatedArtwork(string ItemsPointer, string IdPointer, ConnectorArtworkSource Source);

internal sealed record ConnectorArtworkRedirect(string Host, string? Path = null, string? PathPrefix = null)
{
    private const string Digits = "{digits}";
    private const string NumericPathSegment = "/{digits}/";

    public bool IsValid()
    {
        if (Host.Length is 0 or > 253 || (Path == null) == (PathPrefix == null))
        {
            return false;
        }

        var marker = Host.IndexOf(Digits, StringComparison.Ordinal);
        if (marker >= 0 && (marker != Host.LastIndexOf(Digits, StringComparison.Ordinal) ||
                            !Host[(marker + Digits.Length)..].StartsWith('.')))
        {
            return false;
        }

        var sampleHost = Host.Replace(Digits, "1", StringComparison.Ordinal);
        var path = Path ?? PathPrefix!;
        if (PathPrefix?.StartsWith(NumericPathSegment, StringComparison.Ordinal) == true)
        {
            if (path.Length == NumericPathSegment.Length)
            {
                return false;
            }

            path = "/1" + path[(NumericPathSegment.Length - 1)..];
        }

        return sampleHost.Contains('.') && Uri.CheckHostName(sampleHost) == UriHostNameType.Dns &&
            sampleHost.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') &&
            IsValidPath(path, PathPrefix != null);
    }

    private static bool IsValidPath(string path, bool isPrefix) => path.Length > 1 && path.StartsWith('/') &&
        path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '_') &&
        !path.Split('/').Any(segment => segment is "." or "..") &&
        (!isPrefix || path.EndsWith('/'));

    public bool Matches(Uri uri)
    {
        var marker = Host.IndexOf(Digits, StringComparison.Ordinal);
        var host = uri.IdnHost;
        if (marker < 0)
        {
            if (!host.Equals(Host, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        else
        {
            var prefix = Host[..marker];
            var suffix = Host[(marker + Digits.Length)..];
            if (host.Length <= prefix.Length + suffix.Length ||
                !host.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                !host[prefix.Length..^suffix.Length].All(char.IsAsciiDigit))
            {
                return false;
            }
        }

        var path = uri.AbsolutePath;
        if (Path != null)
        {
            return path.Equals(Path, StringComparison.Ordinal);
        }

        if (PathPrefix!.StartsWith(NumericPathSegment, StringComparison.Ordinal))
        {
            var end = path.IndexOf('/', 1);
            return end > 1 && path.AsSpan(1, end - 1).IndexOfAnyExceptInRange('0', '9') < 0 &&
                path.AsSpan(end).StartsWith(PathPrefix.AsSpan(NumericPathSegment.Length - 1), StringComparison.Ordinal);
        }

        return path.StartsWith(PathPrefix, StringComparison.Ordinal);
    }
}

internal static class ConnectorTemplateExtensions
{
    public static bool ContainsAnyBrace(this string value) => value.Contains('{') || value.Contains('}');
}
