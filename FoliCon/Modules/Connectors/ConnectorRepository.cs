#nullable enable

using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace FoliCon.Modules.Connectors;

internal sealed record ConnectorCatalogEntry(string Id, string DisplayName, string[] MediaKinds, string Version,
    string MinimumAppVersion, string PackageUrl, string Sha256, string? MaximumAppVersion = null)
{
    public bool IsCompatible(Version current) =>
        IsCompatible(current, MinimumAppVersion, MaximumAppVersion);

    internal static bool IsCompatible(Version current, string minimum, string? maximum) =>
        Normalize(current) >= Normalize(System.Version.Parse(minimum)) &&
        (maximum == null || Normalize(current) <= Normalize(System.Version.Parse(maximum)));

    internal static bool IsReleaseVersion(string? value) =>
        System.Version.TryParse(value, out var version) && version.Build >= 0 && version.Revision < 0 &&
        version.ToString() == value;

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
}

internal sealed record ConnectorPackage(DeclarativeConnectorDefinition Definition, byte[] Bytes);

internal sealed class ConnectorRepository
{
    private static readonly System.Text.Json.JsonSerializerOptions CatalogJson = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };

    private readonly Uri _catalogUri;
    private readonly Uri? _supplementalCatalogUri;
    private readonly DeclarativeConnectorTransport _transport;
    private readonly Version _appVersion;

    internal static ConnectorRepository ForCurrentApp() => new(
        new Uri($"{OverlayConstants.defaultBaseUrl}/connectors/catalog.json"),
        typeof(ConnectorRepository).Assembly.GetName().Version!,
        supplementalCatalogUri: new Uri($"{OverlayConstants.defaultBaseUrl}/connectors/catalog-5.4.1.json"));

    internal bool IsCompatible(ConnectorCatalogEntry entry) => entry.IsCompatible(_appVersion);

    public ConnectorRepository(Uri catalogUri, Version appVersion, DeclarativeConnectorTransport? transport = null,
        Uri? supplementalCatalogUri = null)
    {
        if (!DeclarativeConnectorTransport.IsPublicHttpsUri(catalogUri) || catalogUri.Query.Length != 0)
        {
            throw new ArgumentException("The connector catalog requires a public HTTPS URL.", nameof(catalogUri));
        }

        _catalogUri = catalogUri;
        if (supplementalCatalogUri != null && (!DeclarativeConnectorTransport.IsPublicHttpsUri(supplementalCatalogUri) ||
            supplementalCatalogUri.Query.Length != 0 || new Uri(supplementalCatalogUri, ".") != new Uri(catalogUri, ".")))
        {
            throw new ArgumentException("The supplemental catalog must be in the same HTTPS directory.", nameof(supplementalCatalogUri));
        }

        _supplementalCatalogUri = supplementalCatalogUri;
        _appVersion = appVersion;
        _transport = transport ?? new DeclarativeConnectorTransport();
    }

    public async Task<IReadOnlyList<ConnectorCatalogEntry>> FetchCatalogAsync(CancellationToken token = default)
    {
        var current = await ReadCatalogAsync(_catalogUri, token).ConfigureAwait(false);
        if (_supplementalCatalogUri == null)
        {
            return current;
        }

        try
        {
            var supplemental = await ReadCatalogAsync(_supplementalCatalogUri, token).ConfigureAwait(false);
            return current.Concat(supplemental).GroupBy(entry => entry.Id, StringComparer.Ordinal)
                .Select(versions => versions.OrderByDescending(IsCompatible)
                    .ThenByDescending(entry => Version.Parse(entry.Version)).First())
                .ToArray();
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return current;
        }
    }

    private async Task<IReadOnlyList<ConnectorCatalogEntry>> ReadCatalogAsync(Uri catalogUri, CancellationToken token)
    {
        var bytes = await _transport.GetJsonAsync(catalogUri, _catalogUri, token).ConfigureAwait(false);
        var catalog = JsonSerializer.Deserialize<Catalog>(bytes, CatalogJson);
        if (catalog is not { SchemaVersion: 1, Connectors.Length: <= 300 })
        {
            throw new InvalidDataException("Unsupported connector catalog or catalog size.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in catalog.Connectors)
        {
            ValidateEntry(entry);
            if (!ids.Add(entry.Id))
            {
                throw new InvalidDataException("The connector catalog contains duplicate IDs.");
            }
        }

        return catalog.Connectors;
    }

    public async Task<ConnectorPackage> DownloadAsync(ConnectorCatalogEntry entry, CancellationToken token = default)
    {
        var uri = ValidateEntry(entry);
        if (!IsCompatible(entry))
        {
            throw new InvalidDataException("This connector version does not support the current FoliCon version.");
        }

        var bytes = await _transport.GetDefinitionAsync(uri, _catalogUri, token).ConfigureAwait(false);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(entry.Sha256)))
        {
            throw new InvalidDataException("The connector download does not match the catalog digest.");
        }

        var definition = DeclarativeConnectorDefinition.Parse(bytes);
        if (definition.Id != entry.Id || definition.Version != entry.Version ||
            !entry.MediaKinds.ToHashSet(StringComparer.Ordinal).SetEquals(definition.MediaKinds.Select(mode => mode.Id)))
        {
            throw new InvalidDataException("The connector ID, version, or media kinds do not match the catalog.");
        }

        return new ConnectorPackage(definition, bytes);
    }

    private Uri ValidateEntry(ConnectorCatalogEntry? entry)
    {
        if (entry == null || !DeclarativeConnectorDefinition.IsConnectorId(entry.Id) ||
            string.IsNullOrWhiteSpace(entry.DisplayName) || entry.DisplayName.Length > 60 ||
            entry.DisplayName.Any(char.IsControl) || !ConnectorCatalogEntry.IsReleaseVersion(entry.Version) ||
            entry.MediaKinds is not { Length: > 0 and <= 8 } || !entry.MediaKinds.All(DeclarativeConnectorDefinition.IsMediaKind) ||
            entry.MediaKinds.Distinct(StringComparer.Ordinal).Count() != entry.MediaKinds.Length ||
            !ConnectorCatalogEntry.IsReleaseVersion(entry.MinimumAppVersion) ||
            (entry.MaximumAppVersion != null && (!ConnectorCatalogEntry.IsReleaseVersion(entry.MaximumAppVersion) ||
                System.Version.Parse(entry.MaximumAppVersion) < System.Version.Parse(entry.MinimumAppVersion))) ||
            entry.Sha256 is not { Length: 64 } || !entry.Sha256.All(char.IsAsciiHexDigit) ||
            string.IsNullOrWhiteSpace(entry.PackageUrl) || !Uri.TryCreate(_catalogUri, entry.PackageUrl, out var uri) ||
            !DeclarativeConnectorTransport.IsOnOrigin(uri, _catalogUri) || uri.Query.Length != 0)
        {
            throw new InvalidDataException("The connector catalog entry contains invalid metadata or a package URL outside the catalog origin.");
        }

        return uri;
    }

    private sealed record Catalog(int SchemaVersion, ConnectorCatalogEntry[] Connectors);
}
