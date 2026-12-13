#nullable enable
using FoliCon.Models.Themes;
using FoliCon.Modules.Connectors;
using FoliCon.Modules.Protocol;
using System.Net;
using Json = System.Text.Json.JsonSerializer;

namespace FoliCon.Modules.Configuration;

internal enum StorePackageKind { Connector, Theme, Overlay, IconPack }

internal sealed record ExternalStorePackage(string Repository, StorePackageKind Kind, string Id, string Name,
    string? Author, string? Description, string? Version, IconPackEntry? IconPack = null)
{
    internal string InstallLink =>
        $"folicon://{Kind.ToString().ToLowerInvariant()}/install?id={Uri.EscapeDataString(Id)}&repo={Uri.EscapeDataString(Repository)}";
}

internal sealed class ExternalStoreCatalog(DeclarativeConnectorTransport transport, Version appVersion)
{
    private static readonly JsonSerializerOptions CatalogJson = new(JsonSerializerDefaults.Web) { MaxDepth = 16 };

    internal async Task<ExternalStorePackage[]> ReadAsync(string repository, StorePackageKind kind, CancellationToken token)
    {
        if (!DeepLinkDispatcher.IsConnectorRepository(repository))
        {
            throw new ArgumentException("Expected a GitHub repository in owner/repo format.", nameof(repository));
        }

        try
        {
            var root = StoreRepositories.Root(repository);
            IEnumerable<ExternalStorePackage> entries = kind switch
            {
                StorePackageKind.Connector => await ReadConnectorsAsync(repository, token),
                StorePackageKind.Theme => ((await ReadJsonAsync<ThemeCatalog>(root, "themes/catalog.json", token)).Themes ?? [])
                    .OfType<ThemeCatalogEntry>().Select(entry =>
                        new ExternalStorePackage(repository, kind, entry.Id, entry.Name, entry.Author, entry.Description, entry.Version)),
                StorePackageKind.Overlay => ((await ReadJsonAsync<OverlayCatalog>(root, "catalog.json", token)).Overlays ?? [])
                    .OfType<OverlayCatalogEntry>().Select(entry =>
                        new ExternalStorePackage(repository, kind, entry.Id, entry.DisplayName, entry.Author, entry.Description, entry.OverlayVersion)),
                StorePackageKind.IconPack => (await IconPackStore.ForGitHubRepository(repository).LoadCatalogAsync(token))
                    .Select(entry => new ExternalStorePackage(repository, kind, entry.Id, entry.Name,
                        entry.Author, entry.Description, entry.License, entry)),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };

            return entries.Where(entry => entry.Id != null && DeepLinkDispatcher.IsPackageId(entry.Id) &&
                    !string.IsNullOrWhiteSpace(entry.Name))
                .DistinctBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase)
                .OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // A repository may publish only one Store category.
            return [];
        }
    }

    private async Task<IEnumerable<ExternalStorePackage>> ReadConnectorsAsync(string repository, CancellationToken token)
    {
        var source = ConnectorRepository.ForGitHubRepository(repository, appVersion, transport);
        return (await source.FetchCatalogAsync(token)).Select(entry =>
            new ExternalStorePackage(repository, StorePackageKind.Connector, entry.Id, entry.DisplayName,
                entry.Author, entry.Description, entry.Version));
    }

    private async Task<T> ReadJsonAsync<T>(Uri root, string path, CancellationToken token) where T : class =>
        Json.Deserialize<T>(await transport.GetJsonAsync(new Uri(root, path), root, token), CatalogJson)
        ?? throw new InvalidDataException("Invalid Store catalog.");
}
