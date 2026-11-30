#nullable enable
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
        LangProvider.SetLang(window, System.Windows.Window.TitleProperty, "[PackagePreviewTitle]");
        window.ShowDialog();
    }
}
