using FoliCon.Modules.Connectors;

namespace FoliCon.Views;

public partial class ConnectorCredentialsWindow
{
    internal ConnectorCredentialsWindow(IReadOnlyList<ConnectorCredentialOption> options, string connectorId)
    {
        InitializeComponent();
        ConnectorPicker.ItemsSource = options.OrderBy(option => option.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        ConnectorPicker.SelectedItem = options.FirstOrDefault(option => option.Scope.Id == connectorId) ?? options[0];
        Loaded += (_, _) => ApiKey.Focus();
    }

    private void SelectConnector(object sender, SelectionChangedEventArgs args)
    {
        if (ConnectorPicker.SelectedItem is not ConnectorCredentialOption option)
        {
            return;
        }

        ApiDestination.Text = $"API destination: {option.Scope.ApiOrigin}";
        Portal.Visibility = option.PortalUrl == null ? Visibility.Collapsed : Visibility.Visible;
        PortalLink.CommandParameter = option.PortalUrl;
        ApiKey.Password = Services.Settings.ReadConnectorKey(option.Scope) ?? "";
        KeyStatus.Text = ApiKey.Password.Length == 0
            ? "No API key saved."
            : "Key saved. Clear the field and save to remove it.";
    }

    private void SaveKey(object sender, RoutedEventArgs args)
    {
        if (ConnectorPicker.SelectedItem is not ConnectorCredentialOption option)
        {
            return;
        }

        var key = ApiKey.Password.Trim();
        if (key.Any(char.IsWhiteSpace) || key.Any(char.IsControl))
        {
            ShowError("The API key cannot contain spaces.");
            return;
        }

        try
        {
            Services.Settings.SaveConnectorKey(option.Scope, key.Length == 0 ? null : key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   System.Security.Cryptography.CryptographicException)
        {
            ShowError("Could not save the connector API key.");
            return;
        }

        ApiKey.Clear();
        DialogResult = true;
    }

    private void ShowError(string message) =>
        System.Windows.MessageBox.Show(this, message, Title,
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
}
