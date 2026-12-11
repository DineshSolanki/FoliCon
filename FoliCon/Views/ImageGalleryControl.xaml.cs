using System.Collections;
using System.Windows.Threading;
using WpfScrollViewer = System.Windows.Controls.ScrollViewer;

namespace FoliCon.Views;

[Localizable(false)]
public partial class ImageGalleryControl
{
    private bool _loadMoreQueued;

    public ImageGalleryControl()
    {
        InitializeComponent();
    }

    #region Variables

    public static readonly DependencyProperty CustomBusyContentTemplateProperty =
        DependencyProperty.Register(nameof(CustomBusyContentTemplate), typeof(DataTemplate), typeof(ImageGalleryControl), new PropertyMetadata(null));

    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(ImageGalleryControl), new PropertyMetadata(null));

    public static readonly DependencyProperty SelectedItemProperty =
        DependencyProperty.Register(nameof(SelectedItem), typeof(object), typeof(ImageGalleryControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty DoubleClickCommandProperty =
        DependencyProperty.Register(nameof(DoubleClickCommand), typeof(ICommand), typeof(ImageGalleryControl), new PropertyMetadata(null));

    public static readonly DependencyProperty PreviewCommandProperty =
        DependencyProperty.Register(nameof(PreviewCommand), typeof(ICommand), typeof(ImageGalleryControl), new PropertyMetadata(null));

    public static readonly DependencyProperty LoadMoreCommandProperty =
        DependencyProperty.Register(nameof(LoadMoreCommand), typeof(ICommand), typeof(ImageGalleryControl), new PropertyMetadata(null));

    public static readonly DependencyProperty ClickCommandProperty =
        DependencyProperty.Register(nameof(ClickCommand), typeof(ICommand), typeof(ImageGalleryControl), new PropertyMetadata(null));

    public static readonly DependencyProperty BindingPathProperty =
        DependencyProperty.Register(
            nameof(BindingPath),
            typeof(string),
            typeof(ImageGalleryControl),
            new PropertyMetadata("Url")
        );

    public static readonly DependencyProperty UseCacheConverterProperty =
        DependencyProperty.Register(nameof(UseCacheConverter), typeof(bool),
            typeof(ImageGalleryControl),
            new PropertyMetadata(false));

    public static readonly DependencyProperty DecodePixelWidthProperty =
        DependencyProperty.Register(nameof(DecodePixelWidth), typeof(int),
            typeof(ImageGalleryControl), new PropertyMetadata(0));

    public static readonly DependencyProperty ImageStretchProperty =
        DependencyProperty.Register(nameof(ImageStretch), typeof(Stretch),
            typeof(ImageGalleryControl),
            new PropertyMetadata(Stretch.UniformToFill));

    public static readonly DependencyProperty ItemWidthProperty =
        DependencyProperty.Register(nameof(ItemWidth), typeof(double),
            typeof(ImageGalleryControl),
            new PropertyMetadata(160.0));

    public static readonly DependencyProperty ItemHeightProperty =
        DependencyProperty.Register(nameof(ItemHeight), typeof(double),
            typeof(ImageGalleryControl),
            new PropertyMetadata(240.0));

    #endregion

    #region Properties

    public DataTemplate CustomBusyContentTemplate
    {
        get => GetValue(CustomBusyContentTemplateProperty) as DataTemplate;
        set => SetValue(CustomBusyContentTemplateProperty, value);
    }

    public IEnumerable ItemsSource
    {
        get => GetValue(ItemsSourceProperty) as IEnumerable;
        set => SetValue(ItemsSourceProperty, value);
    }

    public object SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    public ICommand DoubleClickCommand
    {
        get => GetValue(DoubleClickCommandProperty) as ICommand;
        set => SetValue(DoubleClickCommandProperty, value);
    }

    public ICommand PreviewCommand
    {
        get => GetValue(PreviewCommandProperty) as ICommand;
        set => SetValue(PreviewCommandProperty, value);
    }

    public ICommand LoadMoreCommand
    {
        get => (ICommand)GetValue(LoadMoreCommandProperty);
        set => SetValue(LoadMoreCommandProperty, value);
    }

    public ICommand ClickCommand
    {
        get => GetValue(ClickCommandProperty) as ICommand;
        set => SetValue(ClickCommandProperty, value);
    }

    public string BindingPath
    {
        get => GetValue(BindingPathProperty) as string;
        set => SetValue(BindingPathProperty, value);
    }

    public bool UseCacheConverter
    {
        get => GetValue(UseCacheConverterProperty) as bool? ?? false;
        set => SetValue(UseCacheConverterProperty, value);
    }

    public int DecodePixelWidth
    {
        get => (int)GetValue(DecodePixelWidthProperty);
        set => SetValue(DecodePixelWidthProperty, value);
    }

    public Stretch ImageStretch
    {
        get => (Stretch)GetValue(ImageStretchProperty);
        set => SetValue(ImageStretchProperty, value);
    }

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    #endregion

    #region Methods

    public void ListBoxItem_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item && item.DataContext != null)
        {
            SelectedItem = item.DataContext;
            DoubleClickCommand?.Execute(item.DataContext);
            e.Handled = true;
        }
    }

    private void ListBoxItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item && item.DataContext != null)
        {
            SelectedItem = item.DataContext;
            ClickCommand?.Execute(item.DataContext);
        }
    }

    private void ListBoxItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item && item.DataContext != null)
        {
            SelectedItem = item.DataContext;
            item.IsSelected = true;
            item.Focus();
        }
    }

    private void ListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Intentionally no-op: ClickCommand is dispatched exclusively on explicit mouse click.
    }

    private void ItemsListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_loadMoreQueued || LoadMoreCommand == null || e.OriginalSource is not WpfScrollViewer viewer ||
            (e.VerticalChange <= 0 && viewer.ScrollableHeight > 0))
        {
            return;
        }

        _loadMoreQueued = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            _loadMoreQueued = false;
            if (IsLoaded && viewer.ViewportHeight > 0 &&
                viewer.ScrollableHeight - viewer.VerticalOffset <= ItemHeight / 2 &&
                LoadMoreCommand?.CanExecute(null) == true)
            {
                LoadMoreCommand.Execute(null);
            }
        }, DispatcherPriority.Background);
    }

    private void FrameworkElement_OnUnloaded(object sender, RoutedEventArgs e)
    {
        var image = (Image)sender;
        image.Source = null;
    }

    private static object GetContextMenuItemData(object sender)
    {
        if (sender is not MenuItem menuItem)
        {
            return null;
        }

        if (menuItem.DataContext != null)
        {
            return menuItem.DataContext;
        }

        if (menuItem.Parent is ContextMenu contextMenu && contextMenu.PlacementTarget is FrameworkElement fe)
        {
            return fe.DataContext ?? fe.Tag;
        }

        return null;
    }

    private void PreviewMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var item = GetContextMenuItemData(sender) ?? SelectedItem;
        if (item == null)
        {
            return;
        }

        SelectedItem = item;
        if (PreviewCommand == null)
        {
            return;
        }

        if (PreviewCommand.CanExecute(item))
        {
            PreviewCommand.Execute(item);
        }
        else if (PreviewCommand.CanExecute(null))
        {
            PreviewCommand.Execute(null);
        }
    }

    private void PickMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var item = GetContextMenuItemData(sender) ?? SelectedItem;
        if (item == null)
        {
            return;
        }

        SelectedItem = item;
        if (DoubleClickCommand == null)
        {
            return;
        }

        if (DoubleClickCommand.CanExecute(item))
        {
            DoubleClickCommand.Execute(item);
        }
        else if (DoubleClickCommand.CanExecute(null))
        {
            DoubleClickCommand.Execute(null);
        }
    }

    #endregion
}
