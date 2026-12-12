using FoliCon.Modules.Connectors;

namespace FoliCon.ViewModels;

[Localizable(false)]
public class PosterPickerViewModel : BindableBase, IDialogAware
{
    private const int ArtworkPageSize = 8;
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
    private CancellationTokenSource _thumbnailCancellation;
    private readonly SemaphoreSlim _thumbnailSlots = new(2);
    private readonly Dictionary<DArtImageList, Task> _pendingThumbnails = [];
    private IReadOnlyList<ConnectorArtwork> _artwork = [];
    private bool _picking;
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

    public string ArtworkCountText => ImageUrl.Count < TotalPosters
        ? $"{ImageUrl.Count} of {TotalPosters} images"
        : $"{ImageUrl.Count} images";
    public string GalleryImagePath => _isCommunity ? nameof(DArtImageList.ThumbnailUrl) : nameof(DArtImageList.Url);
    public int GalleryDecodePixelWidth => _isCommunity ? 320 : 0;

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
    public DelegateCommand LoadMoreArtworkCommand { get; }
    #endregion
    public PosterPickerViewModel()
    {
        ImageUrl = [];
        StopSearchCommand = new DelegateCommand(() =>
        {
            StopSearch = true;
            _artworkCancellation?.Cancel();
            _thumbnailCancellation?.Cancel();
        });
        PickCommand = new DelegateCommand<DArtImageList>(PickMethod);
        OpenImageCommand = new DelegateCommand<DArtImageList>(OpenImageMethod);
        PickSelectedCommand = new DelegateCommand(() => PickMethod(SelectedPoster), () => SelectedPoster != null);
        PreviewSelectedCommand = new DelegateCommand(() => OpenImageMethod(SelectedPoster), () => SelectedPoster != null);
        CancelCommand = new DelegateCommand(() => CloseDialog("false"));
        LoadMoreArtworkCommand = new DelegateCommand(AppendArtworkPage, CanLoadMoreArtwork);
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
                selectedImage.OriginalUrl ?? selectedImage.Url, request.Token, original: true);
            if (!_closed)
            {
                UiUtils.ShowImageBrowser(location);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Cancellation belongs to the superseded or closed dialog operation.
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
        _thumbnailCancellation?.Cancel();
        _thumbnailCancellation?.Dispose();
    }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        _item = parameters.GetValue<ListItem>("item");
        Title = _item.Title;
        _closed = false;
        StopSearch = false;
        _connectors = parameters.GetValue<ConnectorRegistry>("connectors");
        _isCommunity = _connectors.IsCommunity(_item.ConnectorMedia.Reference.ConnectorId);
        _thumbnailCancellation = new CancellationTokenSource();
        RaisePropertyChanged(nameof(GalleryDecodePixelWidth));
        RaisePropertyChanged(nameof(GalleryImagePath));
        _ = LoadDataAsync(_connectors);
    }

    private async Task LoadDataAsync(ConnectorRegistry connectors)
    {
        IsBusy = true;
        using var request = new CancellationTokenSource();
        _artworkCancellation = request;
        try
        {
            var media = _item.ConnectorMedia;
            if (_isCommunity && media.Poster is { } poster && !string.IsNullOrEmpty(_item.InitialPosterPreview))
            {
                media = media with { Poster = poster with { ThumbnailUrl = _item.InitialPosterPreview } };
            }

            var images = await connectors.GetArtworkAsync(media, request.Token);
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

            _artwork = images;
            AppendArtworkPage();
            SelectedPoster = ImageUrl.FirstOrDefault();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Cancellation belongs to the superseded or closed dialog operation.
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

    private bool CanLoadMoreArtwork() => _isCommunity && !_closed && !StopSearch && ImageUrl.Count < _artwork.Count;

    private void AppendArtworkPage()
    {
        var start = ImageUrl.Count;
        var end = _isCommunity ? Math.Min(start + ArtworkPageSize, _artwork.Count) : _artwork.Count;
        for (var index = start; index < end; index++)
        {
            var artwork = _artwork[index];
            var image = new DArtImageList(artwork.FullUrl, artwork.ThumbnailUrl) { OriginalUrl = artwork.OriginalUrl };
            if (_isCommunity && string.IsNullOrEmpty(artwork.ThumbnailUrl) && artwork.PreviewSourceUrl is { } source)
            {
                _pendingThumbnails[image] = LoadThumbnailAsync(image, source, _thumbnailCancellation.Token);
            }

            ImageUrl.Add(image);
        }

        Index = ImageUrl.Count;
        RaisePropertyChanged(nameof(ArtworkCountText));
    }

    private async Task LoadThumbnailAsync(DArtImageList image, string source, CancellationToken token)
    {
        try
        {
            await _thumbnailSlots.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                var localPath = await _connectors.PreviewPosterAsync(_item.ConnectorMedia.Reference.ConnectorId, source, token);
                if (!token.IsCancellationRequested)
                {
                    image.ThumbnailUrl = localPath;
                }
            }
            finally
            {
                _thumbnailSlots.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Cancellation belongs to the superseded or closed dialog operation.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                      or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            Logger.Debug(ex, "Could not load gallery thumbnail for {Title}", Title);
        }
    }

    private async void PickMethod(DArtImageList pickedImage)
    {
        if (pickedImage == null || _picking)
        {
            return;
        }

        _picking = true;
        try
        {
            if (_pendingThumbnails.TryGetValue(pickedImage, out var thumbnail))
            {
                await thumbnail;
            }

            if (_closed)
            {
                return;
            }

            if (_isCommunity && string.IsNullOrEmpty(pickedImage.ThumbnailUrl))
            {
                var source = _artwork.FirstOrDefault(artwork => artwork.FullUrl == pickedImage.Url)?.PreviewSourceUrl ?? pickedImage.Url;
                await LoadThumbnailAsync(pickedImage, source, _thumbnailCancellation.Token);
                if (_closed)
                {
                    return;
                }

                if (string.IsNullOrEmpty(pickedImage.ThumbnailUrl))
                {
                    MessageBox.Show(CustomMessageBox.Warning(Lang.NoPosterFound, Title));
                    return;
                }
            }

            _item.SetInitialPoster();
            _item.SelectedArtworkUrl = pickedImage.Url;
            _item.Poster = _isCommunity ? pickedImage.ThumbnailUrl : pickedImage.Url;
            Logger.Trace(posterPathMessage, _item.Poster);
            CloseDialog("true");
        }
        finally
        {
            _picking = false;
        }
    }
}
