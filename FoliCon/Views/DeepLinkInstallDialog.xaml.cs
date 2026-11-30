#nullable enable
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;

namespace FoliCon.Views;

/// <summary>
/// Interaction logic for DeepLinkInstallDialog.xaml
/// </summary>
public partial class DeepLinkInstallDialog : UserControl
{
    public DeepLinkInstallDialog()
    {
        InitializeComponent();
    }

    private void PackageGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 520;
        DetailsColumn.Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(PackageDetails, compact ? 0 : 1);
        Grid.SetRow(PackageDetails, compact ? 1 : 0);
        PackageDetails.Margin = compact ? new Thickness(0, 16, 0, 0) : new Thickness(20, 0, 0, 0);
    }

    private void Dialog_Loaded(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Window.GetWindow(this) is { } window)
            ConstrainToMonitor(window);
    }

    private static void ConstrainToMonitor(System.Windows.Window window)
    {
        var referenceWindow = window.Owner ?? window;
        var handle = new WindowInteropHelper(referenceWindow).Handle;
        var monitor = MonitorFromWindow(handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var dpi = VisualTreeHelper.GetDpi(referenceWindow);
        var workArea = monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info)
            ? new System.Windows.Size((info.Work.Right - info.Work.Left) / dpi.DpiScaleX,
                (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY)
            : SystemParameters.WorkArea.Size;
        window.MaxWidth = Math.Max(1, workArea.Width - 16);
        window.MaxHeight = Math.Max(1, workArea.Height - 16);
        window.Width = Math.Min(window.Width, window.MaxWidth);
        if (!double.IsNaN(window.Height))
            window.Height = Math.Min(window.Height, window.MaxHeight);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.DeepLinkInstallDialogViewModel { PreviewImage: { } image })
        {
            return;
        }

        var window = new System.Windows.Window
        {
            Owner = System.Windows.Window.GetWindow(this),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 900,
            Height = 650,
            Content = new Image { Source = image, Stretch = System.Windows.Media.Stretch.Uniform }
        };
        window.SourceInitialized += (_, _) => ConstrainToMonitor(window);
        LangProvider.SetLang(window, System.Windows.Window.TitleProperty, "[PackagePreviewTitle]");
        window.ShowDialog();
    }
}
