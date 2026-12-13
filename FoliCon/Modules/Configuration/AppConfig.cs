#nullable enable annotations

using FoliCon.Modules.Connectors;
using JsonSerializer = System.Text.Json.JsonSerializer;
using STJ = System.Text.Json.Serialization;

namespace FoliCon.Modules.Configuration;

[Localizable(false)]
public class AppConfig : GlobalDataHelper, STJ.IJsonOnDeserialized
{
    // DeviantArt OAuth tokens (replaces DevClientId/DevClientSecret from client_credentials flow)
    [STJ.JsonConverter(typeof(DpapiEncryptingConverter))]
    public string DeviantArtAccessToken { get; set; }

    [STJ.JsonConverter(typeof(DpapiEncryptingConverter))]
    public string DeviantArtRefreshToken { get; set; }

    public DateTime DeviantArtTokenExpiresAt { get; set; }

    // DeviantArt custom credentials (user-provided)
    [STJ.JsonConverter(typeof(DpapiEncryptingConverter))]
    public string DeviantArtClientId { get; set; }

    [STJ.JsonConverter(typeof(DpapiEncryptingConverter))]
    public string DeviantArtClientSecret { get; set; }

    public bool DeviantArtWatchEnabled { get; set; }

    [STJ.JsonConverter(typeof(DpapiEncryptingConverter))]
    public string TmdbKey { get; set; }

    [STJ.JsonConverter(typeof(DpapiEncryptingConverter))]
    [STJ.JsonIgnore(Condition = STJ.JsonIgnoreCondition.WhenWritingNull)]
    public string? ComicVineApiKey { get; set; }

    public Dictionary<string, StoredConnectorCredential> ConnectorCredentials { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> PreferredSearchProviders { get; set; } = new(StringComparer.Ordinal);
    public string[] AdditionalStoreRepositories { get; set; } = [];

    private readonly Lock _settingsWriteLock = new();

    internal string[] ReadStoreRepositories()
    {
        lock (_settingsWriteLock)
        {
            return StoreRepositories.Normalize(AdditionalStoreRepositories);
        }
    }

    internal void SaveStoreRepositories(IEnumerable<string> repositories)
    {
        lock (_settingsWriteLock)
        {
            var previous = AdditionalStoreRepositories;
            AdditionalStoreRepositories = StoreRepositories.Normalize(repositories);
            try
            {
                SaveToDisk();
            }
            catch
            {
                AdditionalStoreRepositories = previous;
                throw;
            }
        }
    }

    internal string? ReadPreferredSearchProvider(string mediaKind)
    {
        lock (_settingsWriteLock)
        {
            return PreferredSearchProviders.GetValueOrDefault(mediaKind);
        }
    }

    internal void SavePreferredSearchProvider(string mediaKind, string? connectorId)
    {
        lock (_settingsWriteLock)
        {
            var previous = PreferredSearchProviders.GetValueOrDefault(mediaKind);
            if (previous == connectorId)
            {
                return;
            }

            SetPreferredSearchProvider(mediaKind, connectorId);
            try
            {
                Save();
            }
            catch
            {
                SetPreferredSearchProvider(mediaKind, previous);
                throw;
            }
        }
    }

    private void SetPreferredSearchProvider(string mediaKind, string? connectorId)
    {
        if (connectorId == null)
        {
            PreferredSearchProviders.Remove(mediaKind);
        }
        else
        {
            PreferredSearchProviders[mediaKind] = connectorId;
        }
    }

    internal string? ReadConnectorKey(ConnectorCredentialScope scope)
    {
        lock (_settingsWriteLock)
        {
            return ConnectorCredentials.GetValueOrDefault(scope.StorageKey)?.ApiKey;
        }
    }

    internal void SaveConnectorKey(ConnectorCredentialScope scope, string? key)
    {
        lock (_settingsWriteLock)
        {
            var previous = ConnectorCredentials.GetValueOrDefault(scope.StorageKey);
            SetConnectorCredential(scope.StorageKey, key == null ? null : new StoredConnectorCredential { ApiKey = key });
            try
            {
                Save();
            }
            catch
            {
                SetConnectorCredential(scope.StorageKey, previous);
                throw;
            }
        }
    }
    private void SetConnectorCredential(string storageKey, StoredConnectorCredential? credential)
    {
        if (credential == null)
        {
            ConnectorCredentials.Remove(storageKey);
        }
        else
        {
            ConnectorCredentials[storageKey] = credential;
        }
    }

    [STJ.JsonConverter(typeof(DpapiEncryptingConverter))]
    public string IgdbClientId { get; set; }

    [STJ.JsonConverter(typeof(DpapiEncryptingConverter))]
    public string IgdbClientSecret { get; set; }

    public bool OnboardingCompleted { get; set; }

    public string ContextEntryName { get; set; } = "Create icons with FoliCon";
    public bool IsExplorerIntegrated { get; set; }

    [STJ.JsonIgnore]
    public override string FileName { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"FoliConConfig.json");

    private JsonSerializerOptions? _jsonSerializerOptions;

    [STJ.JsonIgnore]
    public override JsonSerializerOptions JsonSerializerOptions
    {
        get => _jsonSerializerOptions ?? new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };
        set => _jsonSerializerOptions = value;
    }

    [STJ.JsonIgnore]
    public override int FileVersion { get; set; }

    public bool SubfolderProcessingEnabled { get; set; }
    public int SubfolderDepthLimit { get; set; }

    public ObservableCollection<Pattern> Patterns { get; set; } =
        [new Pattern("^[0-9]{1,2}x[0-9]{1,2}", false, true), new Pattern("S[0-9]{1,2}E[0-9]", false, true),
            new Pattern("Season [0-9]{1,2} Episode [0-9]{1,2}", false, true), new Pattern("\\S+", true, true)];

    /// <summary>
    /// Recovers any non-secret properties that may have been erroneously encrypted
    /// with DPAPI by legacy versions of the application.
    /// </summary>
    public void OnDeserialized()
    {
        ConnectorCredentials ??= new Dictionary<string, StoredConnectorCredential>(StringComparer.Ordinal);
        PreferredSearchProviders ??= new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(ComicVineApiKey))
        {
            var legacyScope = new ConnectorCredentialScope("comic-vine", "https://comicvine.gamespot.com",
                "query", "api_key", null);
            ConnectorCredentials.TryAdd(legacyScope.StorageKey, new StoredConnectorCredential { ApiKey = ComicVineApiKey });
            ComicVineApiKey = null;
        }

        ContextEntryName = DpapiEncryptingConverter.TryDecrypt(ContextEntryName) ?? "Create icons with FoliCon";
        if (Patterns != null)
        {
            foreach (var pattern in Patterns)
            {
                pattern.Regex = DpapiEncryptingConverter.TryDecrypt(pattern.Regex) ?? pattern.Regex;
            }
        }
    }

    /// <summary>
    /// Saves configuration to <see cref="FileName"/>. Only properties explicitly annotated
    /// with <see cref="DpapiEncryptingConverter"/> are encrypted at rest.
    /// </summary>
    public new void Save()
    {
        lock (_settingsWriteLock)
        {
            SaveToDisk();
        }
    }

    private void SaveToDisk()
    {
        var directory = Path.GetDirectoryName(FileName);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        var json = JsonSerializer.Serialize(this, JsonSerializerOptions);
        var stagingFile = $"{FileName}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(stagingFile, json);
            File.Move(stagingFile, FileName, overwrite: true);
        }
        finally
        {
            File.Delete(stagingFile);
        }
    }
}
