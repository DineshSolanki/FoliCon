#nullable enable

using System.Collections.Concurrent;
using System.Security.Cryptography;
using JsonException = System.Text.Json.JsonException;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace FoliCon.Modules.Connectors;

internal sealed record ConnectorInstallation(string Id, string Version, bool Enabled, bool Compatible,
    bool CanRollback, DeclarativeConnectorDefinition? Definition, string? SourceRepository = null)
{
    internal bool IsFromRepository(string? repository) =>
        string.Equals(SourceRepository, repository, StringComparison.OrdinalIgnoreCase);
}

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
            var state = ReadState(directory) is { Active: not null } installed ? installed : null;
            if (state != null && !string.Equals(state.SourceRepository, repository.SourceRepository, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("A connector with this ID is installed from a different repository.");
            }

            var package = await repository.DownloadAsync(entry, token).ConfigureAwait(false);
            var active = state?.Active;
            if (active != null && Version.Parse(entry.Version) < Version.Parse(active.Version))
            {
                throw new InvalidDataException("Use rollback to restore a previous connector version.");
            }

            var next = new InstalledVersion(entry.Version, entry.MinimumAppVersion, entry.MaximumAppVersion,
                entry.Sha256.ToUpperInvariant());
            var current = active == null ? null : ReadDefinition(directory, entry.Id, active);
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
                _ = ReadDefinition(directory, entry.Id, next);
            }
            else
            {
                WriteAtomic(versionFile, package.Bytes, overwrite: false, token);
            }

            var previous = active?.Version == next.Version ? state?.Previous : active;
            SaveState(directory, new InstalledState(state?.Enabled ?? true, next, previous, repository.SourceRepository), token);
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
            if (ReadState(directory) is not { Active: { } active } state)
            {
                throw new InvalidOperationException("The connector is not installed.");
            }

            if (enabled)
            {
                ValidateAvailable(directory, id, active);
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

    public async Task UninstallAsync(string id, CancellationToken token = default)
    {
        var directory = GetDirectory(id);
        var gate = await EnterWriteAsync(directory, token).ConfigureAwait(false);
        try
        {
            if (!IsPlainDirectory(_root) || !IsPlainDirectory(directory) || !File.Exists(GetStatePath(directory)))
            {
                throw new InvalidOperationException("The connector is not installed.");
            }

            // The record also suppresses bundled copies of the same connector after a restart.
            SaveState(directory, new InstalledState(false, null, null), token);
            CleanStaging(directory, null);
        }
        finally
        {
            gate.Release();
        }
    }

    internal void RecoverStaging()
    {
        foreach (var directory in GetConnectorDirectories())
        {
            var gate = GetWriteGate(directory);
            if (!gate.Wait(0))
            {
                continue;
            }

            try
            {
                CleanStaging(directory, ReadState(directory));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                Logger.Warn(ex, "Could not recover staging for connector {ConnectorId}", Path.GetFileName(directory));
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private static void CleanStaging(string directory, InstalledState? state)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(file);
                if (IsStagingFile(name) || name.EndsWith(".json", StringComparison.Ordinal) &&
                    ConnectorCatalogEntry.IsReleaseVersion(name[..^5]) &&
                    name[..^5] != state?.Active?.Version && name[..^5] != state?.Previous?.Version)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not clean staging for connector {ConnectorId}", Path.GetFileName(directory));
        }
    }

    private static bool IsStagingFile(string name)
    {
        const int stagingSuffixLength = 37; // "." + 32 hex characters + ".tmp"
        if (name.Length <= stagingSuffixLength || !name.EndsWith(".tmp", StringComparison.Ordinal) ||
            name[^(stagingSuffixLength)] != '.' || !Guid.TryParseExact(name.AsSpan(name.Length - 36, 32), "N", out _))
        {
            return false;
        }

        var destination = name[..^stagingSuffixLength];
        return destination == "state.json" ||
            destination.EndsWith(".json", StringComparison.Ordinal) &&
            ConnectorCatalogEntry.IsReleaseVersion(destination[..^5]);
    }

    internal IEnumerable<(string Id, DeclarativeConnectorDefinition? Active)> ReadInstalled() =>
        ReadInstallations(includeUninstalled: true).Select(item => (item.Id, item.Enabled && item.Compatible ? item.Definition : null));

    private string[] GetConnectorDirectories()
    {
        try
        {
            return IsPlainDirectory(_root)
                ? Directory.GetDirectories(_root)
                    .Where(directory => DeclarativeConnectorDefinition.IsConnectorId(Path.GetFileName(directory)) &&
                        IsPlainDirectory(directory)).Order(StringComparer.Ordinal).ToArray()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not read the connector store");
            return [];
        }
    }

    private static bool IsPlainDirectory(string path) => Directory.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    internal IEnumerable<ConnectorInstallation> ReadInstallations(bool includeUninstalled = false)
    {
        foreach (var directory in GetConnectorDirectories())
        {
            var id = Path.GetFileName(directory);
            if (!File.Exists(GetStatePath(directory)))
            {
                continue;
            }

            ConnectorInstallation? installation = null;
            try
            {
                var state = ReadState(directory);
                if (state is { Active: null } && !includeUninstalled)
                {
                    continue;
                }

                if (state?.Active is { } active)
                {
                    installation = new ConnectorInstallation(id, active.Version, state.Enabled,
                        active.IsCompatible(appVersion), state.Previous?.IsCompatible(appVersion) == true, null,
                        state.SourceRepository);
                    installation = installation with { Definition = ReadDefinition(directory, id, active) };
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                Logger.Warn(ex, "Could not load installed connector {ConnectorId}", id);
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

        _ = ReadDefinition(directory, id, version);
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
        if (state == null || state.Active?.IsValid() == false || state.Previous?.IsValid() == false ||
            state.Active == null && (state.Enabled || state.Previous != null))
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
        var gate = GetWriteGate(directory);
        await gate.WaitAsync(token).ConfigureAwait(false);
        return gate;
    }

    private static SemaphoreSlim GetWriteGate(string directory) =>
        WriteLocks.GetOrAdd(directory, _ => new SemaphoreSlim(1, 1));

    private static bool HasSameNetworkAccess(DeclarativeConnectorDefinition current, DeclarativeConnectorDefinition next) =>
        Origin(current.ApiOrigin) == Origin(next.ApiOrigin) &&
        current.ArtworkOrigins.Select(Origin).ToHashSet(StringComparer.Ordinal).SetEquals(next.ArtworkOrigins.Select(Origin)) &&
        (current.ArtworkRedirects ?? []).ToHashSet().SetEquals(next.ArtworkRedirects ?? []) &&
        current.RequiresApiKey == next.RequiresApiKey &&
        (!current.RequiresApiKey ||
            ConnectorCredentialScope.From(current.Id, current.ApiOrigin, current.Auth) ==
            ConnectorCredentialScope.From(next.Id, next.ApiOrigin, next.Auth));

    private static string Origin(string url) => new Uri(url).GetLeftPart(UriPartial.Authority);

    private sealed record InstalledState(bool Enabled, InstalledVersion? Active, InstalledVersion? Previous,
        string? SourceRepository = null);

    private sealed record InstalledVersion(string Version, string MinimumAppVersion, string? MaximumAppVersion, string Sha256)
    {
        public bool IsCompatible(Version current) => ConnectorCatalogEntry.IsCompatible(current, MinimumAppVersion, MaximumAppVersion);

        public bool IsValid() => ConnectorCatalogEntry.IsReleaseVersion(Version) &&
            ConnectorCatalogEntry.IsReleaseVersion(MinimumAppVersion) &&
            (MaximumAppVersion == null || ConnectorCatalogEntry.IsReleaseVersion(MaximumAppVersion)) &&
            Sha256 is { Length: 64 } && Sha256.All(char.IsAsciiHexDigit);
    }
}
