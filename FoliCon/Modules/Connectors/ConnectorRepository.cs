#nullable enable

using System.Security.Cryptography;
using System.Text.Json.Serialization;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace FoliCon.Modules.Connectors;

internal sealed record ConnectorCatalogEntry(string Id, string DisplayName, string[] MediaKinds, string Version,
    string MinimumAppVersion, string PackageUrl, string Sha256, string? MaximumAppVersion = null,
    string? Author = null, string? Description = null)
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
    private static readonly JsonSerializerOptions CatalogJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };

    private readonly Uri _catalogUri;
    private readonly DeclarativeConnectorTransport _transport;
    private readonly Version _appVersion;
    private string? ExternalPackagePath { get; init; }
    internal string? SourceRepository { get; private init; }

    internal static ConnectorRepository ForCurrentApp() => new(
        new Uri($"{OverlayConstants.defaultBaseUrl}/connectors/catalog.json"),
        typeof(ConnectorRepository).Assembly.GetName().Version!);

    internal bool IsCompatible(ConnectorCatalogEntry entry) => entry.IsCompatible(_appVersion);

    internal ConnectorRepository ForGitHubRepository(string repository) =>
        ForGitHubRepository(repository, _appVersion, _transport);

    internal static ConnectorRepository ForGitHubRepository(string repository, Version appVersion,
        DeclarativeConnectorTransport transport)
    {
        if (!Protocol.DeepLinkDispatcher.IsConnectorRepository(repository))
        {
            throw new ArgumentException("Expected a GitHub repository in owner/repo format.", nameof(repository));
        }

        var root = StoreRepositories.Root(repository);
        return new ConnectorRepository(new Uri(root, "connectors/catalog.json"), appVersion, transport)
        {
            SourceRepository = repository,
            ExternalPackagePath = root.AbsolutePath
        };
    }

    public ConnectorRepository(Uri catalogUri, Version appVersion, DeclarativeConnectorTransport? transport = null)
    {
        if (!DeclarativeConnectorTransport.IsPublicHttpsUri(catalogUri) || catalogUri.Query.Length != 0)
        {
            throw new ArgumentException("The connector catalog requires a public HTTPS URL.", nameof(catalogUri));
        }

        _catalogUri = catalogUri;
        _appVersion = appVersion;
        _transport = transport ?? new DeclarativeConnectorTransport();
    }

    private static string? ReadDisplayText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl) ? value : null;

    public async Task<IReadOnlyList<ConnectorCatalogEntry>> FetchCatalogAsync(CancellationToken token = default)
    {
        var bytes = await _transport.GetJsonAsync(_catalogUri, _catalogUri, token).ConfigureAwait(false);
        var catalog = JsonSerializer.Deserialize<Catalog>(bytes, CatalogJson);
        if (catalog is not { SchemaVersion: 1, Connectors.Length: <= 300 })
        {
            throw new InvalidDataException("Unsupported connector catalog or catalog size.");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < catalog.Connectors.Length; index++)
        {
            var entry = catalog.Connectors[index];
            ValidateEntry(entry);
            if (!ids.Add(entry.Id))
            {
                throw new InvalidDataException("The connector catalog contains duplicate IDs.");
            }

            var author = ReadDisplayText(entry.Author, 80);
            var description = ReadDisplayText(entry.Description, 500);
            if (author != entry.Author || description != entry.Description)
            {
                catalog.Connectors[index] = entry with { Author = author, Description = description };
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
                Version.Parse(entry.MaximumAppVersion) < Version.Parse(entry.MinimumAppVersion))) ||
            entry.Sha256 is not { Length: 64 } || !entry.Sha256.All(char.IsAsciiHexDigit) ||
            string.IsNullOrWhiteSpace(entry.PackageUrl) || !Uri.TryCreate(_catalogUri, entry.PackageUrl, out var uri) ||
            !DeclarativeConnectorTransport.IsOnOrigin(uri, _catalogUri) || uri.Query.Length != 0 ||
            (ExternalPackagePath != null && !IsExternalPackagePath(uri.AbsolutePath, ExternalPackagePath)))
        {
            throw new InvalidDataException("The connector catalog entry contains invalid metadata or a package URL outside the catalog origin.");
        }

        return uri;
    }

    private static bool IsExternalPackagePath(string path, string root) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        !path.Contains("%2f", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains("%5c", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains("%25", StringComparison.OrdinalIgnoreCase);

    private sealed record Catalog(int SchemaVersion, ConnectorCatalogEntry[] Connectors);
}
