using FoliCon.Modules.Connectors;

namespace FoliCon.ViewModels;

[Localizable(false)]
public class PosterPickerViewModel : BindableBase, IDialogAware
{
    private const string posterPathMessage = "Poster Path: {PosterPath}";
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    #region Variables

    public DialogCloseListener RequestClose { get; }
    private ListItem _item;
    private bool _closed;
    private bool _isCommunity;
    private ConnectorRegistry _connectors;
    private CancellationTokenSource _previewCancellation;
    private CancellationTokenSource _artworkCancellation;
    #endregion

    #region Properties

    public int Index
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string Title
    {
        get;
        set => SetProperty(ref field, value);
    } = "";

    public bool StopSearch
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string BusyContent
    {
        get;
        set => SetProperty(ref field, value);
    } = Lang.LoadingPosters;

    public bool IsBusy
    {
        get;
        set => SetProperty(ref field, value);
    }

    public int TotalPosters
    {
        get;
        set => SetProperty(ref field, value);
    }



    public DArtImageList SelectedPoster
    {
        get;
        set
        {
            if (!SetProperty(ref field, value))
            {
                return;
            }

            PickSelectedCommand?.RaiseCanExecuteChanged();
            PreviewSelectedCommand?.RaiseCanExecuteChanged();
        }
    }

    public ObservableCollection<DArtImageList> ImageUrl { get; set; }
    public DelegateCommand StopSearchCommand { get; set; }
    public DelegateCommand<DArtImageList> PickCommand { get; set; }
    public DelegateCommand<DArtImageList> OpenImageCommand { get; set; }
    public DelegateCommand PickSelectedCommand { get; set; }
    public DelegateCommand PreviewSelectedCommand { get; set; }
    public DelegateCommand CancelCommand { get; set; }
    #endregion
    public PosterPickerViewModel()
    {
        ImageUrl = [];
        StopSearchCommand = new DelegateCommand(() =>
        {
            StopSearch = true;
            _artworkCancellation?.Cancel();
        });
        PickCommand = new DelegateCommand<DArtImageList>(PickMethod);
        OpenImageCommand = new DelegateCommand<DArtImageList>(OpenImageMethod);
        PickSelectedCommand = new DelegateCommand(() => PickMethod(SelectedPoster), () => SelectedPoster != null);
        PreviewSelectedCommand = new DelegateCommand(() => OpenImageMethod(SelectedPoster), () => SelectedPoster != null);
        CancelCommand = new DelegateCommand(() => CloseDialog("false"));
    }

    private async void OpenImageMethod(DArtImageList selectedImage)
    {
        if (selectedImage == null || _previewCancellation != null)
        {
            return;
        }

        using var request = new CancellationTokenSource();
        _previewCancellation = request;
        try
        {
            var location = await _connectors.PreviewPosterAsync(_item.ConnectorMedia.Reference.ConnectorId,
                selectedImage.Url, request.Token);
            if (!_closed)
            {
                UiUtils.ShowImageBrowser(location);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not preview the poster for {Title}", Title);
            if (!_closed)
            {
                MessageBox.Show(CustomMessageBox.Warning(Lang.NoPosterFound, Title));
            }
        }
        finally
        {
            _previewCancellation = null;
        }
    }
    protected virtual void CloseDialog(string parameter)
    {
        Logger.Info("Close Dialog called with parameter: {Parameter}", parameter);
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
        _closed = true;
        _artworkCancellation?.Cancel();
        _previewCancellation?.Cancel();
    }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        _item = parameters.GetValue<ListItem>("item");
        Title = _item.Title;
        _closed = false;
        StopSearch = false;
        _connectors = parameters.GetValue<ConnectorRegistry>("connectors");
        _isCommunity = _connectors.IsCommunity(_item.ConnectorMedia.Reference.ConnectorId);
        _ = LoadDataAsync(_connectors);
    }

    private async Task LoadDataAsync(ConnectorRegistry connectors)
    {
        IsBusy = true;
        using var request = new CancellationTokenSource();
        _artworkCancellation = request;
        try
        {
            var images = await connectors.GetArtworkAsync(_item.ConnectorMedia, request.Token);
            if (_closed || StopSearch)
            {
                return;
            }

            TotalPosters = images.Count;
            if (TotalPosters == 0)
            {
                MessageBox.Show(CustomMessageBox.Warning(Lang.NoPosterFound, Title));
                return;
            }

            foreach (var image in images)
            {
                if (StopSearch)
                {
                    break;
                }

                ImageUrl.Add(new DArtImageList(image.FullUrl, image.ThumbnailUrl));
                Index++;
            }

            SelectedPoster = ImageUrl.FirstOrDefault();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not load artwork for {Title}", Title);
            if (!_closed)
            {
                MessageBox.Show(CustomMessageBox.Warning(Lang.NoPosterFound, Title));
            }
        }
        finally
        {
            _artworkCancellation = null;
            IsBusy = false;
        }
    }

    private void PickMethod(DArtImageList pickedImage)
    {
        if (pickedImage == null)
        {
            return;
        }

        _item.SetInitialPoster();
        _item.SelectedArtworkUrl = pickedImage.Url;
        _item.Poster = _isCommunity ? pickedImage.ThumbnailUrl : pickedImage.Url;
        Logger.Trace(posterPathMessage, _item.Poster);
        CloseDialog("true");
    }
}
