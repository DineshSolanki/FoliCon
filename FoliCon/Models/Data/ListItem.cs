using FoliCon.Modules.Connectors;

namespace FoliCon.Models.Data;

public class ListItem : BindableBase
{
    internal ConnectorMedia ConnectorMedia { get; init; }
    internal string SelectedArtworkUrl { get; set; }
    internal string ConnectorMediaKindLabel { get; init; }
    public string MediaKindLabel => ConnectorMediaKindLabel ?? (MediaType == MediaType.Unknown ? null : MediaType.ToString());
    public bool CanBrowseArtwork { get; init; }
    public bool IsPosterPreviewLoading { get; internal set => SetProperty(ref field, value); }
    public string SourceUrl => ConnectorMedia?.SourceUrl;
    public string SourceName => ConnectorMedia?.SourceName;
    public string SearchProviderName { get; init; }
    public string Publisher => ConnectorMedia?.Publisher;
    public string IssueCountText => ConnectorMedia?.IssueCount switch
    {
        null => null,
        1 => Lang.ResourceManager.GetString("ComicIssueSingular", Lang.Culture),
        int count => string.Format(CultureInfo.CurrentCulture,
            Lang.ResourceManager.GetString("ComicIssuePlural", Lang.Culture), count)
    };
    private string _title;
    private string _year;
    private string _rating;
    private string _folder = string.Empty;
    private string _overview = string.Empty;
    private string _poster;
    private string _trailerKey;
    private Uri _trailerLink;
    private string _id;
    private MediaType _mediaType = MediaType.Unknown;

    private ICollection<MediaVideo> _videos;
    
    private string _initialPoster;
    private bool _isInitialSet;

    public bool CanResetPoster
    {
        get => _isInitialSet;
        set => SetProperty(ref _isInitialSet, value);
    }

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public string Year
    {
        get => _year;
        set => SetProperty(ref _year, value);
    }

    public string Rating
    {
        get => _rating;
        set
        {
            if (double.TryParse(value, out var ratingValue))
            {
                SetProperty(ref _rating, DataUtils.FormatRating(ratingValue));
            }
            else
            {
                SetProperty(ref _rating, value);
            }
        }
    }

    public double NumericRating => double.TryParse(_rating, NumberStyles.Float, CultureInfo.CurrentCulture, out var r) ? r : 0.0;
    public int NumericYear => int.TryParse(_year, out var y) ? y : 0;

    public string Folder
    {
        get => _folder;
        set => SetProperty(ref _folder, value);
    }

    public string Overview
    {
        get => _overview;
        set => SetProperty(ref _overview, value);
    }

    public string Poster
    {
        get => _poster;
        set
        {
            if (SetProperty(ref _poster, value))
            {
                RaisePropertyChanged(nameof(HasPoster));
            }
        }
    }

    public bool HasPoster => ConnectorMedia?.Poster != null || !string.IsNullOrEmpty(Poster);
    internal string InitialPosterPreview => _isInitialSet ? _initialPoster : _poster;

    internal void SetInitialPosterPreview(string path)
    {
        if (_isInitialSet)
        {
            _initialPoster = path;
        }
        else
        {
            Poster = path;
        }
    }

    public Uri Trailer
    {
        get => _trailerLink;
        set => SetProperty(ref _trailerLink, value);
    }

    public string TrailerKey
    {
        get => _trailerKey;
        set => SetProperty(ref _trailerKey, value);
    }
    
    public ICollection<MediaVideo> Videos
    {
        get => _videos;
        set => SetProperty(ref _videos, value);
    }
    public string Id
    {
        get => _id;
        set => SetProperty(ref _id, value);
    }
    
    public MediaType MediaType
    {
        get => _mediaType;
        set => SetProperty(ref _mediaType, value);
    }

    public void ResetInitialPoster()
    {
        if (!_isInitialSet)
        {
            return;
        }

        Poster = _initialPoster;
        SelectedArtworkUrl = null;
        CanResetPoster = false;
    }
    public void SetInitialPoster()
    {
        if (_isInitialSet)
        {
            return;
        }

        _initialPoster = _poster;
        CanResetPoster = true;
    }
}
