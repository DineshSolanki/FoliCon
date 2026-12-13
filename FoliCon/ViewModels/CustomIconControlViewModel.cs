// ReSharper disable SwitchStatementMissingSomeEnumCasesNoDefault

using FoliCon.Modules.Media;

namespace FoliCon.ViewModels;

[Localizable(false)]
[SuppressMessage("Performance", "CA1822:Mark members as static",
    Justification = "XAML data binding requires instance properties.")]
[SuppressMessage("Sonar", "S2325:Methods and properties that don't access instance data should be static",
    Justification = "XAML data binding requires instance properties.")]
public partial class CustomIconControlViewModel : BindableBase, IDialogAware, IFileDragDropTarget
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private readonly IDialogService _dialogService;

    public IDropTarget ReOrderDropHandler { get; } = new ReOrderDropHandler();
    private string _selectedDirectory;
    private string _selectedIconsDirectory;
    public string Title => Lang.CustomIconSetter;

    private ObservableCollection<string> _undoDirectories = [];
    private ObservableCollection<string> _backupDirectories = [];
    private ObservableCollection<string> _backupIcons = [];
    private CancellationTokenSource _cancellationTokenSource;

    public bool KeepExactOnly
    {
        get;
        set
        {
            SetProperty(ref field, value);
            if (value)
            {
                RemoveNotMatching();
            }
            else
            {
                RestoreCollections();
            }
        }
    }

    public bool IsBusy
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(CanEdit));
            }
        }
    }

    public bool CanEdit => !IsBusy;

    public bool IsUndoEnable
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string SelectedDirectory
    {
        get => _selectedDirectory;
        set
        {
            if (!string.Equals(_selectedDirectory, value, StringComparison.Ordinal))
            {
                IconPackAssignments.Clear();
            }
            SetProperty(ref _selectedDirectory, value);
            KeepExactOnly = false;
            if (string.IsNullOrEmpty(value) || !Directory.Exists(value))
            {
                Directories.Clear();
                return;
            }

            Directories = new ObservableCollection<string>(FileUtils.GetFolderNames(value, UseIconPacks));
        }
    }

    public string SelectedIconsDirectory
    {
        get => _selectedIconsDirectory;
        set
        {
            SetProperty(ref _selectedIconsDirectory, value);
            Logger.Debug("Selecting PNG and ICO files from {Value}", value);
            KeepExactOnly = false;
            Icons.Clear();
            if (!string.IsNullOrEmpty(value) && Directory.Exists(value))
            {
                foreach (var file in FileUtils.GetFileNamesFromFolder(value).Where(FileUtils.IsPngOrIco))
                {
                    Icons.Add(file);
                }
            }
        }
    }

    public string SelectedDirectoryName => string.IsNullOrEmpty(SelectedDirectory) ? null : Path.GetFileName(SelectedDirectory);
    public string SelectedIconsDirectoryName => string.IsNullOrEmpty(SelectedIconsDirectory) ? null : Path.GetFileName(SelectedIconsDirectory);

    public ObservableCollection<string> Directories
    {
        get;
        private set
        {
            if (field != null)
            {
                field.CollectionChanged -= FoldersChanged;
            }
            SetProperty(ref field, value);
            value.CollectionChanged += FoldersChanged;
            SyncIconPackAssignments();
        }
    }

    public ObservableCollection<string> Icons
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public int Index
    {
        get;
        set => SetProperty(ref field, value);
    }

    public int TotalIcons
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                RaisePropertyChanged(nameof(HasProgressTotal));
                RaisePropertyChanged(nameof(IsProgressIndeterminate));
            }
        }
    }

    public bool HasProgressTotal => TotalIcons > 0;
    public bool IsProgressIndeterminate => !HasProgressTotal;

    public bool StopSearch
    {
        get;
        set => SetProperty(ref field, value);
    }

    #region Declare Delegates

    public DelegateCommand LoadDirectory { get; set; }
    public DelegateCommand LoadIcons { get; set; }
    public DelegateCommand Apply { get; set; }
    public DelegateCommand UndoIcons { get; set; }
    public DelegateCommand ClearFoldersCommand { get; }
    public DelegateCommand ClearIconsCommand { get; }
    public DelegateCommand<dynamic> KeyPressFolderList { get; set; }
    public DelegateCommand<dynamic> KeyPressIconsList { get; set; }
    public DelegateCommand StopSearchCommand { get; set; }
    public string BusyContent => UseIconPacks ? IconPackStatus : Lang.CreatingIcons;

    #endregion


    public CustomIconControlViewModel(IDialogService dialogService = null)
    {
        _dialogService = dialogService;
        Directories = [];
        Icons = [];
        LoadDirectory = new DelegateCommand(LoadDirectoryMethod);
        StopSearchCommand = new DelegateCommand(() =>
        {
            StopSearch = true;
            _cancellationTokenSource?.Cancel();
        });
        LoadIcons = new DelegateCommand(LoadIconsMethod);
        ClearFoldersCommand = new DelegateCommand(ClearFoldersMethod);
        ClearIconsCommand = new DelegateCommand(ClearIconsMethod);
        Apply = new DelegateCommand(async () => await StartProcessingAsync());
        UndoIcons = new DelegateCommand(UndoCreatedIcons);
        KeyPressFolderList = new DelegateCommand<dynamic>(FolderListKeyPress);
        KeyPressIconsList = new DelegateCommand<dynamic>(IconsListKeyPress);
        InitializeIconPackCommands();
    }

    private void ClearFoldersMethod()
    {
        KeepExactOnly = false;
        _backupDirectories.Clear();
        Directories.Clear();
        IconPackAssignments.Clear();
        _selectedDirectory = null;
        RaisePropertyChanged(nameof(SelectedDirectory));
        RaisePropertyChanged(nameof(SelectedDirectoryName));
    }

    private void ClearIconsMethod()
    {
        KeepExactOnly = false;
        _backupIcons.Clear();
        Icons.Clear();
        _selectedIconsDirectory = null;
        RaisePropertyChanged(nameof(SelectedIconsDirectory));
        RaisePropertyChanged(nameof(SelectedIconsDirectoryName));
    }

    private async void UndoCreatedIcons()
    {
        if (IsBusy)
        {
            return;
        }
        if (_iconPackUndo.Count > 0)
        {
            await UndoIconPacksAsync();
            return;
        }

        Logger.Debug("Deleting created icons from {Count} folders", _undoDirectories.Count);
        if (_undoDirectories.Count == 0)
        {
            return;
        }

        foreach (var folder in _undoDirectories)
        {
            FileUtils.DeleteIconsFromFolder(folder);
        }

        var info = new GrowlInfo
        {
            Message = Lang.UndoSuccessful,
            ShowDateTime = false,
            StaysOpen = false
        };
        Growl.SuccessGlobal(info);
        await ProcessUtils.RefreshIconCacheAsync();
        SHChangeNotify(SHCNE.SHCNE_ASSOCCHANGED, SHCNF.SHCNF_IDLIST | SHCNF.SHCNF_FLUSHNOWAIT
            , Directory.GetParent(_undoDirectories[0])?.FullName);

        IsUndoEnable = false;
    }

    private void LoadDirectoryMethod()
    {
        var folderBrowserDialog = DialogUtils.NewFolderBrowserDialog(Lang.SelectFolder);
        var dialogResult = folderBrowserDialog.ShowDialog();
        if (dialogResult != null && (bool)!dialogResult)
        {
            return;
        }

        _backupDirectories.Clear();
        SelectedDirectory = folderBrowserDialog.SelectedPath;
        Logger.Debug("Selected directory: {SelectedDirectory}", SelectedDirectory);
    }

    private void LoadIconsMethod()
    {
        var folderBrowserDialog = DialogUtils.NewFolderBrowserDialog(Lang.SelectIconsDirectory);
        var dialogResult = folderBrowserDialog.ShowDialog();
        if (dialogResult != null && (bool)!dialogResult)
        {
            return;
        }

        _backupIcons.Clear();
        SelectedIconsDirectory = folderBrowserDialog.SelectedPath;
        Logger.Debug("Selected icons directory: {SelectedIconsDirectory}", SelectedIconsDirectory);
    }

    #region DialogMethods

    public DialogCloseListener RequestClose { get; }

    protected virtual void CloseDialog(string parameter)
    {
        var result = parameter?.ToLower(CultureInfo.InvariantCulture) switch
        {
            "true" => ButtonResult.OK,
            "false" => ButtonResult.Cancel,
            _ => ButtonResult.None
        };

        RequestClose.Invoke(result);
    }

    public virtual bool CanCloseDialog() => true;

    public virtual void OnDialogClosed()
    {
        _isChoosingPackIcon = false;
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;
    }

    public virtual void OnDialogOpened(IDialogParameters parameters)
    {
    }

    #endregion DialogMethods

    private async Task StartProcessingAsync()
    {
        if (IsBusy)
        {
            return;
        }

        Logger.Debug("Directories count: {Count}, Icons count: {IconCount}", Directories.Count, Icons.Count);
        if (Directories.Count <= 0 || SelectedDirectory is null)
        {
            Logger.Warn("No folders to process");
            ThemedMessageWindow.Present(Lang.NoFoldersToProcess, Lang.NoFolderOrIconAlready);
            return;
        }

        if (UseIconPacks)
        {
            await ApplyIconPacksAsync();
            return;
        }

        if (Icons.Count <= 0 || SelectedIconsDirectory is null)
        {
            ThemedMessageWindow.Present(Lang.NoIconsToApply, Lang.NoIconsSelected);
            return;
        }

        ResetState();
        _iconPackUndo.Clear();
        IsUndoEnable = false;
        _undoDirectories.Clear();
        Index = 0;
        TotalIcons = Icons.Count;
        IsBusy = true;

        var directories = Directories.ToList();
        var icons = Icons.ToList();
        var selectedDirectory = SelectedDirectory;
        var selectedIconsDirectory = SelectedIconsDirectory;
        var progress = new Progress<int>(value => Index = value);
        var token = _cancellationTokenSource?.Token ?? CancellationToken.None;
        var changedFolders = new List<string>();

        int iconProcessedCount;
        try
        {
            iconProcessedCount = await Task.Run(
                () => MakeIcons(directories, icons, selectedDirectory, selectedIconsDirectory, progress, changedFolders, token),
                token);
        }
        catch (OperationCanceledException ex)
        {
            Logger.Warn(ex, "Icon generation canceled by user");
            RecordUndoDirectories(changedFolders);
            return;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to generate custom icons");
            RecordUndoDirectories(changedFolders);
            ThemedMessageWindow.Present(Lang.CreatingIcons, ex.Message);
            return;
        }
        finally
        {
            IsBusy = false;
        }

        if (StopSearch || token.IsCancellationRequested)
        {
            Logger.Warn("Icon generation stopped by user");
            RecordUndoDirectories(changedFolders);
            return;
        }

        var info = new GrowlInfo
        {
            Message = Lang.IconCreatedWithCount.Format(iconProcessedCount),
            ShowDateTime = false,
            StaysOpen = false
        };
        RecordUndoDirectories(changedFolders);
        Growl.SuccessGlobal(info);
        if (ThemedMessageWindow.Present(Lang.IconCreated,
                $"{Lang.IconReloadMayTakeTime}{Environment.NewLine}{Lang.ToForceReload}{Environment.NewLine}{Lang.ConfirmToOpenFolder}",
                confirm: true))
        {
            ProcessUtils.StartProcess(selectedDirectory + Path.DirectorySeparatorChar);
        }
    }

    private void ResetState()
    {
        StopSearch = false;
        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = new CancellationTokenSource();
    }

    private int MakeIcons(
        List<string> directories,
        List<string> icons,
        string selectedDirectory,
        string selectedIconsDirectory,
        IProgress<int> progress,
        List<string> changedFolders,
        CancellationToken token)
    {
        var processed = 0;
        try
        {
            for (var i = 0; i < directories.Count; ++i)
            {
                if (i >= icons.Count)
                {
                    break;
                }

                var iconPath = Path.Combine(selectedIconsDirectory, icons[i]);
                var folderPath = Path.Combine(selectedDirectory, directories[i]);
                var newIconPath = Path.Combine(folderPath, $"{directories[i]}.ico");

                Logger.Debug("Creating icon for {Folder} from {Icon}, new Path is: {NewIconPath}",
                    folderPath, iconPath, newIconPath);

                if (Path.GetExtension(icons[i].ToLower(CultureInfo.InvariantCulture)) != ".ico")
                {
                    Logger.Info("Converting {Icon} to .ico", iconPath);
                    var icon = new ProIcon(iconPath).RenderToBitmap();
                    iconPath = iconPath.Replace(Path.GetExtension(icons[i]), ".ico");
                    PngToIcoService.Convert(icon, iconPath);
                    icon.Dispose();
                    Logger.Info("Converted {Icon} to .ico", iconPath);
                }
                Logger.Info("Moving {Icon} to {NewIconPath}", iconPath, newIconPath);
                File.Move(iconPath, newIconPath);
                if (!FileUtils.FileExists(newIconPath))
                {
                    continue;
                }

                FileUtils.HideFile(newIconPath);
                FileUtils.SetFolderIcon($"{directories[i]}.ico", folderPath);
                changedFolders.Add(folderPath);
                processed++;
                progress.Report(processed);
                if (StopSearch || token.IsCancellationRequested)
                {
                    Logger.Warn("User stopped search");
                    break;
                }
            }
        }
        finally
        {
            if (processed > 0)
            {
                FileUtils.ApplyChanges(selectedDirectory);
                SHChangeNotify(SHCNE.SHCNE_ASSOCCHANGED, SHCNF.SHCNF_IDLIST);
            }
        }

        return processed;
    }

    private void RecordUndoDirectories(List<string> changedFolders)
    {
        if (changedFolders.Count == 0)
        {
            return;
        }

        _undoDirectories.Clear();
        _undoDirectories = changedFolders.ToObservableCollection();
        IsUndoEnable = true;
    }

    private void RemoveNotMatching()
    {
        Logger.Debug("Removing unmatching icons");
        _backupDirectories.Clear();
        _backupIcons.Clear();
        _backupIcons = Icons;
        _backupDirectories = Directories;
        Icons = Icons.OrderBySequence(Directories, name => name.WithoutExt())
            .ToObservableCollection();
        var temp = new ObservableCollection<string>();
        Icons.ToList().ForEach(i => temp.Add(i.WithoutExt()));
        Directories = Directories.OrderBySequence(temp, name => name)
            .ToObservableCollection();
    }

    private void RestoreCollections()
    {
        Logger.Debug("Restoring collections from backup icon count: {Count}, backup directory count: {DirectoryCount}",
            _backupIcons.Count, _backupDirectories.Count);

        if (_backupIcons.Count == 0 || _backupDirectories.Count == 0)
        {
            return;
        }

        Icons.Clear();
        Directories.Clear();
        Icons = _backupIcons.ToObservableCollection();
        Directories = _backupDirectories.ToObservableCollection();
        _backupIcons.Clear();
        _backupDirectories.Clear();
    }

    private void FolderListKeyPress(dynamic selectedItems)
    {
        Logger.Debug("Removing {Count} items from folder list", selectedItems.Count);
        var temp = new List<object>(selectedItems);
        foreach (string i in temp)
        {
            Directories.Remove(i);
        }

        KeepExactOnly = false;
        Logger.Debug("Removed {@SelectedItems} from folder list", selectedItems);
    }

    private void IconsListKeyPress(dynamic selectedItems)
    {
        Logger.Debug("Removing {Count} items from icons list", selectedItems.Count);
        var temp = new List<object>(selectedItems);
        foreach (string i in temp)
        {
            Icons.Remove(i);
        }

        KeepExactOnly = false;
        Logger.Debug("Removed {@SelectedItems} from icons list", selectedItems);
    }

    public void OnFileDrop(string[] filePaths, string senderName)
    {
        Logger.Debug("File dropped on {SenderName}", senderName);
        if (filePaths == null || filePaths.Length == 0)
        {
            return;
        }
        var path = filePaths[0];
        if (!Directory.Exists(path) && File.Exists(path))
        {
            path = Path.GetDirectoryName(path);
        }
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        switch (senderName)
        {
            case "FolderButton":
            case "FoldersList":
            case "FolderDropArea":
                SelectedDirectory = path;
                break;
            case "IconButton":
            case "IconsList":
            case "IconDropArea":
                SelectedIconsDirectory = path;
                break;
            default:
                Logger.Warn("Unknown drop target: {SenderName}", senderName);
                break;
        }
    }
}
