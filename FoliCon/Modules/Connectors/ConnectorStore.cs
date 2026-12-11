#nullable enable

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using JsonException = System.Text.Json.JsonException;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace FoliCon.Modules.Connectors;

internal sealed record ConnectorInstallation(string Id, string Version, bool Enabled, bool Compatible,
    bool CanRollback, DeclarativeConnectorDefinition? Definition);

internal sealed class ConnectorStore(string root, Version appVersion)
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> WriteLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 6
    };
    private readonly string _root = Path.GetFullPath(root);

    internal static ConnectorStore ForCurrentUser() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FoliCon", "ConnectorStore"),
        typeof(ConnectorStore).Assembly.GetName().Version!);

    public async Task<bool> InstallAsync(ConnectorRepository repository, ConnectorCatalogEntry entry,
        Func<DeclarativeConnectorDefinition, CancellationToken, Task<bool>> approveNetworkAccess,
        CancellationToken token = default)
    {
        var directory = GetDirectory(entry.Id);
        var gate = await EnterWriteAsync(directory, token).ConfigureAwait(false);
        try
        {
            var state = ReadState(directory);
            var package = await repository.DownloadAsync(entry, token).ConfigureAwait(false);
            if (state != null && Version.Parse(entry.Version) < Version.Parse(state.Active.Version))
            {
                throw new InvalidDataException("Use rollback to restore a previous connector version.");
            }

            var next = new InstalledVersion(entry.Version, entry.MinimumAppVersion, entry.MaximumAppVersion,
                entry.Sha256.ToUpperInvariant());
            var current = state == null ? null : ReadDefinition(directory, entry.Id, state.Active);
            if ((current == null || !HasSameNetworkAccess(current, package.Definition)) &&
                !await approveNetworkAccess(package.Definition, token).ConfigureAwait(false))
            {
                return false;
            }

            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
            var versionFile = GetVersionPath(directory, next.Version);
            if (File.Exists(versionFile))
            {
                // Versions are immutable once staged. This also handles retry after interruption.
                ReadDefinition(directory, entry.Id, next);
            }
            else
            {
                WriteAtomic(versionFile, package.Bytes, overwrite: false, token);
            }

            var previous = state?.Active.Version == next.Version ? state.Previous : state?.Active;
            SaveState(directory, new InstalledState(state?.Enabled ?? true, next, previous), token);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SetEnabledAsync(string id, bool enabled, CancellationToken token = default)
    {
        var directory = GetDirectory(id);
        var gate = await EnterWriteAsync(directory, token).ConfigureAwait(false);
        try
        {
            var state = ReadState(directory) ?? throw new InvalidOperationException("The connector is not installed.");
            if (enabled)
            {
                ValidateAvailable(directory, id, state.Active);
            }

            SaveState(directory, state with { Enabled = enabled }, token);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RollbackAsync(string id, CancellationToken token = default)
    {
        var directory = GetDirectory(id);
        var gate = await EnterWriteAsync(directory, token).ConfigureAwait(false);
        try
        {
            var state = ReadState(directory);
            if (state?.Previous == null)
            {
                throw new InvalidOperationException("There is no previous connector version to restore.");
            }

            ValidateAvailable(directory, id, state.Previous);
            SaveState(directory, state with { Active = state.Previous, Previous = state.Active }, token);
        }
        finally
        {
            gate.Release();
        }
    }

    internal IEnumerable<(string Id, DeclarativeConnectorDefinition? Active)> ReadInstalled() =>
        ReadInstallations().Select(item => (item.Id, item.Enabled && item.Compatible ? item.Definition : null));

    internal IEnumerable<ConnectorInstallation> ReadInstallations()
    {
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(_root);
        }
        catch (DirectoryNotFoundException)
        {
            yield break;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not read the connector store");
            yield break;
        }

        foreach (var directory in directories.Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileName(directory);
            if (!DeclarativeConnectorDefinition.IsConnectorId(id) || !File.Exists(GetStatePath(directory)))
            {
                continue;
            }

            ConnectorInstallation? installation = null;
            try
            {
                var state = ReadState(directory);
                if (state != null)
                {
                    installation = new ConnectorInstallation(id, state.Active.Version, state.Enabled,
                        state.Active.IsCompatible(appVersion), state.Previous?.IsCompatible(appVersion) == true, null);
                    installation = installation with { Definition = ReadDefinition(directory, id, state.Active) };
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                Logger.Warn("Could not load installed connector {ConnectorId} ({Error})", id, ex.GetType().Name);
            }

            yield return installation ?? new ConnectorInstallation(id, "", false, false, false, null);
        }
    }

    private void ValidateAvailable(string directory, string id, InstalledVersion version)
    {
        if (!version.IsCompatible(appVersion))
        {
            throw new InvalidOperationException("This connector version does not support the current FoliCon version.");
        }

        ReadDefinition(directory, id, version);
    }

    private string GetDirectory(string id) => DeclarativeConnectorDefinition.IsConnectorId(id)
        ? Path.Combine(_root, id)
        : throw new ArgumentException("Invalid connector ID.", nameof(id));

    private static string GetStatePath(string directory) => Path.Combine(directory, "state.json");

    private static string GetVersionPath(string directory, string version) => Path.Combine(directory, version + ".json");

    private static InstalledState? ReadState(string directory)
    {
        var path = GetStatePath(directory);
        if (!File.Exists(path))
        {
            return null;
        }

        var state = JsonSerializer.Deserialize<InstalledState>(ReadBounded(path, 4096), StateJson);
        if (state == null || !state.Active.IsValid() || (state.Previous != null && !state.Previous.IsValid()))
        {
            throw new InvalidDataException("Invalid connector activation record.");
        }

        return state;
    }

    private static DeclarativeConnectorDefinition ReadDefinition(string directory, string id, InstalledVersion version)
    {
        var bytes = ReadBounded(GetVersionPath(directory, version.Version), DeclarativeConnectorDefinition.MaxDefinitionBytes);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(version.Sha256)))
        {
            throw new InvalidDataException("The installed connector does not match its approved digest.");
        }

        var definition = DeclarativeConnectorDefinition.Parse(bytes);
        if (definition.Id != id || definition.Version != version.Version)
        {
            throw new InvalidDataException("The installed connector does not match its activation record.");
        }

        return definition;
    }

    private static byte[] ReadBounded(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > maxBytes)
        {
            throw new InvalidDataException("The stored connector file exceeds its size limit.");
        }

        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void SaveState(string directory, InstalledState state, CancellationToken token) =>
        WriteAtomic(GetStatePath(directory), JsonSerializer.SerializeToUtf8Bytes(state, StateJson), overwrite: true, token);

    private static void WriteAtomic(string destination, byte[] bytes, bool overwrite, CancellationToken token)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static async Task<SemaphoreSlim> EnterWriteAsync(string directory, CancellationToken token)
    {
        var gate = WriteLocks.GetOrAdd(directory, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        return gate;
    }

    private static bool HasSameNetworkAccess(DeclarativeConnectorDefinition current, DeclarativeConnectorDefinition next) =>
        Origin(current.ApiOrigin) == Origin(next.ApiOrigin) &&
        current.ArtworkOrigins.Select(Origin).ToHashSet(StringComparer.Ordinal).SetEquals(next.ArtworkOrigins.Select(Origin)) &&
        (current.ArtworkRedirects ?? []).ToHashSet().SetEquals(next.ArtworkRedirects ?? []) &&
        current.RequiresApiKey == next.RequiresApiKey &&
        (!current.RequiresApiKey ||
            ConnectorCredentialScope.From(current.Id, current.ApiOrigin, current.Auth) ==
            ConnectorCredentialScope.From(next.Id, next.ApiOrigin, next.Auth));

    private static string Origin(string url) => new Uri(url).GetLeftPart(UriPartial.Authority);

    private sealed record InstalledState(bool Enabled, InstalledVersion Active, InstalledVersion? Previous);

    private sealed record InstalledVersion(string Version, string MinimumAppVersion, string? MaximumAppVersion, string Sha256)
    {
        public bool IsCompatible(Version current) => ConnectorCatalogEntry.IsCompatible(current, MinimumAppVersion, MaximumAppVersion);

        public bool IsValid() => ConnectorCatalogEntry.IsReleaseVersion(Version) &&
            ConnectorCatalogEntry.IsReleaseVersion(MinimumAppVersion) &&
            (MaximumAppVersion == null || ConnectorCatalogEntry.IsReleaseVersion(MaximumAppVersion)) &&
            Sha256 is { Length: 64 } && Sha256.All(char.IsAsciiHexDigit);
    }
}
