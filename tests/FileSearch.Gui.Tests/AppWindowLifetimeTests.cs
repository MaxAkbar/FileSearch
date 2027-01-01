using System.Windows;
using FileSearch.Gui.Services;
using FileSearch.Gui.ViewModels;

namespace FileSearch.Gui.Tests;

public sealed class AppWindowLifetimeTests
{
    [Fact]
    public void TaskbarPreferenceAppliesBeforeShowAndUpdatesBothWindowsWithoutChangingStartup()
    {
        StaTestDispatcher.Run(() =>
        {
            var settings = new FakeSettingsService();
            var startup = new FakeStartupRegistrationService();
            var model = new ApplicationSettingsViewModel(settings, new StatusBarViewModel(), startup);
            Assert.True(model.ShowInTaskbar);
            model.ShowInTaskbar = false;
            var restored = new ApplicationSettingsViewModel(settings, new StatusBarViewModel(), startup);
            var main = new Window();
            var quick = new Window();
            try
            {
                AppWindowLifetime.BindTaskbarVisibility(restored, main, quick);
                Assert.False(main.ShowInTaskbar);
                Assert.False(quick.ShowInTaskbar);
                restored.ShowInTaskbar = true;
                Assert.True(main.ShowInTaskbar);
                Assert.True(quick.ShowInTaskbar);
                Assert.True(settings.Current.ShowInTaskbar);
                restored.ShowInTaskbar = false;
                Assert.False(main.ShowInTaskbar);
                Assert.False(quick.ShowInTaskbar);
                Assert.False(main.IsVisible);
                Assert.False(quick.IsVisible);
                Assert.False(settings.Current.KeepIndexUpdatedAfterClose);
                Assert.Equal(0, startup.FileSearchUpdateCount);
                Assert.Equal(0, startup.EnableCallCount + startup.DisableCallCount);
            }
            finally { quick.Close(); main.Close(); }
        });
    }

    [Fact]
    public void TrayStartupStaysHiddenAndKeepsQuickSearchAvailableWithEitherIndexerSetting()
    {
        var options = AppStartupOptions.Parse(["--tray"], _ => false);
        Assert.True(options.StartInTray);
        Assert.False(AppWindowLifetime.ShouldShowOnStartup(options));
        Assert.False(AppWindowLifetime.ShouldShowOnActivation(options));
        Assert.False(AppWindowLifetime.ShouldHandOffToIndexer(options, startIndexerAtSignIn: true));
        Assert.False(AppWindowLifetime.ShouldHandOffToIndexer(options, startIndexerAtSignIn: false));
        Assert.True(AppWindowLifetime.ShouldShowOnActivation(AppStartupOptions.Empty));
    }

    [Fact]
    public void OnlyLegacyBackgroundLaunchCanHandOffToTheWorker()
    {
        var options = AppStartupOptions.Parse(["--background"], _ => false);
        Assert.True(AppWindowLifetime.ShouldHandOffToIndexer(options, startIndexerAtSignIn: true));
        Assert.False(AppWindowLifetime.ShouldHandOffToIndexer(options, startIndexerAtSignIn: false));
        Assert.False(AppWindowLifetime.ShouldHandOffToIndexer(AppStartupOptions.Empty, startIndexerAtSignIn: true));
        var search = AppStartupOptions.Parse(["--tray", "--query", "notes"], _ => false);
        Assert.True(AppWindowLifetime.ShouldShowOnStartup(search));
        Assert.True(AppWindowLifetime.ShouldShowOnActivation(search));
        Assert.False(AppWindowLifetime.ShouldHandOffToIndexer(search, startIndexerAtSignIn: true));
    }

    [Fact]
    public void ExplicitLauncherQueryShowsTheWindowEvenWithBackgroundFlag()
    {
        var options = new AppStartupOptions(true, null, QueryText: "invoice");
        Assert.True(AppWindowLifetime.ShouldShowOnStartup(options));
        Assert.True(AppWindowLifetime.ShouldShowOnActivation(options));
    }

    [Fact]
    public void StartupShowsWindowUnlessBackgroundFlagIsSet()
    {
        Assert.True(AppWindowLifetime.ShouldShowOnStartup(new AppStartupOptions(false, null)));
        Assert.False(AppWindowLifetime.ShouldShowOnStartup(new AppStartupOptions(true, null)));
    }

    [Fact]
    public void CloseKeepsGuiResidentOnlyForTrayModeWithoutExplicitExit()
    {
        Assert.True(AppWindowLifetime.ShouldKeepResidentOnMainWindowClose(keepIndexUpdatedAfterClose: true, explicitExitRequested: false));
        Assert.False(AppWindowLifetime.ShouldKeepResidentOnMainWindowClose(keepIndexUpdatedAfterClose: true, explicitExitRequested: true));
        Assert.False(AppWindowLifetime.ShouldKeepResidentOnMainWindowClose(keepIndexUpdatedAfterClose: false, explicitExitRequested: false));
    }

    [Fact]
    public void ExistingInstanceShowsForVisibleOrFolderActivation()
    {
        Assert.True(AppWindowLifetime.ShouldShowOnActivation(new AppStartupOptions(false, null)));
        Assert.True(AppWindowLifetime.ShouldShowOnActivation(new AppStartupOptions(true, @"C:\Work")));
        Assert.False(AppWindowLifetime.ShouldShowOnActivation(new AppStartupOptions(true, null)));
    }
}
