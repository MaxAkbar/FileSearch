using FileSearch.Core.Engine;
using FileSearch.Gui.Services;
using FileSearch.Gui.Settings;
using FileSearch.Gui.ViewModels;

namespace FileSearch.Gui.Tests;

public sealed class ApplicationSettingsViewModelTests
{
    [Fact]
    public void BackgroundSettingsLoadFromSettings()
    {
        var settings = new FakeSettingsService();
        settings.Current.KeepIndexUpdatedAfterClose = true;
        settings.Current.StartBackgroundIndexerAtSignIn = true;

        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            new FakeStartupRegistrationService());

        Assert.True(appSettings.KeepIndexUpdatedAfterClose);
        Assert.True(appSettings.StartBackgroundIndexerAtSignIn);
    }

    [Fact]
    public void FileSearchStartupIsOptInAndIndependentOfWorkerAndClosePreferences()
    {
        var settings = new FakeSettingsService();
        var startup = new FakeStartupRegistrationService();
        var model = new ApplicationSettingsViewModel(settings, new StatusBarViewModel(), startup);
        Assert.False(model.StartFileSearchAtSignIn);
        model.StartFileSearchAtSignIn = true;
        Assert.True(startup.FileSearchEnabled);
        Assert.True(settings.Current.StartFileSearchAtSignIn);
        Assert.False(settings.Current.KeepIndexUpdatedAfterClose);
        Assert.False(settings.Current.StartBackgroundIndexerAtSignIn);
        Assert.Equal(0, startup.DisableCallCount);
        model.StartBackgroundIndexerAtSignIn = true;
        model.SaveSettings();
        Assert.True(startup.FileSearchEnabled);
        Assert.Equal(1, startup.FileSearchUpdateCount);
        model.StartFileSearchAtSignIn = false;
        Assert.False(startup.FileSearchEnabled);
        Assert.False(settings.Current.StartFileSearchAtSignIn);
        Assert.True(startup.IsEnabled);
        Assert.True(settings.Current.StartBackgroundIndexerAtSignIn);
    }

    [Fact]
    public async Task OpeningSettingsRespectsWindowsStartupChangesWithoutRegisteringAgain()
    {
        var settings = new FakeSettingsService();
        settings.Current.StartFileSearchAtSignIn = true;
        var startup = new FakeStartupRegistrationService();
        var model = new ApplicationSettingsViewModel(settings, new StatusBarViewModel(), startup);
        Assert.True(model.StartFileSearchAtSignIn);
        await model.RefreshFileSearchStartupAsync();
        Assert.False(model.StartFileSearchAtSignIn);
        Assert.False(settings.Current.StartFileSearchAtSignIn);
        startup.FileSearchEnabled = true;
        await model.RefreshFileSearchStartupAsync();
        Assert.True(model.StartFileSearchAtSignIn);
        Assert.Equal(0, startup.FileSearchUpdateCount);
    }

    [Fact]
    public void FailedFileSearchStartupChangesKeepTheCurrentSettingAndExplainTheFailure()
    {
        var settings = new FakeSettingsService();
        var startup = new FakeStartupRegistrationService { ThrowOnEnable = true, ThrowOnDisable = true };
        var model = new ApplicationSettingsViewModel(settings, new StatusBarViewModel(), startup);
        model.StartFileSearchAtSignIn = true;
        Assert.False(model.StartFileSearchAtSignIn);
        Assert.False(settings.Current.StartFileSearchAtSignIn);
        Assert.Contains("blocked", model.FileSearchStartupSummary);
        startup.ThrowOnEnable = false;
        model.StartFileSearchAtSignIn = true;
        Assert.DoesNotContain("blocked", model.FileSearchStartupSummary);
        model.StartFileSearchAtSignIn = false;
        Assert.True(model.StartFileSearchAtSignIn);
        Assert.True(settings.Current.StartFileSearchAtSignIn);
        Assert.Contains("blocked", model.FileSearchStartupSummary);
        Assert.True(model.CanChangeFileSearchStartup);
    }

    [Fact]
    public void KeepIndexUpdatedAfterCloseTogglePersistsWithoutStartupRegistration()
    {
        var settings = new FakeSettingsService();
        var startup = new FakeStartupRegistrationService();
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            startup);

        appSettings.KeepIndexUpdatedAfterClose = true;

        Assert.True(settings.Current.KeepIndexUpdatedAfterClose);
        Assert.Equal(0, startup.EnableCallCount);
        Assert.Equal(0, startup.DisableCallCount);
    }

    [Fact]
    public void StartBackgroundIndexerAtSignInTogglePersistsAndUpdatesStartupRegistration()
    {
        var settings = new FakeSettingsService();
        var startup = new FakeStartupRegistrationService();
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            startup);

        appSettings.StartBackgroundIndexerAtSignIn = true;

        Assert.True(settings.Current.StartBackgroundIndexerAtSignIn);
        Assert.True(startup.IsEnabled);
        Assert.Equal(1, startup.EnableCallCount);
        Assert.Equal(0, startup.DisableCallCount);

        appSettings.StartBackgroundIndexerAtSignIn = false;

        Assert.False(settings.Current.StartBackgroundIndexerAtSignIn);
        Assert.False(startup.IsEnabled);
        Assert.Equal(1, startup.EnableCallCount);
        Assert.Equal(1, startup.DisableCallCount);
    }

    [Fact]
    public void RunInBackgroundRegistrationFailureDoesNotDiscardPersistedSetting()
    {
        var settings = new FakeSettingsService();
        var status = new StatusBarViewModel();
        var startup = new FakeStartupRegistrationService
        {
            ThrowOnEnable = true,
        };
        var appSettings = new ApplicationSettingsViewModel(settings, status, startup);

        appSettings.StartBackgroundIndexerAtSignIn = true;

        Assert.True(settings.Current.StartBackgroundIndexerAtSignIn);
        Assert.StartsWith("Settings saved, but startup registration failed", status.Text);
    }

    [Fact]
    public void RuntimeLimitSettingsPersistWithoutStartupRegistration()
    {
        var settings = new FakeSettingsService();
        var startup = new FakeStartupRegistrationService();
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            startup);

        appSettings.PauseIndexingOnBattery = true;
        appSettings.IndexOnlyWhenIdle = true;
        appSettings.IndexerCpuLimitPercent = 25;
        appSettings.IndexerDiskPauseMilliseconds = 100;

        Assert.True(settings.Current.PauseIndexingOnBattery);
        Assert.True(settings.Current.IndexOnlyWhenIdle);
        Assert.Equal(25, settings.Current.IndexerCpuLimitPercent);
        Assert.Equal(100, settings.Current.IndexerDiskPauseMilliseconds);
        Assert.Equal(0, startup.EnableCallCount);
        Assert.Equal(0, startup.DisableCallCount);
    }

    [Fact]
    public void OcrSettingsLoadNormalizeAndPersist()
    {
        var settings = new FakeSettingsService();
        settings.Current.OcrLanguageTag = " en-US ";
        settings.Current.OcrMaxPdfPages = 10_000;
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel());

        Assert.Equal("en-US", appSettings.OcrLanguageTag);
        Assert.Equal(ApplicationSettingsViewModel.MaximumOcrMaxPdfPages, appSettings.OcrMaxPdfPages);

        appSettings.OcrLanguageTag = " fr-FR ";
        appSettings.OcrMaxPdfPages = 0;

        Assert.Equal("fr-FR", settings.Current.OcrLanguageTag);
        Assert.Equal(0, settings.Current.OcrMaxPdfPages);
        Assert.Contains("no page limit", appSettings.OcrMaxPdfPagesSummary);
    }

    [Fact]
    public async Task SemanticModelSelectionPersistsAndInstallationIsExplicit()
    {
        var settings = new FakeSettingsService();
        var options = new EmbeddingModelPackOptions();
        var installer = new FakeEmbeddingModelPackInstaller();
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            semanticModelCatalog: new EmbeddingModelPackCatalog(),
            semanticModelInstaller: installer,
            semanticModelOptions: options);
        var selected = appSettings.SemanticModelPackOptions.Single(option => !option.IsDisabled && option.IsRecommended);

        appSettings.SemanticModelPack = selected;
        Assert.Equal(0, installer.InstallCallCount);
        appSettings.InstallSemanticModelCommand.Execute(null);
        await installer.InstallStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(selected.Id, settings.Current.SemanticModelPackId);
        Assert.Equal(selected.Id, options.SelectedModelPackId);
        Assert.Equal(selected.Id, installer.LastModelId);
        Assert.Equal(1, installer.InstallCallCount);
    }

    [Fact]
    public void GemmaSelectionRequiresLicenseBeforeInstallation()
    {
        var settings = new FakeSettingsService();
        var installer = new FakeEmbeddingModelPackInstaller();
        var appSettings = new ApplicationSettingsViewModel(settings, new StatusBarViewModel(),
            semanticModelCatalog: new EmbeddingModelPackCatalog(), semanticModelInstaller: installer);
        appSettings.SemanticModelPack = appSettings.SemanticModelPackOptions.Single(option => option.Id == "embeddinggemma-300m-q4-onnx");
        Assert.True(appSettings.RequiresSemanticModelLicense);
        Assert.False(appSettings.CanInstallSemanticModel);
        Assert.Equal(0, installer.InstallCallCount);
        appSettings.AcceptSemanticModelLicense = true;
        Assert.True(appSettings.CanInstallSemanticModel);
        appSettings.SemanticModelPack = SemanticModelPackOption.Disabled;
        Assert.False(appSettings.AcceptSemanticModelLicense);
        Assert.False(appSettings.CanInstallSemanticModel);
    }

    [Fact]
    public void DisablingSemanticModelPersistsWithoutStartingInstallation()
    {
        var settings = new FakeSettingsService();
        settings.Current.SemanticModelPackId = "bge-small-en-v1.5-onnx";
        var options = new EmbeddingModelPackOptions();
        var installer = new FakeEmbeddingModelPackInstaller();
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            semanticModelCatalog: new EmbeddingModelPackCatalog(),
            semanticModelInstaller: installer,
            semanticModelOptions: options);

        appSettings.SemanticModelPack = SemanticModelPackOption.Disabled;

        Assert.Empty(settings.Current.SemanticModelPackId);
        Assert.Empty(options.SelectedModelPackId);
        Assert.Equal(0, installer.InstallCallCount);
    }

    [Fact]
    public void ShortcutSettingsLoadAndPersist()
    {
        var settings = new FakeSettingsService();
        settings.Current.Shortcuts.FocusQuery = AppShortcutGesture.CtrlL;
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel());

        var binding = appSettings.ShortcutBindings.Single(item => item.Action == AppShortcutAction.FocusQuery);

        Assert.Equal(AppShortcutGesture.CtrlL, binding.Gesture);

        binding.SelectedShortcut = binding.ShortcutOptions.Single(option => option.Value == AppShortcutGesture.CtrlR);

        Assert.Equal(AppShortcutGesture.CtrlR, settings.Current.Shortcuts.FocusQuery);
    }

    [Fact]
    public void ResetShortcutDefaultsRestoresDefaultGestures()
    {
        var settings = new FakeSettingsService();
        settings.Current.Shortcuts.FocusQuery = AppShortcutGesture.Disabled;
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel());

        appSettings.ResetShortcutDefaultsCommand.Execute(null);

        var binding = appSettings.ShortcutBindings.Single(item => item.Action == AppShortcutAction.FocusQuery);
        Assert.Equal(AppShortcutGesture.CtrlF, binding.Gesture);
        Assert.Equal(AppShortcutGesture.CtrlF, settings.Current.Shortcuts.FocusQuery);
    }

    [Fact]
    public void QuickSearchShortcutSettingsLoadAndPersist()
    {
        var settings = new FakeSettingsService();
        settings.Current.QuickSearchShortcuts.PreviewSelectedResult = AppShortcutGesture.CtrlI;
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel());

        var binding = appSettings.QuickSearchShortcutBindings.Single(item =>
            item.Action == QuickSearchShortcutAction.PreviewSelectedResult);

        Assert.Equal(AppShortcutGesture.CtrlI, binding.Gesture);

        binding.SelectedShortcut = binding.ShortcutOptions.Single(option => option.Value == AppShortcutGesture.F4);

        Assert.Equal(AppShortcutGesture.F4, settings.Current.QuickSearchShortcuts.PreviewSelectedResult);
    }

    [Fact]
    public void ResetQuickSearchShortcutDefaultsRestoresDefaultGestures()
    {
        var settings = new FakeSettingsService();
        settings.Current.QuickSearchShortcuts.Close = AppShortcutGesture.Disabled;
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel());

        appSettings.ResetQuickSearchShortcutDefaultsCommand.Execute(null);

        var binding = appSettings.QuickSearchShortcutBindings.Single(item =>
            item.Action == QuickSearchShortcutAction.Close);
        Assert.Equal(AppShortcutGesture.Escape, binding.Gesture);
        Assert.Equal(AppShortcutGesture.Escape, settings.Current.QuickSearchShortcuts.Close);
    }

    [Fact]
    public void CustomThemeSelectionLoadsFromSettingsAndAppliesTheme()
    {
        var settings = new FakeSettingsService();
        settings.Current.CustomThemeFileName = "nord.json";
        var themeService = new FakeThemeService
        {
            Themes =
            [
                new CustomThemeInfo("Nord", "nord.json", @"C:\Themes\nord.json", AppTheme.Dark),
                new CustomThemeInfo("Gruvbox", "gruvbox.json", @"C:\Themes\gruvbox.json", AppTheme.Dark),
            ],
        };
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            themeService: themeService);

        Assert.Equal("nord.json", appSettings.SelectedCustomTheme?.FileName);

        appSettings.SelectedCustomTheme = appSettings.CustomThemes.Single(theme => theme.FileName == "gruvbox.json");

        Assert.Equal(1, themeService.SetCustomThemeCallCount);
        Assert.Equal("gruvbox.json", themeService.CurrentCustomThemeFileName);
    }

    [Fact]
    public void AppearanceUsesTheThemeServiceAndClearsThePreviousCustomSelection()
    {
        var settings = new FakeSettingsService();
        var themes = new FakeThemeService
        {
            Themes = [new CustomThemeInfo("Nord", "nord.json", @"C:\Themes\nord.json", AppTheme.Dark)]
        };
        var model = new ApplicationSettingsViewModel(settings, new StatusBarViewModel(), themeService: themes);
        model.SelectedCustomTheme = model.CustomThemes.Single();
        Assert.Equal("nord.json", themes.CurrentCustomThemeFileName);

        model.SelectedTheme = AppTheme.VisualStudio;

        Assert.Equal(AppTheme.VisualStudio, themes.CurrentTheme);
        Assert.Equal(themes.CurrentTheme, model.SelectedTheme);
        Assert.Null(model.SelectedCustomTheme);
        Assert.Null(themes.CurrentCustomThemeFileName);
        Assert.Equal(1, themes.SetThemeCallCount);
    }

    [Fact]
    public void UseBuiltInThemeClearsCustomThemeSelection()
    {
        var settings = new FakeSettingsService();
        settings.Current.Theme = AppTheme.VisualStudio;
        settings.Current.CustomThemeFileName = "nord.json";
        var themeService = new FakeThemeService
        {
            Themes =
            [
                new CustomThemeInfo("Nord", "nord.json", @"C:\Themes\nord.json", AppTheme.Dark),
            ],
        };
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            themeService: themeService);

        appSettings.UseBuiltInThemeCommand.Execute(null);

        Assert.Null(appSettings.SelectedCustomTheme);
        Assert.Equal(1, themeService.SetThemeCallCount);
        Assert.Equal(AppTheme.VisualStudio, themeService.CurrentTheme);
    }

    [Fact]
    public void StyleSelectionLoadsAppliesAndPersists()
    {
        var settings = new FakeSettingsService();
        settings.Current.Style = AppStyle.Compact;
        var styleService = new FakeStyleService();
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            styleService: styleService);

        Assert.Equal(AppStyle.Compact, appSettings.SelectedStyle.Value);

        appSettings.SelectedStyle = appSettings.StyleOptions.Single(option => option.Value == AppStyle.Comfortable);

        Assert.Equal(1, styleService.SetStyleCallCount);
        Assert.Equal(AppStyle.Comfortable, styleService.CurrentStyle);
        Assert.Equal(AppStyle.Comfortable, settings.Current.Style);
    }

    [Fact]
    public void VelaStyleSelectionLoadsWithSummary()
    {
        var settings = new FakeSettingsService();
        settings.Current.Style = AppStyle.Vela;
        var appSettings = new ApplicationSettingsViewModel(
            settings,
            new StatusBarViewModel(),
            styleService: new FakeStyleService());

        Assert.Contains(appSettings.StyleOptions, option =>
            option.Value == AppStyle.Vela &&
            option.DisplayName == "Vela");
        Assert.Equal(AppStyle.Vela, appSettings.SelectedStyle.Value);
        Assert.Equal(
            "Vela uses the compact concept palette, tighter cards, and denser panels.",
            appSettings.StyleSummary);
    }
}
