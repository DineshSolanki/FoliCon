#nullable enable

namespace FoliCon.ViewModels;

internal sealed record IconPackCard(IconPackEntry Entry, IconPackSnapshot? Offline)
{
    public string Name => Entry.Name;
    public string Author => Entry.Author;
    public string Description => Entry.Description;
    public string License => Entry.License;
    public string Availability => LangProvider.GetLang(Offline is null ? "StoreIconPackAvailableOnline" : "StoreIconPackAvailableOffline");
    public string DownloadLabel => LangProvider.GetLang(Offline is null ? "StoreRepositoriesDownload" : "StoreIconPackUpdateOffline");
}

internal sealed class IconPackStoreViewModel : BindableBase
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly IconPackStore _store;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _closed;
    private IconPackEntry[] _catalog = [];
    private IReadOnlyList<IconPackSnapshot> _offline = [];

    internal IconPackStoreViewModel(IconPackStore store)
    {
        _store = store;
        _closed = _lifetime.Token;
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
        await RunAsync("StoreIconPacksLoading", "StoreIconPacksLoadFailed", async token =>
        {
            var catalogRequest = _store.LoadCatalogAsync(token);
            try
            {
                _offline = await Task.Run(_store.GetOffline, token);
                if (_offline.Count > 0)
                {
                    RefreshPacks();
                }
            }
            catch (Exception ex) when (IconPackStore.Recoverable(ex, CancellationToken.None))
            {
                Logger.Debug(ex, "Could not read offline icon packs");
            }
            _catalog = await catalogRequest;
            token.ThrowIfCancellationRequested();
            RefreshPacks();
            HasLoaded = true;
            StatusMessage = Packs.Count == 0 ? LangProvider.GetLang("StoreIconPacksEmpty") : string.Empty;
        });
    }

    private async Task DownloadAsync()
    {
        if (SelectedPack?.Entry is not { } entry)
        {
            return;
        }
        await RunAsync("StoreRepositoriesDownloading", "StoreRepositoriesDownloadFailed", async token =>
        {
            await _store.DownloadOfflineAsync(entry, token);
            _offline = await Task.Run(_store.GetOffline, token);
            token.ThrowIfCancellationRequested();
            RefreshPacks(entry.Id);
            StatusMessage = LangProvider.GetLang("StoreRepositoriesDownloaded");
        });
    }

    private async Task RunAsync(string pendingKey, string failureKey, Func<CancellationToken, Task> action)
    {
        if (IsBusy || _closed.IsCancellationRequested)
        {
            return;
        }
        IsBusy = true;
        StatusMessage = LangProvider.GetLang(pendingKey);
        try
        {
            await action(_closed);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // Closing the Store cancels pending loads and downloads.
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Icon Pack Store operation failed ({StatusKey})", failureKey);
            StatusMessage = LangProvider.GetLang(failureKey);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RefreshPacks(string? selectedId = null)
    {
        selectedId ??= SelectedPack?.Entry.Id;
        var offline = _offline.ToDictionary(pack => pack.Pack.Id);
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

    internal void Close()
    {
        if (!_closed.IsCancellationRequested)
        {
            try { _lifetime.Cancel(); }
            finally { _lifetime.Dispose(); }
        }
    }
}
