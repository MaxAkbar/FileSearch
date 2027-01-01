using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileSearch.Core.Engine;
using FileSearch.Core.Extractors;
using FileSearch.Core.Queries;
using FileSearch.Core.Walker;
using FileSearch.Gui;
using FileSearch.Gui.Services;
using FileSearch.Gui.Settings;
using FileSearch.Gui.Tests;
using FileSearch.Gui.ViewModels;

internal static class SettingsSmoke
{
    public static async Task RunAsync(string output)
    {
        var settings = new FakeSettingsService();
        settings.Current.SidebarPageSize = 13;
        settings.Current.IndexedLocations.Add(new IndexedLocationSettings { Root = @"C:\Work\Documents" });
        settings.Current.IndexedLocations.Add(new IndexedLocationSettings { Root = @"D:\Research\Notes" });
        var status = new StatusBarViewModel();
        var themes = new FakeThemeService();
        var installer = new FakeEmbeddingModelPackInstaller();
        await using var volumes = new Program.ProbeVolumeIndex
        {
            Candidates = [new(@"C:\", "Windows", "NTFS", 0, true, null)]
        };
        using var drives = new DriveNameIndexViewModel(volumes, settings, new InlineDispatcher(), status);
        var styles = new FakeStyleService();
        var startup = new FakeStartupRegistrationService();
        var model = new ApplicationSettingsViewModel(settings, status, startup, themeService: themes, styleService: styles,
            semanticModelCatalog: new EmbeddingModelPackCatalog(), semanticModelInstaller: installer, driveNameIndex: drives);
        var launcher = new FakeFileLauncher();
        var history = new HistoryViewModel(settings, model, status);
        var plain = new PlainTextExtractor();
        var registry = new ExtractorRegistry([plain], plain);
        using var search = new SearchViewModel(new Searcher(new FileWalker(), registry), registry, new QueryFactory(),
            new FakePreviewService(), launcher, settings, new FakeFileTypeOptionsStore(), new FakeFolderPicker(), history, status);
        using var index = new IndexViewModel(new FakeFileIndex(), new FakeIndexingService(), settings, model, launcher,
            new InlineDispatcher(), search, status);
        var main = new MainViewModel(search, index, history, model, status, null!, themes, styles, new FakeShellIntegrationService());
        var owner = new MainWindow
        {
            DataContext = main, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000
        };
        var window = new SettingsWindow
        {
            DataContext = model, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000
        };
        try
        {
            owner.Show();
            window.Owner = owner;
            window.Show();
            var tabs = (TabControl)window.FindName("Categories");
            var done = (Button)window.FindName("Done");
            string[] expected = ["General", "Appearance", "Quick Search", "Shortcuts", "Smart Search", "OCR", "Indexing"];
            Require(tabs.Items.Cast<TabItem>().Select(t => t.Header).SequenceEqual(expected), "Settings categories are incomplete.");
            foreach (var compact in new[] { false, true })
            {
                if (compact)
                {
                    window.Width = window.MinWidth;
                    window.Height = window.MinHeight;
                    ModernWpf.ThemeManager.Current.ApplicationTheme = ModernWpf.ApplicationTheme.Dark;
                    foreach (var resource in new[] { "Styles/Compact.xaml", "Themes/AtlasDark.xaml" })
                        window.Resources.MergedDictionaries.Add(new ResourceDictionary
                            { Source = new Uri("pack://application:,,,/FileSearch.Gui;component/" + resource) });
                }

                foreach (TabItem tab in tabs.Items)
                {
                    tabs.SelectedItem = tab;
                    var page = (ScrollViewer)tab.Content;
                    page.ScrollToTop();
                    await Settle();
                    var title = (string)tab.Header;
                    var image = title.Replace(" ", "-").ToLowerInvariant() + (compact ? "-compact" : "");
                    Save(window, Path.ChangeExtension(output, image + ".png"));
                    Require(page.IsVisible && page.DataContext == model && done.IsVisible, title + " is inaccessible.");
                    Require(page.ScrollableWidth == 0, title + " requires horizontal scrolling.");
                    var controls = Descendants(page).OfType<Control>().ToList();
                    T Find<T>(string name) where T : Control =>
                        controls.OfType<T>().Single(c => AutomationProperties.GetName(c) == name);
                    switch (title)
                    {
                        case "General":
                            var taskbar = Find<CheckBox>("Show FileSearch in the taskbar");
                            Require(taskbar.IsChecked == !compact && window.ShowInTaskbar == !compact,
                                "The taskbar switch lost its saved state.");
                            taskbar.SetCurrentValue(ToggleButton.IsCheckedProperty, compact);
                            await Settle();
                            Require(settings.Current.ShowInTaskbar == compact && window.ShowInTaskbar == compact && window.IsVisible,
                                "Taskbar visibility did not update immediately or closed the settings window.");
                            var autostart = Find<CheckBox>("Start FileSearch when Windows starts");
                            Require(autostart.IsEnabled && autostart.IsChecked == compact, "FileSearch startup state was lost.");
                            startup.ThrowOnEnable = startup.ThrowOnDisable = true;
                            autostart.SetCurrentValue(ToggleButton.IsCheckedProperty, !compact);
                            await Settle();
                            Require(autostart.IsChecked == compact && model.FileSearchStartupSummary.Contains("blocked"),
                                "FileSearch startup switch did not revert after Windows refused the change.");
                            startup.ThrowOnEnable = startup.ThrowOnDisable = false;
                            autostart.SetCurrentValue(ToggleButton.IsCheckedProperty, !compact);
                            Require(settings.Current.StartFileSearchAtSignIn == !compact && startup.FileSearchEnabled == !compact &&
                                    startup.FileSearchUpdateCount == (compact ? 4 : 2), "FileSearch startup did not save.");
                            var size = Find<ComboBox>("Sidebar page size");
                            Require(Equals(size.SelectedItem, compact ? 17 : 13), "Sidebar page size was lost.");
                            size.SetCurrentValue(Selector.SelectedItemProperty, 17);
                            Require(settings.Current.SidebarPageSize == 17, "Page size did not save.");
                            var sidebar = (ColumnDefinition)owner.FindName("SidebarColumn");
                            var original = sidebar.Width;
                            sidebar.Width = new GridLength(original.Value + 50);
                            search.PreviewPaneWidth = 405;
                            controls.OfType<Button>().Single(b => Equals(b.Content, "Reset widths"))
                                .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                            Require(sidebar.Width == original && search.PreviewPaneWidth == 0, "Reset widths did not restore both panes.");
                            break;
                        case "Appearance":
                            var theme = Find<ComboBox>("Theme");
                            theme.SetCurrentValue(Selector.SelectedValueProperty, AppTheme.Dark);
                            Require(themes.CurrentTheme == AppTheme.Dark && main.IsDarkThemeSelected, "The View menu did not follow Settings.");
                            main.ApplyThemeCommand.Execute("System");
                            Require(Equals(theme.SelectedValue, AppTheme.System), "Settings did not follow the View menu.");
                            break;
                        case "Quick Search":
                            var remember = Find<CheckBox>("Remember last scope");
                            bool previous = model.QuickSearchRememberLastScope;
                            remember.SetCurrentValue(ToggleButton.IsCheckedProperty, !previous);
                            Require(settings.Current.QuickSearchRememberLastScope != previous, "Quick Search toggle did not save.");
                            Require(controls.OfType<CheckBox>().Count(c => c.DataContext is QuickSearchTargetsViewModel) == 3,
                                "Quick Search target choices are missing.");
                            Require(controls.OfType<ComboBox>().Count() == model.QuickSearchShortcutBindings.Count + 2,
                                "Quick shortcuts are missing.");
                            Require(controls.OfType<CheckBox>().Count(c => c.DataContext is QuickIndexedLocationSelection) == 2,
                                "Configured locations are missing.");
                            break;
                        case "Shortcuts":
                            Require(controls.OfType<ComboBox>().Count() == model.ShortcutBindings.Count, "Main shortcuts are missing.");
                            break;
                        case "Smart Search":
                            var packs = Find<ComboBox>("Local embedding model");
                            packs.SetCurrentValue(Selector.SelectedItemProperty,
                                model.SemanticModelPackOptions.Single(item => item.Id == "embeddinggemma-300m-q4-onnx"));
                            await Settle();
                            Save(window, Path.ChangeExtension(output, image + "-license.png"));
                            Require(Find<CheckBox>("Accept Gemma terms").IsVisible && !model.CanInstallSemanticModel && installer.InstallCallCount == 0,
                                "Model selection must retain the license requirement without starting a download.");
                            break;
                        case "OCR":
                            Find<TextBox>("OCR language").SetCurrentValue(TextBox.TextProperty, "en-US");
                            Require(settings.Current.OcrLanguageTag == "en-US", "OCR language did not save.");
                            break;
                        case "Indexing":
                            Require(controls.OfType<Button>().Any(button => button.Command == drives.Drives.Single().RebuildCommand),
                                "Drive controls are missing.");
                            break;
                    }
                    if (page.ScrollableHeight <= 0) continue;
                    page.ScrollToEnd();
                    await Settle();
                    Require(page.VerticalOffset > 0 && done.IsVisible, "Scrolling hid the footer on " + title);
                    Save(window, Path.ChangeExtension(output, image + "-end.png"));
                }
            }
            File.WriteAllText(output, JsonSerializer.Serialize(new { categories = expected, testedMinimumSize = true, modelDownloads = installer.InstallCallCount }));
        }
        finally { window.Close(); owner.Close(); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Settle()
    {
        await Task.Delay(100);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static void Save(Window window, string path)
    {
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
