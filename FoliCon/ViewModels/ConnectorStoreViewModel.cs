#nullable enable

using FoliCon.Modules.Connectors;
using Prism.Events;
using JsonException = System.Text.Json.JsonException;
using WpfMessageBox = System.Windows.MessageBox;
using WpfWindow = System.Windows.Window;

namespace FoliCon.ViewModels;

internal sealed class ConnectorStoreChangedEvent : PubSubEvent<string> { }

public sealed class ConnectorStoreViewModel : BindableBase
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly ConnectorRepository _repository;
    private readonly ConnectorStore _store;
    private readonly Action<string> _notifyChanged;
    private readonly CancellationTokenSource _closed = new();
    private IReadOnlyList<ConnectorCatalogEntry> _catalog = [];
    private IReadOnlyDictionary<string, ConnectorStoreMetadata> _metadata = new Dictionary<string, ConnectorStoreMetadata>();

    internal ConnectorStoreViewModel(ConnectorRepository repository, ConnectorStore store, Action<string> notifyChanged)
    {
        _repository = repository;
        _store = store;
        _notifyChanged = notifyChanged;
        InstallCommand = new DelegateCommand<ConnectorStoreEntry>(async item =>
        {
            if (item?.Catalog is { } entry && item.CanInstall)
            {
                await RunAsync(async token =>
                {
                    StatusMessage = $"Downloading {item.Name}…";
                    if (!await _store.InstallAsync(_repository, entry, ApproveAccessAsync, token))
                    {
                        StatusMessage = "Connector installation canceled.";
                        return;
                    }

                    ChangeApplied(item, item.Installed == null ? "installed" : "updated");
                });
            }
        });
        ToggleCommand = new DelegateCommand<ConnectorStoreEntry>(async item =>
        {
            if (item?.Installed is { } installed && item.CanToggle)
            {
                await RunAsync(async token =>
                {
                    await _store.SetEnabledAsync(item.Id, !installed.Enabled, token);
                    ChangeApplied(item, installed.Enabled ? "disabled" : "enabled");
                });
            }
        });
        RollbackCommand = new DelegateCommand<ConnectorStoreEntry>(async item =>
        {
            if (item?.CanRollback == true)
            {
                await RunAsync(async token =>
                {
                    await _store.RollbackAsync(item.Id, token);
                    ChangeApplied(item, "restored to the previous version");
                });
            }
        });
        UninstallCommand = new DelegateCommand<ConnectorStoreEntry>(async item =>
        {
            if (item?.CanUninstall != true)
            {
                return;
            }

            await RunAsync(async token =>
            {
                var confirmation = WpfMessageBox.Show(ActiveWindow(),
                    $"Uninstall {item.Name}? Existing folder icons, saved references, and credentials will be kept.",
                    "Uninstall connector", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (confirmation != MessageBoxResult.Yes)
                {
                    return;
                }

                await _store.UninstallAsync(item.Id, token);
                ChangeApplied(item, "uninstalled");
            });
        });
        ConfigureCommand = new DelegateCommand<ConnectorStoreEntry>(item =>
        {
            if (item?.Credential is not { } credential || IsBusy)
            {
                return;
            }

            var dialog = new Views.ConnectorCredentialsWindow([credential], item.Id) { Owner = ActiveWindow() };
            if (dialog.ShowDialog() == true)
            {
                ChangeApplied(item, "credentials saved");
            }
        });
    }

    public IReadOnlyList<ConnectorStoreEntry> Entries { get; private set => SetProperty(ref field, value); } = [];
    public string StatusMessage { get; private set => SetProperty(ref field, value); } = "";
    public bool IsBusy
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(CanOperate));
            }
        }
    }
    public bool CanOperate => !IsBusy;
    public DelegateCommand<ConnectorStoreEntry> InstallCommand { get; }
    public DelegateCommand<ConnectorStoreEntry> ToggleCommand { get; }
    public DelegateCommand<ConnectorStoreEntry> RollbackCommand { get; }
    public DelegateCommand<ConnectorStoreEntry> UninstallCommand { get; }
    public DelegateCommand<ConnectorStoreEntry> ConfigureCommand { get; }

    internal bool HasLoaded { get; private set; }

    internal Task LoadAsync() => RunAsync(async token =>
    {
        HasLoaded = true;
        RefreshEntries();
        StatusMessage = "Loading connector catalog…";
        var catalog = _repository.FetchCatalogAsync(token);
        var metadata = _repository.FetchMetadataAsync(token);
        await Task.WhenAll(catalog, metadata);
        _catalog = await catalog;
        _metadata = await metadata ?? _metadata;
        token.ThrowIfCancellationRequested();
        RefreshEntries();
        StatusMessage = Entries.Count == 0 ? "No connectors in the catalog." : $"{Entries.Count} connectors";
    }, "Could not load the connector catalog. Use Refresh to try again.");

    internal void Close() => _closed.Cancel();

    private async Task RunAsync(Func<CancellationToken, Task> operation, string? failureMessage = null)
    {
        if (IsBusy || _closed.IsCancellationRequested)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await operation(_closed.Token);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // Closing the store cancels downloads and pending installs.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or HttpRequestException
                                      or InvalidDataException or InvalidOperationException)
        {
            Logger.Warn(ex, "Connector Store operation failed");
            StatusMessage = failureMessage ?? (ex is InvalidDataException
                ? ex.Message
                : "The connector operation could not be completed. Check the connection or local store and try again.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RefreshEntries()
    {
        var installed = _store.ReadInstallations().ToDictionary(item => item.Id, StringComparer.Ordinal);
        var catalog = _catalog.ToDictionary(item => item.Id, StringComparer.Ordinal);
        Entries = catalog.Keys.Union(installed.Keys, StringComparer.Ordinal)
            .Select(id => new ConnectorStoreEntry(catalog.GetValueOrDefault(id), installed.GetValueOrDefault(id),
                catalog.TryGetValue(id, out var entry) && _repository.IsCompatible(entry), _metadata.GetValueOrDefault(id)))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private void ChangeApplied(ConnectorStoreEntry item, string action)
    {
        _notifyChanged(item.Id);
        RefreshEntries();
        StatusMessage = $"{item.Name} {action}.";
    }

    internal static Task<bool> ApproveAccessAsync(DeclarativeConnectorDefinition definition, CancellationToken token) =>
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            var lines = new List<string> { $"API: {definition.ApiOrigin}" };
            lines.AddRange(definition.ArtworkOrigins.Select(origin => $"Artwork: {origin}"));
            lines.AddRange((definition.ArtworkRedirects ?? []).Select(rule =>
                $"Artwork redirect: https://{rule.Host}{rule.Path ?? rule.PathPrefix}"));
            if (definition.RequiresApiKey)
            {
                var scope = ConnectorCredentialScope.From(definition.Id, definition.ApiOrigin, definition.Auth);
                lines.Add($"API key: {scope.Placement} {scope.Name}" +
                          (string.IsNullOrEmpty(scope.ValuePrefix) ? "" : $" with prefix “{scope.ValuePrefix.TrimEnd()}”"));
            }

            var message = "Allow this connector to use the following network access?\n\n" + string.Join("\n", lines);
            return WpfMessageBox.Show(ActiveWindow(), message, $"Connector network access — {definition.DisplayName}",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }).Task;

    private static WpfWindow? ActiveWindow() => Application.Current.Windows.OfType<WpfWindow>().FirstOrDefault(window => window.IsActive)
        ?? Application.Current.MainWindow;
}

public sealed class ConnectorStoreEntry
{
    internal ConnectorStoreEntry(ConnectorCatalogEntry? catalog, ConnectorInstallation? installed, bool compatible,
        ConnectorStoreMetadata? metadata = null)
    {
        Catalog = catalog;
        Installed = installed;
        Compatible = compatible;
        Author = metadata?.Author;
        Description = metadata?.Description;
        if (installed?.Definition is { RequiresApiKey: true } definition)
        {
            Credential = new ConnectorCredentialOption(
                ConnectorCredentialScope.From(definition.Id, definition.ApiOrigin, definition.Auth),
                definition.DisplayName, definition.Auth.PortalUrl);
        }
    }

    internal ConnectorCatalogEntry? Catalog { get; }
    internal ConnectorInstallation? Installed { get; }
    internal ConnectorCredentialOption? Credential { get; }
    private bool Compatible { get; }
    public string Id => Catalog?.Id ?? Installed!.Id;
    public string Name => Installed?.Definition?.DisplayName ?? Catalog?.DisplayName ?? Id;
    public string? Author { get; }
    public string? Description { get; }
    public bool HasMetadata => Author != null;
    public string MediaKinds => Installed?.Definition is { } definition
        ? string.Join(", ", definition.MediaKinds.Select(kind => kind.DisplayName))
        : string.Join(", ", Catalog?.MediaKinds ?? []);
    public bool CanInstall => Catalog != null && Compatible && (Installed == null ||
        (Version.TryParse(Installed.Version, out var installed) && Version.Parse(Catalog.Version) > installed));
    public bool CanToggle => Installed is { Definition: not null } && (Installed.Enabled || Installed.Compatible);
    public bool CanRollback => Installed?.CanRollback == true;
    public bool CanUninstall => Installed != null;
    public bool CanConfigure => Credential != null;
    public string InstallLabel => Installed == null ? "Install" : "Update";
    public string ToggleLabel => Installed?.Enabled == true ? "Disable" : "Enable";
    public string Status
    {
        get
        {
            if (Installed == null)
            {
                return Compatible ? $"Available · {Catalog!.Version}" : $"Requires a different FoliCon version · {Catalog!.Version}";
            }

            var status = Installed.Definition == null ? "Installation unavailable" :
                !Installed.Compatible ? "Incompatible" : !Installed.Enabled ? "Disabled" :
                Credential != null && string.IsNullOrEmpty(Services.Settings.ReadConnectorKey(Credential.Scope))
                    ? "API key required" : "Enabled";
            return $"{status} · {Installed.Version}" +
                (CanInstall ? $" · Update to {Catalog!.Version}" : "");
        }
    }
}
