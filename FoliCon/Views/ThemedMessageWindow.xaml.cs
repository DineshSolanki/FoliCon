namespace FoliCon.Views;

public partial class ThemedMessageWindow
{
    private ThemedMessageWindow(string caption, string message, bool confirm)
    {
        InitializeComponent();
        Title = CaptionText.Text = caption;
        MessageText.Text = message;
        AcceptButton.Content = confirm ? Lang.Confirm : Lang.OK;
        CancelButton.Content = Lang.Cancel;
        CancelButton.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        if (!confirm)
        {
            AcceptButton.IsCancel = true;
        }
        Loaded += (_, _) => AcceptButton.Focus();
    }

    internal static bool Present(string caption, string message, bool confirm = false)
    {
        var app = Application.Current;
        var owner = app.Windows.OfType<System.Windows.Window>().FirstOrDefault(window => window.IsActive) ?? app.MainWindow;
        var dialog = new ThemedMessageWindow(caption, message, confirm) { Owner = owner };
        return dialog.ShowDialog() == true;
    }

    private void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
}
