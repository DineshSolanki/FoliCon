#nullable enable

using FoliCon.Modules.Connectors;
using FoliCon.Modules.Media;

namespace FoliCon.ViewModels;

public partial class CustomIconControlViewModel
{
    private readonly ConnectorRegistry _iconPackConnectors = new();
    private readonly List<FolderIconAssignment> _iconPackUndo = [];
    private bool _isChoosingPackIcon;

    public sealed record IconPackChoice(string Id, string Name);

    public sealed class IconPackAssignment(string folderName) : BindableBase
    {
        public string FolderName { get; } = folderName;
        internal ConnectorMedia? Artwork { get; private set; }
        public string IconName => Artwork?.Title ?? "No icon assigned";
        public bool HasIcon => Artwork != null;
        public string? PreviewPath { get; private set => SetProperty(ref field, value); }

        internal void SetArtwork(ConnectorMedia? artwork, string? preview = null)
        {
            Artwork = artwork;
            PreviewPath = preview;
            RaisePropertyChanged(nameof(IconName));
            RaisePropertyChanged(nameof(HasIcon));
        }
    }

    public bool UseIconPacks
    {
        get;
        set
        {
            if (!SetProperty(ref field, value))
            {
                return;
            }
            RaisePropertyChanged(nameof(UseLocalIcons));
            RaisePropertyChanged(nameof(BusyContent));
            if (value)
            {
                KeepExactOnly = false;
                SyncIconPackAssignments();
                _ = LoadIconPacksAsync();
            }
        }
    }

    public bool UseLocalIcons => !UseIconPacks;
    public ObservableCollection<IconPackChoice> IconPackChoices { get; } = [];
    public ObservableCollection<IconPackAssignment> IconPackAssignments { get; } = [];
    public IconPackChoice? SelectedIconPack { get; set => SetProperty(ref field, value); }
    public string IconPackStatus
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(BusyContent));
            }
        }
    } = string.Empty;
    public DelegateCommand LoadIconPacks { get; private set; } = null!;
    public DelegateCommand MatchIconPacks { get; private set; } = null!;
    public DelegateCommand<IconPackAssignment> ChoosePackIcon { get; private set; } = null!;
    public DelegateCommand<IconPackAssignment> ClearPackIcon { get; private set; } = null!;

    private void InitializeIconPackCommands()
    {
        LoadIconPacks = new DelegateCommand(async () => await LoadIconPacksAsync());
        MatchIconPacks = new DelegateCommand(async () => await MatchIconPacksAsync(), () => SelectedIconPack != null)
            .ObservesProperty(() => SelectedIconPack);
        ChoosePackIcon = new DelegateCommand<IconPackAssignment>(async assignment => await ChoosePackIconAsync(assignment),
            assignment => assignment != null && SelectedIconPack != null).ObservesProperty(() => SelectedIconPack);
        ClearPackIcon = new DelegateCommand<IconPackAssignment>(assignment => assignment?.SetArtwork(null));
    }

    private void FoldersChanged(object? sender, NotifyCollectionChangedEventArgs args) => SyncIconPackAssignments();

    private void SyncIconPackAssignments()
    {
        if (!UseIconPacks)
        {
            return;
        }

        var old = IconPackAssignments.ToDictionary(assignment => assignment.FolderName, StringComparer.Ordinal);
        IconPackAssignments.Clear();
        foreach (var folder in Directories)
        {
            IconPackAssignments.Add(old.GetValueOrDefault(folder) ?? new IconPackAssignment(folder));
        }
    }

    private async Task LoadIconPacksAsync()
    {
        if (IconPackChoices.Count > 0)
        {
            return;
        }
        await RunPackOperationAsync(LangProvider.GetLang("StoreIconPacksLoading"), LangProvider.GetLang("CustomIconPackLoadFailed"), async token =>
        {
            _iconPackConnectors.LoadLocalDefinitions();
            await _iconPackConnectors.LoadIconPacksAsync(IconPackStore.ForCurrentUser(), token,
                Services.Settings.ReadStoreRepositories());
            token.ThrowIfCancellationRequested();
            foreach (var provider in _iconPackConnectors.GetSearchProviders(IconPackConnector.Kind))
            {
                IconPackChoices.Add(new IconPackChoice(provider.Id, provider.Name));
            }
            SelectedIconPack = IconPackChoices.FirstOrDefault();
            IconPackStatus = SelectedIconPack != null ? string.Empty : LangProvider.GetLang("StoreIconPacksEmpty");
        });
    }

    private async Task MatchIconPacksAsync()
    {
        if (SelectedIconPack is not { } pack)
        {
            return;
        }
        if (IconPackAssignments.Count == 0)
        {
            IconPackStatus = "Choose a parent folder first.";
            return;
        }

        var unmatched = IconPackAssignments.Where(item => !item.HasIcon).ToArray();
        await RunPackOperationAsync("Matching folder names…", "Could not finish matching folder names.", async token =>
        {
            var added = 0;
            foreach (var row in unmatched)
            {
                token.ThrowIfCancellationRequested();
                var found = await SearchPackAsync(row.FolderName, pack.Id, token);
                if (found.Status == ConnectorSearchStatus.RateLimited)
                {
                    IconPackStatus = $"{pack.Name} is rate limiting searches. {added} folders matched so far.";
                    return;
                }
                added += await AssignExactMatchAsync(row, found.Items, token);
                Index++;
                if (Index % 32 == 0)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
            }

            var assigned = IconPackAssignments.Count(item => item.HasIcon);
            IconPackStatus = added == 0 ? $"{assigned} of {IconPackAssignments.Count} folders assigned. Choose an icon for any remaining folder." :
                $"Matched {added} folders. {assigned} of {IconPackAssignments.Count} assigned.";
        }, unmatched.Length);
    }

    private async Task<int> AssignExactMatchAsync(IconPackAssignment row, IReadOnlyList<ConnectorMedia> items, CancellationToken token)
    {
        var normalized = IconPackConnector.Normalize(row.FolderName);
        var exact = items.Where(item => item.Poster != null && IconPackConnector.IsExact(item, normalized))
            .Take(2).ToArray();
        if (exact.Length != 1)
        {
            return 0;
        }

        await AssignAsync(row, exact[0], _iconPackConnectors, token);
        return 1;
    }

    private async Task ChoosePackIconAsync(IconPackAssignment? row)
    {
        if (row == null || SelectedIconPack is not { } pack || _dialogService == null || IsBusy || _isChoosingPackIcon)
        {
            return;
        }
        var folder = Path.Combine(SelectedDirectory!, row.FolderName);
        var workflow = _iconPackConnectors.CaptureWorkflow();
        _isChoosingPackIcon = true;
        try
        {
            var initialSearch = workflow.IsIconPack(pack.Id) ? row.Artwork?.Title ?? row.FolderName : "";
            Task<ConnectorSearchResult> SearchAsync(string query) =>
                workflow.SearchAsync(IconPackConnector.Kind, new ParsedTitle(query, IdType.None, "", 0), pack.Id,
                    CancellationToken.None);

            var results = await SearchAsync(initialSearch);
            if (initialSearch.Length > 0 && results.Status == ConnectorSearchStatus.Empty && results.NextPage == null)
            {
                initialSearch = "";
                results = await SearchAsync(initialSearch);
            }
            var completion = new TaskCompletionSource<ListItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ListItem? chosen = null;
            _dialogService.ShowSearchResult(new SearchResultDialogParams
            {
                SearchMode = IconPackConnector.Kind,
                SearchProviderId = pack.Id,
                Query = row.FolderName,
                InitialSearchText = initialSearch,
                FolderPath = folder,
                Connectors = workflow,
                SearchResult = results,
                IsAssignmentPicker = true,
                PickPoster = (item, _) => chosen = item,
                CallBack = result => completion.TrySetResult(result.Result == ButtonResult.OK ? chosen : null)
            });
            var selection = await completion.Task;
            if (selection?.ConnectorMedia is not { } artwork)
            {
                return;
            }

            var status = LangProvider.GetLang("CustomIconPackAssigned").Format(artwork.Title, row.FolderName);
            if (File.Exists(selection.Poster))
            {
                row.SetArtwork(artwork, selection.Poster);
                IconPackStatus = status;
            }
            else
            {
                await RunPackOperationAsync(LangProvider.GetLang("CustomIconPackPreviewLoading"),
                    LangProvider.GetLang("CustomIconPackChooseFailed"), async token =>
                {
                    await AssignAsync(row, artwork, workflow, token);
                    IconPackStatus = status;
                });
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not choose the folder icon");
            IconPackStatus = LangProvider.GetLang("CustomIconPackChooseFailed");
        }
        finally
        {
            _isChoosingPackIcon = false;
        }
    }

    private Task<ConnectorSearchResult> SearchPackAsync(string query, string packId, CancellationToken token) =>
        _iconPackConnectors.SearchAsync(IconPackConnector.Kind, new ParsedTitle(query, IdType.None, "", 0), packId, token);

    private static async Task AssignAsync(IconPackAssignment row, ConnectorMedia artwork,
        ConnectorRegistry connectors, CancellationToken token)
    {
        string? preview = null;
        try
        {
            preview = await connectors.PreviewPosterAsync(artwork.Reference.ConnectorId,
                artwork.Poster.PreviewSourceUrl ?? artwork.Poster.FullUrl, token);
        }
        catch (Exception ex) when (IconPackStore.Recoverable(ex, token))
        {
            Logger.Debug(ex, "Could not load the preview for {Icon}", artwork.Title);
        }
        token.ThrowIfCancellationRequested();
        row.SetArtwork(artwork, preview);
    }

    private async Task ApplyIconPacksAsync()
    {
        var assignments = IconPackAssignments.Where(row => row.HasIcon)
            .Select(row => (Folder: Path.Combine(SelectedDirectory!, row.FolderName), Artwork: row.Artwork!)).ToArray();
        if (assignments.Length == 0)
        {
            IconPackStatus = "Assign at least one icon before applying.";
            return;
        }

        var applied = new List<FolderIconAssignment>();
        var workflow = _iconPackConnectors.CaptureWorkflow();
        try
        {
            await RunPackOperationAsync("Applying icon pack assignments…", "Could not finish applying icon pack assignments.", async token =>
            {
                var failures = 0;
                foreach (var (folder, artwork) in assignments)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var png = await workflow.PreviewPosterAsync(artwork.Reference.ConnectorId, artwork.Poster.FullUrl, token);
                        var change = await Task.Run(() => FolderIconAssignment.Apply(folder, png), token);
                        applied.Add(change);
                    }
                    catch (Exception ex) when (IconPackStore.Recoverable(ex, token) ||
                                                  ex is ExternalException or ArgumentException)
                    {
                        failures++;
                        Logger.Warn(ex, "Could not apply an icon pack icon to {Folder}", folder);
                    }
                    Index++;
                }
                IconPackStatus = failures == 0 ? $"Applied {applied.Count} folder icons." :
                    $"Applied {applied.Count} folder icons. {failures} could not be applied.";
            }, assignments.Length);
        }
        finally
        {
            if (applied.Count > 0)
            {
                _undoDirectories.Clear();
                _iconPackUndo.Clear();
                _iconPackUndo.AddRange(applied);
                IsUndoEnable = true;
            }
        }
    }

    private async Task UndoIconPacksAsync()
    {
        var undone = 0;
        await RunPackOperationAsync("Undoing icon pack assignments…", "Could not finish undoing icon pack assignments.", async token =>
        {
            foreach (var change in _iconPackUndo.ToArray())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await Task.Run(change.Undo, token);
                    _iconPackUndo.Remove(change);
                    undone++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Warn(ex, "Could not undo the icon assignment for {Folder}", change.Folder);
                }
                Index++;
            }
            IconPackStatus = _iconPackUndo.Count == 0 ? $"Restored {undone} folders." :
                $"Restored {undone} folders. {_iconPackUndo.Count} could not be restored.";
        }, _iconPackUndo.Count);
        IsUndoEnable = _iconPackUndo.Count > 0;
    }

    private async Task RunPackOperationAsync(string pending, string failure, Func<CancellationToken, Task> action, int total = 0)
    {
        if (IsBusy)
        {
            return;
        }
        ResetState();
        var token = _cancellationTokenSource!.Token;
        Index = 0;
        TotalIcons = total;
        IconPackStatus = pending;
        IsBusy = true;
        try
        {
            await action(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            IconPackStatus = "Canceled.";
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "{Status}", failure);
            IconPackStatus = failure;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
