using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using FileSearch.Gui.ViewModels;

namespace FileSearch.Gui;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (DataContext is ApplicationSettingsViewModel settings)
                await settings.RefreshFileSearchStartupAsync();
        };
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnResetWidthsClick(object sender, RoutedEventArgs e)
    {
        if (Owner is MainWindow main) main.ResetPaneWidths();
    }

    private void OnLicenseNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
