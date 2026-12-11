#nullable enable
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Window = System.Windows.Window;
using WpfScrollViewer = System.Windows.Controls.ScrollViewer;

namespace FoliCon.Views;

/// <summary>
/// Interaction logic for SearchResult
/// </summary>
public partial class SearchResult
{
    private WindowState _previousWindowState = WindowState.Normal;
    private WindowStyle _previousWindowStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _previousResizeMode = ResizeMode.CanResize;
    private bool _previousShowTitle = true;
    private bool _previousShowNonClientArea = true;
    private bool _previousTopmost;
    private bool _isFullScreen;
    private Window? _parentWindow;
    private WpfScrollViewer? _candidateScroller;
    private bool _candidateViewportQueued;
    private bool _candidatesScrolledDown;

    public SearchResult()
    {
        InitializeComponent();
        WebBox.FullScreenChanged += (_, isFullScreen) => OnVideoFullScreenChanged(isFullScreen);
        ListViewResult.ItemContainerGenerator.StatusChanged += (_, _) => ScheduleCandidateViewport();
    }

    private void Candidates_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is WpfScrollViewer scroller)
        {
            _candidateScroller = scroller;
            _candidatesScrolledDown |= e.VerticalChange > 0;
            ScheduleCandidateViewport();
        }
    }

    private void Candidates_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta < 0)
        {
            ScheduleDownwardCandidateNavigation();
        }
    }

    private void Candidates_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.PageDown or Key.End)
        {
            ScheduleDownwardCandidateNavigation();
        }
    }

    private void SearchBar_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        if (!e.IsRepeat && DataContext is SearchResultViewModel viewModel)
        {
            viewModel.SearchAgainCommand.Execute();
        }
    }

    private void ScheduleDownwardCandidateNavigation()
    {
        _candidatesScrolledDown = true;
        ScheduleCandidateViewport();
    }

    private void ScheduleCandidateViewport()
    {
        if (_candidateViewportQueued)
        {
            return;
        }

        _candidateViewportQueued = true;
        _ = Dispatcher.InvokeAsync(UpdateCandidateViewport, DispatcherPriority.Background);
    }

    private void UpdateCandidateViewport()
    {
        _candidateViewportQueued = false;
        var scrolledDown = _candidatesScrolledDown;
        _candidatesScrolledDown = false;
        if (!ListViewResult.IsLoaded || DataContext is not SearchResultViewModel viewModel ||
            _candidateScroller is not { ViewportHeight: > 0 } scroller)
        {
            return;
        }

        var viewport = scroller.Template.FindName("PART_ScrollContentPresenter", scroller) as FrameworkElement ?? scroller;
        var bounds = new Rect(viewport.RenderSize);
        var visible = new List<ListItem>();
        var lastVisible = -1;
        for (var index = 0; index < ListViewResult.Items.Count; index++)
        {
            if (ListViewResult.ItemContainerGenerator.ContainerFromIndex(index) is ListViewItem
                { DataContext: ListItem item, IsVisible: true } row && viewport.IsAncestorOf(row) &&
                row.TransformToAncestor(viewport).TransformBounds(new Rect(row.RenderSize)).IntersectsWith(bounds))
            {
                visible.Add(item);
                lastVisible = index;
            }
        }

        if (lastVisible >= 0)
        {
            var end = Math.Min(lastVisible + 3, ListViewResult.Items.Count);
            for (var index = lastVisible + 1; index < end; index++)
            {
                if (ListViewResult.Items[index] is ListItem item)
                {
                    visible.Add(item);
                }
            }
        }

        viewModel.UpdateVisibleResultPreviews(visible);
        if ((scrolledDown || scroller.ScrollableHeight == 0) &&
            scroller.ScrollableHeight - scroller.VerticalOffset <= 72)
        {
            viewModel.AppendResultPage();
            _ = viewModel.LoadNextProviderPageAsync(fromScroll: scrolledDown);
        }
    }

    private void OnVideoFullScreenChanged(bool isFullScreen)
    {
        _isFullScreen = isFullScreen;

        UpdateWindowFullScreenState(isFullScreen);
        UpdateLayoutFullScreenState(isFullScreen);
    }

    private void UpdateWindowFullScreenState(bool isFullScreen)
    {
        var window = _parentWindow ??= Window.GetWindow(this);
        if (_parentWindow != null)
        {
            _parentWindow.Activated -= OnWindowActivated;
            _parentWindow.Deactivated -= OnWindowDeactivated;
            _parentWindow.Activated += OnWindowActivated;
            _parentWindow.Deactivated += OnWindowDeactivated;
        }

        if (window is HandyControl.Controls.Window hcWindow)
        {
            ApplyHandyWindowFullScreenState(hcWindow, isFullScreen);
        }
        else if (window != null)
        {
            ApplyStandardWindowFullScreenState(window, isFullScreen);
        }

        if (isFullScreen)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isFullScreen && _parentWindow != null)
                {
                    _parentWindow.Topmost = true;
                    _parentWindow.Activate();
                    _parentWindow.Focus();
                }
            }), DispatcherPriority.Input);
        }
    }

    private void ApplyHandyWindowFullScreenState(HandyControl.Controls.Window hcWindow, bool isFullScreen)
    {
        if (isFullScreen)
        {
            _previousWindowState = hcWindow.WindowState;
            _previousWindowStyle = hcWindow.WindowStyle;
            _previousResizeMode = hcWindow.ResizeMode;
            _previousShowTitle = hcWindow.ShowTitle;
            _previousShowNonClientArea = hcWindow.ShowNonClientArea;
            _previousTopmost = hcWindow.Topmost;

            hcWindow.ShowTitle = false;
            hcWindow.ShowNonClientArea = false;
            hcWindow.IsFullScreen = true;
            hcWindow.Topmost = true;
            hcWindow.Activate();
            hcWindow.Focus();
        }
        else
        {
            hcWindow.Topmost = _previousTopmost;
            hcWindow.IsFullScreen = false;
            hcWindow.ShowTitle = _previousShowTitle;
            hcWindow.ShowNonClientArea = _previousShowNonClientArea;
            hcWindow.WindowState = _previousWindowState;
            hcWindow.WindowStyle = _previousWindowStyle;
            hcWindow.ResizeMode = _previousResizeMode;
            hcWindow.Activate();
            hcWindow.Focus();
        }
    }

    private void ApplyStandardWindowFullScreenState(Window window, bool isFullScreen)
    {
        if (isFullScreen)
        {
            _previousWindowState = window.WindowState;
            _previousWindowStyle = window.WindowStyle;
            _previousResizeMode = window.ResizeMode;
            _previousTopmost = window.Topmost;

            window.WindowStyle = WindowStyle.None;
            window.ResizeMode = ResizeMode.NoResize;
            window.WindowState = WindowState.Normal;
            window.WindowState = WindowState.Maximized;
            window.Topmost = true;
            window.Activate();
            window.Focus();
        }
        else
        {
            window.Topmost = _previousTopmost;
            window.WindowState = _previousWindowState;
            window.WindowStyle = _previousWindowStyle;
            window.ResizeMode = _previousResizeMode;
            window.Activate();
            window.Focus();
        }
    }

    private void UpdateLayoutFullScreenState(bool isFullScreen)
    {
        if (isFullScreen)
        {
            HeaderRow.Height = new GridLength(0);
            BottomActionBarRow.Height = new GridLength(0);
            HeaderToolbar.Visibility = Visibility.Collapsed;
            BottomActionBar.Visibility = Visibility.Collapsed;

            CandidatesColumn.Width = new GridLength(0);
            DetailsColumn.Width = new GridLength(1, GridUnitType.Star);
            CandidatesPanel.Visibility = Visibility.Collapsed;
            Grid.SetColumn(DetailsPanel, 0);
            Grid.SetColumnSpan(DetailsPanel, 2);

            PosterMetaRow.Height = new GridLength(0);
            FolderFilesRow.Height = new GridLength(0);
            PosterMetaSection.Visibility = Visibility.Collapsed;
            FolderFilesSection.Visibility = Visibility.Collapsed;

            RootLayoutGrid.Margin = new Thickness(0);
            DetailsPanel.Padding = new Thickness(0);
            DetailsPanel.BorderThickness = new Thickness(0);
            DetailsPanel.CornerRadius = new CornerRadius(0);
            DetailsPanel.Background = Brushes.Black;
            VideoContainer.BorderThickness = new Thickness(0);
            VideoContainer.CornerRadius = new CornerRadius(0);
            VideoContainer.Background = Brushes.Black;
            Background = Brushes.Black;
        }
        else
        {
            HeaderRow.Height = GridLength.Auto;
            BottomActionBarRow.Height = GridLength.Auto;
            HeaderToolbar.Visibility = Visibility.Visible;
            BottomActionBar.Visibility = Visibility.Visible;

            CandidatesColumn.Width = new GridLength(4.2, GridUnitType.Star);
            DetailsColumn.Width = new GridLength(5.8, GridUnitType.Star);
            CandidatesPanel.Visibility = Visibility.Visible;
            Grid.SetColumn(DetailsPanel, 1);
            Grid.SetColumnSpan(DetailsPanel, 1);

            PosterMetaRow.Height = GridLength.Auto;
            FolderFilesRow.Height = GridLength.Auto;
            PosterMetaSection.Visibility = Visibility.Visible;
            FolderFilesSection.Visibility = Visibility.Visible;

            RootLayoutGrid.Margin = new Thickness(16, 12, 16, 12);
            DetailsPanel.Padding = new Thickness(14);
            DetailsPanel.BorderThickness = new Thickness(1);
            DetailsPanel.CornerRadius = new CornerRadius(8);
            DetailsPanel.Background = (Brush)FindResource("SecondaryRegionBrush");
            VideoContainer.BorderThickness = new Thickness(1);
            VideoContainer.CornerRadius = new CornerRadius(6, 6, 0, 0);
            VideoContainer.Background = Brushes.Black;
            Background = (Brush)FindResource("RegionBrush");
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_isFullScreen && _parentWindow != null)
        {
            _parentWindow.Topmost = true;
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_isFullScreen && _parentWindow != null)
        {
            _parentWindow.Topmost = false;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isFullScreen)
        {
            WebBox.ExitFullScreen();
            e.Handled = true;
        }
    }

    private void UserControl_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_parentWindow != null)
        {
            _parentWindow.Activated -= OnWindowActivated;
            _parentWindow.Deactivated -= OnWindowDeactivated;
        }

        if (_isFullScreen)
        {
            var window = _parentWindow ?? Window.GetWindow(this);
            if (window is HandyControl.Controls.Window hcWindow)
            {
                hcWindow.Topmost = _previousTopmost;
                hcWindow.IsFullScreen = false;
                hcWindow.ShowTitle = _previousShowTitle;
                hcWindow.ShowNonClientArea = _previousShowNonClientArea;
                hcWindow.WindowState = _previousWindowState;
                hcWindow.WindowStyle = _previousWindowStyle;
                hcWindow.ResizeMode = _previousResizeMode;
            }
            else if (window != null)
            {
                window.Topmost = _previousTopmost;
                window.WindowState = _previousWindowState;
                window.WindowStyle = _previousWindowStyle;
                window.ResizeMode = _previousResizeMode;
            }
        }
        WebBox.DisposeBrowser();
    }
}
