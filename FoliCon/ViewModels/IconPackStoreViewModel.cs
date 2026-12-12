#nullable enable

namespace FoliCon.ViewModels;

internal sealed record IconPackCard(IconPackEntry Entry, IconPackSnapshot? Offline)
{
    public string Name => Entry.Name;
    public string Author => Entry.Author;
    public string Description => Entry.Description;
    public string License => Entry.License;
    public string Availability => Offline is null ? "Available online" : "Downloaded for offline use";
    public string DownloadLabel => Offline is null ? "Download for offline use" : "Update offline copy";
}

internal sealed class IconPackStoreViewModel : BindableBase
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly IconPackStore _store;
    private readonly CancellationTokenSource _lifetime = new();
    private IconPackEntry[] _catalog = [];

    internal IconPackStoreViewModel(IconPackStore store)
    {
        _store = store;
        DownloadCommand = new DelegateCommand(async () => await DownloadAsync(), () => !IsBusy && SelectedPack != null)
            .ObservesProperty(() => IsBusy).ObservesProperty(() => SelectedPack);
    }

    public ObservableCollection<IconPackCard> Packs { get; } = [];
    public DelegateCommand DownloadCommand { get; }
    public bool HasLoaded { get; private set; }
    public bool IsBusy { get; private set => SetProperty(ref field, value); }
    public string StatusMessage { get; private set => SetProperty(ref field, value); } = string.Empty;
    public IconPackCard? SelectedPack { get; set => SetProperty(ref field, value); }

    internal async Task LoadAsync()
    {
        await RunAsync("Loading icon packs…", "Could not refresh the catalog. Downloaded packs are still available.", async token =>
        {
            RefreshPacks();
            _catalog = await _store.LoadCatalogAsync(token);
            RefreshPacks();
            HasLoaded = true;
            StatusMessage = Packs.Count == 0 ? "No icon packs available." : string.Empty;
        });
    }

    private async Task DownloadAsync()
    {
        if (SelectedPack?.Entry is not { } entry)
        {
            return;
        }
        await RunAsync("Downloading icon pack…", "Could not download the icon pack.", async token =>
        {
            await _store.DownloadOfflineAsync(entry, token);
            RefreshPacks(entry.Id);
            StatusMessage = "The icon pack is ready for offline use.";
        });
    }

    private async Task RunAsync(string pending, string failure, Func<CancellationToken, Task> action)
    {
        if (IsBusy || _lifetime.IsCancellationRequested)
        {
            return;
        }
        IsBusy = true;
        StatusMessage = pending;
        try
        {
            await action(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "{Status}", failure);
            StatusMessage = failure;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RefreshPacks(string? selectedId = null)
    {
        selectedId ??= SelectedPack?.Entry.Id;
        var offline = _store.GetOffline().ToDictionary(pack => pack.Pack.Id);
        var cards = new List<IconPackCard>();
        foreach (var entry in _catalog)
        {
            offline.Remove(entry.Id, out var pack);
            cards.Add(new IconPackCard(entry, pack));
        }
        cards.AddRange(offline.Values.Select(pack => new IconPackCard(pack.Pack, pack)));
        Packs.Clear();
        foreach (var card in cards.OrderBy(card => card.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            Packs.Add(card);
        }
        SelectedPack = Packs.FirstOrDefault(pack => pack.Entry.Id == selectedId) ?? Packs.FirstOrDefault();
    }

    internal void Close() => _lifetime.Cancel();
}
