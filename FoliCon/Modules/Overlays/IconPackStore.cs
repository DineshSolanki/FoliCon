#nullable enable

using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FoliCon.Modules.Connectors;
using Json = System.Text.Json.JsonSerializer;

namespace FoliCon.Modules.Overlays;

internal sealed record IconPackCatalog(int SchemaVersion, IconPackEntry[] IconPacks, IconPackSnapshot[]? Index = null);
internal sealed record IconPackSource(string Repository, string Branch, string Directory,
    string LicenseFile, string CreditsFile, string? FilenamePrefix = null);
internal sealed record IconPackEntry(string Id, string Name, string Author, string Description,
    string License, IconPackSource Source);
internal sealed record IconPackItem(string Id, string Name, string Path);
internal sealed record IconPackSnapshot(IconPackEntry Pack, string Revision, IconPackItem[] Icons);
internal sealed record IconPackSearchCatalog(IconPackSnapshot[] Packs, bool IsPartial);

internal sealed partial class IconPackStore(HttpClient client, Uri catalogUri, string root, string? storeRepository = null)
{
    private const int MaxSvgBytes = 4 * 1024 * 1024;
    private const int MaxArchiveBytes = 64 * 1024 * 1024;
    private static readonly SearchValues<char> LowerHexDigits = SearchValues.Create("0123456789abcdef");
    private static readonly Lock OfflinePublishGate = new();
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 12
    };
    private static readonly HttpClient StoreClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(60),
        DefaultRequestHeaders = { { "User-Agent", "FoliCon-IconPacks/1.0" } }
    };

    internal static IconPackStore ForCurrentUser() => new(StoreClient,
        new Uri($"{OverlayConstants.defaultBaseUrl}/icon-packs/catalog.json"),
        LibraryRoot);

    private static string LibraryRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FoliCon", "IconPackLibrary");

    internal static IconPackStore ForGitHubRepository(string repository) => new(StoreClient,
        new Uri(StoreRepositories.Root(repository), "icon-packs/catalog.json"),
        Path.Combine(LibraryRoot, "repositories", StoreRepositories.CacheKey(repository)), repository);

    internal string? Repository { get; } = storeRepository;

    internal async Task<IconPackEntry[]> LoadCatalogAsync(CancellationToken token) =>
        (await ReadCatalogAsync(token).ConfigureAwait(false)).IconPacks;

    private async Task<IconPackCatalog> ReadCatalogAsync(CancellationToken token)
    {
        var catalog = await ReadJsonAsync<IconPackCatalog>(catalogUri, 4 * 1024 * 1024, token).ConfigureAwait(false);
        if (catalog is not { SchemaVersion: 1, IconPacks.Length: <= 200 } ||
            catalog.IconPacks.Any(pack => !IsPack(pack)) ||
            catalog.IconPacks.Select(pack => pack.Id).Distinct(StringComparer.Ordinal).Count() != catalog.IconPacks.Length ||
            catalog.Index is { } index && (index.Length > catalog.IconPacks.Length ||
                index.Any(snapshot => !IsSnapshot(snapshot) || !catalog.IconPacks.Contains(snapshot.Pack)) ||
                index.Select(snapshot => snapshot.Pack.Id).Distinct(StringComparer.Ordinal).Count() != index.Length))
        {
            throw new InvalidDataException("Invalid icon pack catalog.");
        }

        return catalog;
    }

    internal async Task<IconPackSearchCatalog> GetSearchPacksAsync(CancellationToken token,
        IReadOnlyDictionary<string, IconPackSnapshot>? previous = null)
    {
        using var refreshBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
        refreshBudget.CancelAfter(TimeSpan.FromSeconds(8));
        var offline = GetOffline().ToDictionary(snapshot => snapshot.Pack.Id, StringComparer.Ordinal);
        IconPackCatalog catalog;
        try
        {
            catalog = await ReadCatalogAsync(refreshBudget.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Recoverable(ex, token))
        {
            if (offline.Count == 0 && previous?.Count is not > 0)
            {
                throw;
            }

            Logger.Debug(ex, "Using downloaded icon packs because the Store is unavailable");
            return new([.. offline.Values.Concat(previous?.Values ?? []).DistinctBy(snapshot => snapshot.Pack.Id)], true);
        }

        var result = new List<IconPackSnapshot>();
        Exception? failure = null;
        var packs = previous == null ? catalog.IconPacks.AsEnumerable() :
            catalog.IconPacks.OrderBy(pack => previous.ContainsKey(pack.Id));
        foreach (var pack in packs)
        {
            token.ThrowIfCancellationRequested();
            offline.Remove(pack.Id, out var stored);
            var index = catalog.Index?.FirstOrDefault(snapshot => snapshot.Pack.Id == pack.Id);
            var prior = previous?.GetValueOrDefault(pack.Id);
            var fallback = stored ?? prior ?? index;
            try
            {
                refreshBudget.Token.ThrowIfCancellationRequested();
                result.Add(await ResolveAsync(pack, index ?? prior ?? stored, refreshBudget.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (Recoverable(ex, token))
            {
                failure = ex;
                if (fallback != null)
                {
                    result.Add(fallback);
                }
                Logger.Debug(ex, "Could not refresh icon pack {Pack}", pack.Id);
            }
        }
        token.ThrowIfCancellationRequested();
        var partial = result.Count < catalog.IconPacks.Length || refreshBudget.IsCancellationRequested;
        result.AddRange(offline.Values);
        if (result.Count == 0 && failure != null)
        {
            throw new IOException("No icon pack sources are available.", failure);
        }

        return new([.. result], partial);
    }

    internal IReadOnlyList<IconPackSnapshot> GetOffline()
    {
        var directory = Path.Combine(root, "offline");
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.EnumerateDirectories(directory)
            .Select(pack => Directory.EnumerateDirectories(pack).Where(path => IsOfflineDirectoryName(Path.GetFileName(path)))
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .Select(ReadOffline).OfType<IconPackSnapshot>().FirstOrDefault())
            .OfType<IconPackSnapshot>().ToArray();
    }

    internal async Task<IconPackSnapshot> DownloadOfflineAsync(IconPackEntry pack, CancellationToken token)
    {
        var stored = GetOffline().FirstOrDefault(snapshot => snapshot.Pack.Id == pack.Id);
        IconPackSnapshot snapshot;
        try
        {
            snapshot = await ResolveAsync(pack, stored, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Recoverable(ex, token))
        {
            var catalog = await ReadCatalogAsync(token).ConfigureAwait(false);
            snapshot = catalog.Index?.FirstOrDefault(index => index.Pack == pack) ?? throw new IOException(
                "The icon pack has no verified revision to download.", ex);
        }
        if (FindMatchingOfflineDirectory(snapshot) is { } directory)
        {
            Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow);
            return snapshot;
        }

        var repository = pack.Source.Repository;
        var archiveUrl = new Uri($"https://codeload.github.com/{repository}/zip/{snapshot.Revision}");
        var bytes = await DownloadAsync(archiveUrl, MaxArchiveBytes, token).ConfigureAwait(false);
        await Task.Run(() => SaveOffline(snapshot, bytes, token), token).ConfigureAwait(false);
        return snapshot;
    }

    internal static Uri ArtworkUri(IconPackSnapshot snapshot, IconPackItem icon) =>
        new($"https://raw.githubusercontent.com/{snapshot.Pack.Source.Repository}/{snapshot.Revision}/{EscapePath(icon.Path)}");

    internal async Task<string> RenderAsync(IconPackSnapshot snapshot, IconPackItem icon, CancellationToken token)
    {
        var artwork = ArtworkUri(snapshot, icon);
        var directory = Path.Combine(root, "rendered", snapshot.Pack.Id);
        var target = Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(artwork.AbsoluteUri))) + ".png");
        if (File.Exists(target))
        {
            return target;
        }

        var offline = FindMatchingOfflineDirectory(snapshot);
        var local = offline == null ? null : Path.Combine(offline, $"{icon.Id}.svg");
        var svg = File.Exists(local)
            ? await File.ReadAllBytesAsync(local, token).ConfigureAwait(false)
            : await DownloadAsync(artwork, MaxSvgBytes, token).ConfigureAwait(false);
        Directory.CreateDirectory(directory);
        await Task.Run(() => IconPackSvgRenderer.Render(svg, target), token).ConfigureAwait(false);
        return target;
    }

    private async Task<IconPackSnapshot> ResolveAsync(IconPackEntry pack, IconPackSnapshot? stored, CancellationToken token)
    {
        var repository = pack.Source.Repository;
        var branch = EscapePath(pack.Source.Branch);
        var api = $"https://api.github.com/repos/{repository}";
        var latest = await ReadJsonAsync<GitReference>(new Uri($"{api}/git/ref/heads/{branch}"), 32 * 1024, token)
            .ConfigureAwait(false);
        if (!IsSha(latest.Object?.Sha))
        {
            throw new InvalidDataException("GitHub returned an invalid icon pack revision.");
        }
        var revision = latest.Object!.Sha;
        if (stored?.Revision == revision && stored.Pack == pack)
        {
            return stored;
        }

        var tree = await ReadJsonAsync<GitTree>(new Uri($"{api}/git/trees/{revision}?recursive=1"), 4 * 1024 * 1024, token)
            .ConfigureAwait(false);
        if (tree.Truncated)
        {
            throw new InvalidDataException("The icon pack source listing was truncated.");
        }

        var iconPrefix = pack.Source.Directory + "/";
        var items = tree.Tree.Where(entry => entry.Type == "blob" && entry.Mode == "100644" &&
            entry.Size is > 0 and <= MaxSvgBytes && entry.Path.StartsWith(iconPrefix, StringComparison.Ordinal))
            .Select(entry => CreateIcon(entry.Path, iconPrefix, pack.Source.FilenamePrefix))
            .OfType<IconPackItem>().OrderBy(icon => icon.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        if (items is not { Length: > 0 and <= 500 } ||
            items.Select(icon => icon.Id).Distinct(StringComparer.Ordinal).Count() != items.Length)
        {
            throw new InvalidDataException("Invalid icon pack source listing.");
        }
        return new IconPackSnapshot(pack, revision, items);
    }

    private static IconPackItem? CreateIcon(string path, string prefix, string? filenamePrefix)
    {
        var filename = path[prefix.Length..];
        if (!IsSegment(filename) || !filename.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var stem = filename[..^4];
        if (filenamePrefix != null && stem.StartsWith(filenamePrefix, StringComparison.Ordinal))
        {
            stem = stem[filenamePrefix.Length..];
        }
        var id = stem.ToLowerInvariant().Replace('_', '-');
        if (!DeclarativeConnectorDefinition.IsConnectorId(id))
        {
            return null;
        }
        var label = LabelWordBoundary().Replace(stem, "$1 $2").Replace('-', ' ').Replace('_', ' ');
        return new(id, CultureInfo.InvariantCulture.TextInfo.ToTitleCase(label), path);
    }

    [GeneratedRegex("([a-z0-9])([A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex LabelWordBoundary();

    private void SaveOffline(IconPackSnapshot snapshot, byte[] bytes, CancellationToken token)
    {
        var destination = OfflinePath(snapshot);
        var parent = Path.GetDirectoryName(destination)!;
        var staging = Path.Combine(parent, $".{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var source = snapshot.Pack.Source;
            var prefix = source.Repository.Split('/')[1] + "-" + snapshot.Revision + "/";
            long total = 0;
            foreach (var icon in snapshot.Icons)
            {
                SaveAsset(icon.Path, $"{icon.Id}.svg", MaxSvgBytes);
            }
            SaveAsset(source.LicenseFile, "LICENSE", 256 * 1024);
            SaveAsset(source.CreditsFile, "CREDITS.md", 256 * 1024);
            File.WriteAllBytes(Path.Combine(staging, "snapshot.json"), Json.SerializeToUtf8Bytes(snapshot, JsonOptions));
            PublishOfflineSnapshot(destination, staging, token);

            void SaveAsset(string sourcePath, string filename, int limit)
            {
                token.ThrowIfCancellationRequested();
                var entry = archive.GetEntry(prefix + sourcePath);
                if (entry == null || entry.Length <= 0 || entry.Length > limit || (total += entry.Length) > MaxArchiveBytes)
                {
                    throw new InvalidDataException("Missing or oversized offline icon pack asset.");
                }
                using var input = entry.Open();
                using var output = File.Create(Path.Combine(staging, filename));
                CopyBoundedAsync(input, output, limit, token).GetAwaiter().GetResult();
            }
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    private void PublishOfflineSnapshot(string destination, string staging, CancellationToken token)
    {
        lock (OfflinePublishGate)
        {
            token.ThrowIfCancellationRequested();
            if (ReadOffline(destination) != null)
            {
                return;
            }

            // The complete snapshot is staged before repairing an incomplete managed cache entry.
            if (Directory.Exists(destination))
            {
                Directory.Delete(destination, recursive: true);
            }
            Directory.Move(staging, destination);
        }
    }

    private IconPackSnapshot? ReadOffline(string path)
    {
        var file = Path.Combine(path, "snapshot.json");
        if (!File.Exists(file))
        {
            return null;
        }
        try
        {
            using var stream = File.OpenRead(file);
            var snapshot = Json.Deserialize<IconPackSnapshot>(stream, JsonOptions);
            if (!IsSnapshot(snapshot) || (OfflinePath(snapshot!) != path && LegacyOfflinePath(snapshot!) != path))
            {
                return null;
            }
            return snapshot!.Icons.All(icon => File.Exists(Path.Combine(path, $"{icon.Id}.svg"))) &&
                File.Exists(Path.Combine(path, "LICENSE")) && File.Exists(Path.Combine(path, "CREDITS.md")) ? snapshot : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Logger.Warn(ex, "Could not read offline icon pack at {Path}", path);
            return null;
        }
    }

    private string? FindMatchingOfflineDirectory(IconPackSnapshot snapshot)
    {
        var path = OfflinePath(snapshot);
        if (ReadOffline(path) != null)
        {
            return path;
        }
        var legacy = LegacyOfflinePath(snapshot);
        var existing = ReadOffline(legacy);
        return existing != null && existing.Pack == snapshot.Pack && existing.Icons.SequenceEqual(snapshot.Icons) ? legacy : null;
    }

    private static bool IsOfflineDirectoryName(string name) =>
        IsSha(name) || name is { Length: 105 } && name[40] == '-' &&
        IsSha(name[..40]) && !name.AsSpan(41).ContainsAnyExcept(LowerHexDigits);

    private string OfflinePath(IconPackSnapshot snapshot) =>
        $"{LegacyOfflinePath(snapshot)}-{Convert.ToHexStringLower(SHA256.HashData(Json.SerializeToUtf8Bytes(snapshot, JsonOptions)))}";

    private string LegacyOfflinePath(IconPackSnapshot snapshot) =>
        Path.Combine(root, "offline", snapshot.Pack.Id, snapshot.Revision);

    private async Task<T> ReadJsonAsync<T>(Uri uri, int limit, CancellationToken token) =>
        Json.Deserialize<T>(await DownloadAsync(uri, limit, token).ConfigureAwait(false), JsonOptions)
        ?? throw new InvalidDataException("Empty icon pack response.");

    private async Task<byte[]> DownloadAsync(Uri uri, int limit, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var output = new MemoryStream();
        await CopyBoundedAsync(input, output, limit, deadline.Token).ConfigureAwait(false);
        return output.ToArray();
    }

    private static async Task CopyBoundedAsync(Stream input, Stream output, int limit, CancellationToken token)
    {
        var buffer = new byte[16384];
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > limit)
            {
                throw new InvalidDataException("Icon pack data is too large.");
            }
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
        }
    }

    internal static bool Recoverable(Exception ex, CancellationToken token) =>
        !token.IsCancellationRequested &&
        ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException
            or OperationCanceledException or System.Text.Json.JsonException;

    private static bool IsPack(IconPackEntry? pack) => pack?.Source is { } source &&
        DeclarativeConnectorDefinition.IsConnectorId(pack.Id) && !string.IsNullOrWhiteSpace(pack.Name) &&
        IsPath(source.Repository) && source.Repository.Split('/').Length == 2 &&
        IsPath(source.Branch) && IsPath(source.Directory) && IsPath(source.LicenseFile) && IsPath(source.CreditsFile);

    private static bool IsSnapshot(IconPackSnapshot? snapshot)
    {
        if (snapshot is not { Icons.Length: > 0 and <= 500 } || !IsPack(snapshot.Pack) || !IsSha(snapshot.Revision))
        {
            return false;
        }
        var prefix = snapshot.Pack.Source.Directory + "/";
        return snapshot.Icons.All(icon => icon != null && icon.Path.StartsWith(prefix, StringComparison.Ordinal) &&
            CreateIcon(icon.Path, prefix, snapshot.Pack.Source.FilenamePrefix)?.Id == icon.Id) &&
            snapshot.Icons.Select(icon => icon.Id).Distinct(StringComparer.Ordinal).Count() == snapshot.Icons.Length;
    }

    private static bool IsSha(string? value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);
    private static bool IsPath(string value) => value.Length <= 240 && value.Split('/').All(IsSegment);
    private static bool IsSegment(string value) => value.Length > 0 && value is not ("." or "..") &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
    private static string EscapePath(string value) => string.Join('/', value.Split('/').Select(Uri.EscapeDataString));

    private sealed record GitReference(GitObject? Object);
    private sealed record GitObject(string Sha);
    private sealed record GitTree(bool Truncated, GitEntry[] Tree);
    private sealed record GitEntry(string Path, string Type, string Mode, int? Size = null);
}
