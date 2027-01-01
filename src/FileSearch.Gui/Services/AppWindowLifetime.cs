using System.Windows;
using System.Windows.Data;
using FileSearch.Gui.ViewModels;
using Binding = System.Windows.Data.Binding;

namespace FileSearch.Gui.Services;

internal static class AppWindowLifetime
{
    public static void BindTaskbarVisibility(ApplicationSettingsViewModel settings, Window main, Window quick)
    {
        // The two windows have different data contexts and can each be hidden at startup.
        var visibility = new Binding(nameof(ApplicationSettingsViewModel.ShowInTaskbar))
        {
            Source = settings,
            Mode = BindingMode.OneWay,
        };
        main.SetBinding(Window.ShowInTaskbarProperty, visibility);
        quick.SetBinding(Window.ShowInTaskbarProperty, visibility);
    }

    // Legacy --background can delegate to the worker. --tray must keep the
    // GUI process alive because it owns the global Quick Search hotkey.
    public static bool ShouldHandOffToIndexer(AppStartupOptions options, bool startIndexerAtSignIn) =>
        startIndexerAtSignIn && options.StartInBackground && !options.StartInTray &&
        string.IsNullOrWhiteSpace(options.QueryText);

    public static bool ShouldShowOnStartup(AppStartupOptions options) =>
        !options.StartInBackground || !string.IsNullOrWhiteSpace(options.QueryText);

    public static bool ShouldShowOnActivation(AppStartupOptions options) =>
        !options.StartInBackground || !string.IsNullOrWhiteSpace(options.StartupFolder) ||
        !string.IsNullOrWhiteSpace(options.QueryText);

    public static bool ShouldKeepResidentOnMainWindowClose(
        bool keepIndexUpdatedAfterClose,
        bool explicitExitRequested) =>
        keepIndexUpdatedAfterClose && !explicitExitRequested;
}
