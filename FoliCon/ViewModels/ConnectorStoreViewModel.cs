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
    private readonly CancellationToken _lifetime;
    private IReadOnlyList<ConnectorCatalogEntry> _catalog = [];

    internal ConnectorStoreViewModel(ConnectorRepository repository, ConnectorStore store, Action<string> notifyChanged)
    {
        _repository = repository;
        _store = store;
        _notifyChanged = notifyChanged;
        _lifetime = _closed.Token;
        InstallCommand = new DelegateCommand<ConnectorStoreEntry>(Install);
        ToggleCommand = new DelegateCommand<ConnectorStoreEntry>(Toggle);
        RollbackCommand = new DelegateCommand<ConnectorStoreEntry>(Rollback);
        UninstallCommand = new DelegateCommand<ConnectorStoreEntry>(Uninstall);
        ConfigureCommand = new DelegateCommand<ConnectorStoreEntry>(Configure);
    }

    private async void Install(ConnectorStoreEntry? item)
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
    }

    private async void Toggle(ConnectorStoreEntry? item)
    {
        if (item?.Installed is { } installed && item.CanToggle)
        {
            await RunAsync(async token =>
            {
                await _store.SetEnabledAsync(item.Id, !installed.Enabled, token);
                ChangeApplied(item, installed.Enabled ? "disabled" : "enabled");
            });
        }
    }

    private async void Rollback(ConnectorStoreEntry? item)
    {
        if (item?.CanRollback == true)
        {
            await RunAsync(async token =>
            {
                await _store.RollbackAsync(item.Id, token);
                ChangeApplied(item, "restored to the previous version");
            });
        }
    }

    private async void Uninstall(ConnectorStoreEntry? item)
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
    }

    private void Configure(ConnectorStoreEntry? item)
    {
        if (item?.Credential is not { } credential || IsBusy)
        {
            return;
        }

        var dialog = new ConnectorCredentialsWindow([credential], item.Id) { Owner = ActiveWindow() };
        if (dialog.ShowDialog() == true)
        {
            ChangeApplied(item, "credentials saved");
        }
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
        _catalog = await _repository.FetchCatalogAsync(token);
        token.ThrowIfCancellationRequested();
        RefreshEntries();
        StatusMessage = Entries.Count == 0 ? "No connectors in the catalog." : $"{Entries.Count} connectors";
    }, "Could not load the connector catalog. Use Refresh to try again.");

    internal void Close()
    {
        if (_lifetime.IsCancellationRequested)
        {
            return;
        }

        _closed.Cancel();
        if (!IsBusy)
        {
            _closed.Dispose();
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation, string? failureMessage = null)
    {
        if (IsBusy || _lifetime.IsCancellationRequested)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await operation(_lifetime);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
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
            if (_lifetime.IsCancellationRequested)
            {
                _closed.Dispose();
            }
            IsBusy = false;
        }
    }

    internal void RefreshEntries()
    {
        var installed = _store.ReadInstallations().ToDictionary(item => item.Id, StringComparer.Ordinal);
        var catalog = _catalog
            .Where(item => installed.GetValueOrDefault(item.Id)?.IsFromRepository(_repository.SourceRepository) != false)
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        Entries =
        [
            .. catalog.Keys.Union(installed.Keys, StringComparer.Ordinal)
                .Select(id => new ConnectorStoreEntry(catalog.GetValueOrDefault(id), installed.GetValueOrDefault(id),
                    catalog.TryGetValue(id, out var entry) && _repository.IsCompatible(entry)))
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        ];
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
            List<string> lines =
            [
                $"API: {definition.ApiOrigin}",
                .. definition.ArtworkOrigins.Select(origin => $"Artwork: {origin}"),
                .. (definition.ArtworkRedirects ?? []).Select(rule =>
                    $"Artwork redirect: https://{rule.Host}{rule.Path ?? rule.PathPrefix}")
            ];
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
    internal ConnectorStoreEntry(ConnectorCatalogEntry? catalog, ConnectorInstallation? installed, bool compatible)
    {
        Catalog = catalog;
        Installed = installed;
        Compatible = compatible;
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
    public string? Author => Catalog?.Author;
    public string? Description => Catalog?.Description;
    public bool HasMetadata => Author != null || Description != null;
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

            var status = Installed switch
            {
                { Definition: null } => "Installation unavailable",
                { Compatible: false } => "Incompatible",
                { Enabled: false } => "Disabled",
                _ when Credential != null && string.IsNullOrEmpty(Services.Settings.ReadConnectorKey(Credential.Scope)) => "API key required",
                _ => "Enabled"
            };
            return $"{status} · {Installed.Version}" +
                (CanInstall ? $" · Update to {Catalog!.Version}" : "");
        }
    }
}
