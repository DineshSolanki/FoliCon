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

    internal sealed record AssignedIcon(ConnectorMedia Artwork, ConnectorRegistry Source)
    {
        internal Task<string> ResolveAsync(CancellationToken token) =>
            Source.PreviewPosterAsync(Artwork.Reference.ConnectorId, Artwork.Poster.FullUrl, token);
    }

    public sealed class IconPackAssignment(string folderName) : BindableBase
    {
        public string FolderName { get; } = folderName;
        internal AssignedIcon? Selection { get; private set; }
        public string IconName => Selection?.Artwork.Title ?? LangProvider.GetLang("CustomIconPackUnassigned");
        public bool HasIcon => Selection != null;
        public string? PreviewPath { get; private set => SetProperty(ref field, value); }

        internal void SetSelection(AssignedIcon? selection, string? preview = null)
        {
            Selection = selection;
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
            if (value && KeepExactOnly)
            {
                KeepExactOnly = false;
            }
            if (!SetProperty(ref field, value))
            {
                return;
            }
            RaisePropertyChanged(nameof(UseLocalIcons));
            RaisePropertyChanged(nameof(BusyContent));
            if (Directory.Exists(SelectedDirectory))
            {
                Directories = new ObservableCollection<string>(FileUtils.GetFolderNames(SelectedDirectory, value));
            }
            else
            {
                SyncIconPackAssignments();
            }
            if (value)
            {
                _ = LoadIconPacksAsync();
            }
        }
    }

    public bool UseLocalIcons => !UseIconPacks;
    public ObservableCollection<IconPackChoice> IconPackChoices { get; } = [];
    public bool CanRetryIconPacks => IconPackChoices.Count == 0 || _iconPackConnectors.IconPacksPartiallyLoaded;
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
        ClearPackIcon = new DelegateCommand<IconPackAssignment>(assignment => assignment?.SetSelection(null));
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
        if (!CanRetryIconPacks)
        {
            return;
        }
        await RunPackOperationAsync(LangProvider.GetLang("StoreIconPacksLoading"), LangProvider.GetLang("CustomIconPackLoadFailed"), async token =>
        {
            _iconPackConnectors.LoadLocalDefinitions();
            await _iconPackConnectors.LoadIconPacksAsync(IconPackStore.ForCurrentUser(), token,
                Services.Settings.ReadStoreRepositories());
            token.ThrowIfCancellationRequested();
            var selectedId = SelectedIconPack?.Id;
            IconPackChoices.Clear();
            foreach (var provider in _iconPackConnectors.GetSearchProviders(IconPackConnector.Kind))
            {
                IconPackChoices.Add(new IconPackChoice(provider.Id, provider.Name));
            }
            SelectedIconPack = IconPackChoices.FirstOrDefault(choice => choice.Id == selectedId) ?? IconPackChoices.FirstOrDefault();
            RaisePropertyChanged(nameof(CanRetryIconPacks));
            IconPackStatus = GetIconPackLoadStatus();
        });
    }

    private string GetIconPackLoadStatus()
    {
        if (_iconPackConnectors.IconPacksPartiallyLoaded)
        {
            return LangProvider.GetLang("CustomIconPackPartialLoad");
        }
        return SelectedIconPack == null ? LangProvider.GetLang("StoreIconPacksEmpty") : string.Empty;
    }

    private async Task MatchIconPacksAsync()
    {
        if (SelectedIconPack is not { } pack)
        {
            return;
        }
        if (IconPackAssignments.Count == 0)
        {
            IconPackStatus = LangProvider.GetLang("CustomIconPackChooseParent");
            return;
        }

        var unmatched = IconPackAssignments.Where(item => !item.HasIcon).ToArray();
        var workflow = _iconPackConnectors.CaptureWorkflow();
        await RunPackOperationAsync(LangProvider.GetLang("CustomIconPackMatching"),
            LangProvider.GetLang("CustomIconPackMatchFailed"), async token =>
        {
            var added = 0;
            foreach (var row in unmatched)
            {
                token.ThrowIfCancellationRequested();
                var found = await workflow.SearchAsync(IconPackConnector.Kind,
                    new ParsedTitle(row.FolderName, IdType.None, "", 0), pack.Id, token);
                if (found.Status is not (ConnectorSearchStatus.Found or ConnectorSearchStatus.Empty))
                {
                    IconPackStatus = PosterSearchStatusMessage.Get(found, row.FolderName, _iconPackConnectors);
                    return;
                }
                added += await AssignExactMatchAsync(row, found, workflow, token);
                Index++;
                if (Index % 32 == 0)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
            }

            var assigned = IconPackAssignments.Count(item => item.HasIcon);
            IconPackStatus = added == 0
                ? LangProvider.GetLang("CustomIconPackMatchNone").Format(assigned, IconPackAssignments.Count)
                : LangProvider.GetLang("CustomIconPackMatchCount").Format(added, assigned, IconPackAssignments.Count);
        }, unmatched.Length);
    }

    private static async Task<int> AssignExactMatchAsync(IconPackAssignment row, ConnectorSearchResult results,
        ConnectorRegistry workflow, CancellationToken token)
    {
        if (results.NextPage != null)
        {
            return 0;
        }

        var normalized = IconPackConnector.Normalize(row.FolderName);
        var exact = results.Items.Where(item => item.Poster != null && IconPackConnector.IsExact(item, normalized))
            .Take(2).ToArray();
        if (exact.Length != 1)
        {
            return 0;
        }

        await AssignAsync(row, exact[0], workflow, token);
        return 1;
    }

    private async Task ChoosePackIconAsync(IconPackAssignment? row)
    {
        if (row == null || SelectedIconPack is not { } pack || _dialogService == null || IsBusy || _isChoosingPackIcon)
        {
            return;
        }
        var parent = SelectedDirectory!;
        var folder = Path.Combine(parent, row.FolderName);
        var workflow = _iconPackConnectors.CaptureWorkflow();
        _isChoosingPackIcon = true;
        try
        {
            var initialSearch = workflow.IsIconPack(pack.Id) ? row.Selection?.Artwork.Title ?? row.FolderName : "";
            Task<ConnectorSearchResult> SearchAsync(string query) =>
                workflow.SearchAsync(IconPackConnector.Kind, new ParsedTitle(query, IdType.None, "", 0), pack.Id,
                    CancellationToken.None);

            var results = await SearchAsync(initialSearch);
            if (initialSearch.Length > 0 && results.Status == ConnectorSearchStatus.Empty && results.NextPage == null)
            {
                initialSearch = "";
                results = await SearchAsync(initialSearch);
            }
            if (!IsPickerTargetCurrent(row, parent))
            {
                return;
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
            if (selection?.ConnectorMedia is not { } artwork || !IsPickerTargetCurrent(row, parent))
            {
                return;
            }

            var status = LangProvider.GetLang("CustomIconPackAssigned").Format(artwork.Title, row.FolderName);
            if (File.Exists(selection.Poster))
            {
                row.SetSelection(new AssignedIcon(artwork, workflow), selection.Poster);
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

    private bool IsPickerTargetCurrent(IconPackAssignment row, string parent) =>
        _isChoosingPackIcon && UseIconPacks && string.Equals(SelectedDirectory, parent, StringComparison.OrdinalIgnoreCase) &&
        IconPackAssignments.Contains(row);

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
        row.SetSelection(new AssignedIcon(artwork, connectors), preview);
    }

    private async Task ApplyIconPacksAsync()
    {
        var assignments = IconPackAssignments.Where(row => row.HasIcon)
            .Select(row => (Folder: Path.Combine(SelectedDirectory!, row.FolderName), Icon: row.Selection!)).ToArray();
        if (assignments.Length == 0)
        {
            IconPackStatus = LangProvider.GetLang("CustomIconPackAssignBeforeApply");
            return;
        }

        var applied = new List<FolderIconAssignment>();
        try
        {
            await RunPackOperationAsync(LangProvider.GetLang("CustomIconPackApplying"),
                LangProvider.GetLang("CustomIconPackApplyFailed"), async token =>
            {
                var failures = 0;
                foreach (var (folder, icon) in assignments)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var png = await icon.ResolveAsync(token);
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
                IconPackStatus = failures == 0
                    ? LangProvider.GetLang("CustomIconPackApplied").Format(applied.Count)
                    : LangProvider.GetLang("CustomIconPackAppliedPartial").Format(applied.Count, failures);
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
        await RunPackOperationAsync(LangProvider.GetLang("CustomIconPackUndoing"),
            LangProvider.GetLang("CustomIconPackUndoFailed"), async token =>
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
            IconPackStatus = _iconPackUndo.Count == 0
                ? LangProvider.GetLang("CustomIconPackRestored").Format(undone)
                : LangProvider.GetLang("CustomIconPackRestoredPartial").Format(undone, _iconPackUndo.Count);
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
            IconPackStatus = LangProvider.GetLang("CustomIconPackCanceled");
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
