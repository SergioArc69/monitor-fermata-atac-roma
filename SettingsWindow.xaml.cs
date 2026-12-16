using System.Windows;
using MonitorFermataAtacRoma.Services;

namespace MonitorFermataAtacRoma;

public partial class SettingsWindow : Window
{
    private readonly GtfsStaticData _staticData;

    public SettingsWindow(GtfsStaticData staticData)
    {
        InitializeComponent();
        _staticData = staticData;
        AutoStartCheckBox.IsChecked = AutoStartService.IsEnabled();
        StatusTextBlock.Text = DescribeDataAge();
    }

    private string DescribeDataAge()
    {
        if (_staticData.DataDate is not { } date) return "Dati linee e fermate non ancora caricati.";

        var text = $"Dati linee e fermate del {date:dd/MM/yyyy HH:mm}";
        if (_staticData.LastCheckedAt is { } checkedAt)
            text += $" (ultimo controllo: {checkedAt:dd/MM/yyyy HH:mm})";
        text += ".";
        if (_staticData.LastRefreshError is { } error)
            text += $" Ultimo aggiornamento non riuscito: {error}";
        return text;
    }

    private void AutoStartCheckBox_Changed(object sender, RoutedEventArgs e) =>
        AutoStartService.SetEnabled(AutoStartCheckBox.IsChecked == true);

    private async void RefreshDataButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshDataButton.IsEnabled = false;
        StatusTextBlock.Text = "Scaricamento dati linee e fermate in corso...";
        try
        {
            // Reloads, rebuilds the stop indexes and notifies the main window.
            await _staticData.RefreshAsync(force: true, reparseIfUnchanged: true);
            StatusTextBlock.Text = _staticData.LastRefreshError is null
                ? "Dati aggiornati. " + DescribeDataAge()
                : DescribeDataAge();
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Errore durante l'aggiornamento: {ex.Message}";
        }
        finally
        {
            RefreshDataButton.IsEnabled = true;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void AboutButton_Click(object sender, RoutedEventArgs e) =>
        new AboutWindow { Owner = this }.ShowDialog();
}
