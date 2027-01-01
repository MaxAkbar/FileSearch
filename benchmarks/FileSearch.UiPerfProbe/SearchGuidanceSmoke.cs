using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileSearch.Core.Engine;
using FileSearch.Core.Extractors;
using FileSearch.Core.Indexing;
using FileSearch.Core.Queries;
using FileSearch.Core.Replacement;
using FileSearch.Core.Walker;
using FileSearch.Gui;
using FileSearch.Gui.Services;
using FileSearch.Gui.Settings;
using FileSearch.Gui.Tests;
using FileSearch.Gui.ViewModels;
using Microsoft.Data.Sqlite;

internal static class SearchGuidanceSmoke
{
    public static async Task RunAsync(string output)
    {
        string work = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "guidance-fixtures", Guid.NewGuid().ToString("N"));
        string root = Path.Combine(work, "documents");
        Directory.CreateDirectory(root);
        string knownFile = Path.Combine(root, "renewal-agreement.txt");
        string databasePath = Path.Combine(root, "records.sqlite");
        await File.WriteAllTextAsync(knownFile, "ordinary agreement contents");
        await CreateDatabaseAsync(databasePath);
        string[] sources = [knownFile, databasePath];
        var hashes = sources.ToDictionary(path => path, Hash);

        ModernWpf.ThemeManager.Current.ApplicationTheme = ModernWpf.ApplicationTheme.Light;
        var settings = new FakeSettingsService();
        settings.Current.UseIndex = false;
        var status = new StatusBarViewModel();
        var appSettings = new ApplicationSettingsViewModel(settings, status);
        var history = new HistoryViewModel(settings, appSettings, status);
        var launcher = new FakeFileLauncher();
        var plain = new PlainTextExtractor();
        var registry = new ExtractorRegistry([plain, new DatabaseExtractor()], plain);
        using var fileIndex = new CSharpDbFileIndex(new FileIndexOptions { DatabasePath = Path.Combine(work, "index", "probe.db") },
            new FileWalker(), registry);
        var live = new Searcher(new FileWalker(), registry);
        var indexed = new IndexedSearcher(live, fileIndex, new IndexCoverageService(fileIndex));
        using var search = new SearchViewModel(indexed, registry, new QueryFactory(), new FilePreviewService(registry), launcher,
            settings, new FakeFileTypeOptionsStore(), new FakeFolderPicker(), history, status);
        using var index = new IndexViewModel(fileIndex, new FakeIndexingService(), settings, appSettings, launcher,
            new InlineDispatcher(), search, status);
        using var replacements = new ReplacementService(new() { BackupDirectory = Path.Combine(work, "backups") });
        using var replacement = new ReplacementViewModel(replacements, search, settings, history, status);
        var main = new MainViewModel(search, index, history, appSettings, status, null!, new FakeThemeService(),
            new FakeStyleService(), new FakeShellIntegrationService(), replacement);
        var window = new MainWindow
        {
            DataContext = main, Width = 1440, Height = 900, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
        };
        var checks = new List<object>();
        try
        {
            window.Show();
            await Settle();
            search.SearchPath = @"C:\Projects\Atlas\Planning\2026\Launch documents";
            search.QueryText = "launch plan";
            search.SearchMode = QueryMode.PlainText;
            await Settle();
            checks.Add(await CheckSplitter(window, output));
            checks.Add(await CheckMenu(window, output));
            search.SearchPath = root;
            search.QueryText = "john smith";
            search.SearchMode = QueryMode.Unified;
            await Settle();
            Require(search.QueryMeaningText.Contains("AND", StringComparison.Ordinal), "Implicit AND was not explained.");
            CheckBindings(window, search);
            string andMeaning = search.QueryMeaningText;
            search.QueryText = "john OR smith";
            await Settle();
            Require(search.QueryMeaningText.Contains("OR", StringComparison.Ordinal) && search.QueryMeaningText != andMeaning,
                "Changing to OR did not update the interpretation.");
            string orMeaning = search.QueryMeaningText;
            search.QueryText = "\"john smith\"";
            await Settle();
            Require(search.QueryMeaningText.Contains("phrase", StringComparison.OrdinalIgnoreCase), "Quoted phrase was not explained.");
            string phraseMeaning = search.QueryMeaningText;
            search.QueryText = "john OR smith";
            search.SearchMode = QueryMode.PlainText;
            await Settle();
            Require(search.QueryText == "john OR smith" && search.QueryMeaningText.Contains("literal", StringComparison.OrdinalIgnoreCase),
                "Plain text mode rewrote or misrepresented the query.");
            checks.Add(new { check = "live-mode-explanations", andMeaning, orMeaning, phraseMeaning, literalMeaning = search.QueryMeaningText });

            var toggle = (ToggleButton)window.FindName("SearchOptionsButton");
            var popup = (Popup)window.FindName("SearchOptionsPopup");
            var panel = (FrameworkElement)popup.Child;
            var results = (FrameworkElement)window.FindName("ResultsArea");
            Rect ResultsBounds() => results.TransformToAncestor(window).TransformBounds(new Rect(results.RenderSize));
            var originalBounds = ResultsBounds();
            var togglePeer = (IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!;
            togglePeer.Toggle();
            await Settle();
            Require(popup.IsOpen && popup.PlacementTarget == toggle && originalBounds == ResultsBounds(),
                "Opening Search options moved the results or failed to anchor to the button.");
            var modes = Descendants(panel).OfType<RadioButton>().ToArray();
            Require(modes.Length == search.AvailableModes.Count && modes.Single(mode => mode.IsChecked == true).Content.Equals("Plain text"),
                "The match choices did not reflect the current mode.");
            Save(panel, ImagePath(output, "search-options"));
            modes.Single(mode => Equals(mode.Content, "Semantic")).SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            await Settle();
            Require(search.IsSemanticMode && search.UseIndex && ((FrameworkElement)panel.FindName("SemanticResultControls")).IsVisible,
                "Semantic mode did not reveal the score and file limits.");
            Save(panel, ImagePath(output, "semantic-options"));
            var after = (DatePicker)panel.FindName("After");
            after.IsDropDownOpen = true;
            await Settle();
            Require(popup.IsOpen && after.IsDropDownOpen, "Opening the calendar dismissed the options.");
            after.SetCurrentValue(DatePicker.SelectedDateProperty, DateTime.Today);
            after.IsDropDownOpen = false;
            Require(search.ModifiedAfterEnabled && search.ModifiedAfter == DateTime.Today, "Selecting a date did not enable it.");
            after.SetCurrentValue(DatePicker.SelectedDateProperty, null);
            Require(!search.ModifiedAfterEnabled, "Clearing the date did not clear the limit.");
            var reset = Descendants(panel).OfType<Button>().Single(b => Equals(b.Content, "Reset to defaults"));
            reset.Command.Execute(null);
            await Settle();
            Require(popup.IsOpen && search.SearchMode == QueryMode.Unified && !search.UseIndex,
                "Reset did not restore the default matching options.");
            SelectPreset(window, "Find a file");
            Require(search.QueryText == "john OR smith" && search.CurrentSearchTargets.SequenceEqual([SearchTarget.FileNames]),
                "Filename preset changed the query or selected the wrong target.");
            search.QueryText = "renewal-agreement";
            var start = (Button)panel.FindName("StartSearch");
            Require(start.Command == search.SearchCommand && start.IsEnabled, "The popup Search button is disconnected.");
            ((IInvokeProvider)new ButtonAutomationPeer(start).GetPattern(PatternInterface.Invoke)!).Invoke();
            await Settle();
            if (search.SearchCommand.ExecutionTask is { } running) await running;
            await Settle();
            Require(!popup.IsOpen && toggle.IsChecked == false, "Starting a search left the popup open.");
            Require(search.Files.Any(file => file.FullPath == knownFile), "Fresh-profile filename search did not find the generated file.");
            checks.Add(new { check = "fresh-filename-search", files = search.Files.Count, route = search.SearchCoverageText });

            search.QueryText = "john smith";
            togglePeer.Toggle();
            await Settle();
            SelectPreset(window, "Database values");
            Require(search.QueryText == "john smith" && search.CurrentSearchTargets.SequenceEqual([SearchTarget.Content]) &&
                    search.EnableDocumentExtraction && !search.EnableImageOcr && search.SearchMode == QueryMode.PlainText,
                "Database preset did not establish a literal per-cell search without optional OCR.");
            await SearchAsync(search);
            AssertDatabaseHit(search, databasePath, HitRoute.Live);
            Require(search.SearchScopeText.Contains("cell", StringComparison.OrdinalIgnoreCase), "Database cell scope is not visible.");
            checks.Add(new { check = "fresh-database-value-search", route = search.SearchCoverageText, scope = search.SearchScopeText });
            originalBounds = ResultsBounds();
            togglePeer.Toggle();
            await Settle();
            Require(popup.IsOpen && originalBounds == ResultsBounds(), "The popup shifted populated results.");
            Save(panel, ImagePath(output, "options"));
            popup.SetCurrentValue(Popup.IsOpenProperty, false);
            await Settle();
            Require(!search.IsSearchOptionsVisible && toggle.IsChecked == false, "Popup dismissal left the button selected.");
            checks.Add(new { check = "search-options-overlay", stationaryResults = true, resetAndSearch = true });

            search.UseIndex = true;
            await SearchAsync(search);
            AssertDatabaseHit(search, databasePath, HitRoute.Live);
            Require(search.SearchCoverageText.Contains("does not cover", StringComparison.OrdinalIgnoreCase) &&
                    search.SearchCoverageText.Contains("live", StringComparison.OrdinalIgnoreCase),
                "Missing-index fallback reason was not retained after search completion.");
            checks.Add(new { check = "missing-index-fallback", route = search.SearchCoverageText });

            var walkerOptions = GetWalkerOptions(search) with
            {
                IncludeGlobs = [], ExcludeGlobs = [], MinFileSizeBytes = 0, MaxFileSizeBytes = 0,
                ModifiedAfterUtc = null, ModifiedBeforeUtc = null,
            };
            await fileIndex.BuildOrRefreshAsync(new IndexRequest(root, walkerOptions), CancellationToken.None);
            var location = new IndexedLocationSettings { Root = root, Recursive = true, EnableDocumentExtraction = true };
            settings.Current.IndexedLocations.Add(location);
            index.IndexedLocations.Add(location);
            search.SearchPath = root + Path.DirectorySeparatorChar;
            search.SearchPath = root;
            await SearchAsync(search);
            AssertDatabaseHit(search, databasePath, HitRoute.Indexed);
            Require(search.SearchCoverageText.Contains("index", StringComparison.OrdinalIgnoreCase), "Covered search route is not visible.");
            checks.Add(new { check = "covered-database-value-search", route = search.SearchCoverageText });

            search.SearchMode = QueryMode.Unified;
            search.QueryText = "alpha beta";
            await SearchAsync(search);
            Require(search.TotalHits == 0, "AND incorrectly combined separate database columns in one record.");
            checks.Add(new { check = "database-and-stays-within-cell", hits = search.TotalHits });
            search.QueryText = "john smith";
            search.SearchMode = QueryMode.PlainText;
            await SearchAsync(search);
            AssertDatabaseHit(search, databasePath, HitRoute.Indexed);
            search.IsSearchOptionsVisible = false;
            await Settle();
            CheckBindings(window, search);
            checks.Add(CheckLayout(window, "wide"));
            Save(window, ImagePath(output, "wide"));
            window.Width = window.MinWidth;
            window.Height = 760;
            await Settle();
            search.IsSearchOptionsVisible = true;
            await Settle();
            string minimumQuery = search.QueryText;
            SelectPreset(window, "Find a file");
            Require(search.QueryText == minimumQuery && search.CurrentSearchTargets.SequenceEqual([SearchTarget.FileNames]),
                "The minimum-width filename choice rewrote the query or selected the wrong target.");
            SelectPreset(window, "Find content");
            Require(search.QueryText == minimumQuery && search.CurrentSearchTargets.SequenceEqual([SearchTarget.Content]),
                "The minimum-width content choice rewrote the query or selected the wrong target.");
            SelectPreset(window, "Database values");
            Require(search.QueryText == minimumQuery && search.CurrentSearchTargets.SequenceEqual([SearchTarget.Content]) &&
                    search.EnableDocumentExtraction && search.SearchMode == QueryMode.PlainText,
                "The minimum-width database choice did not restore the expected search.");
            checks.Add(new { check = "minimum-width-starting-choices", allThreeAccessible = true, queryPreserved = true });
            Save(panel, ImagePath(output, "minimum-options"));
            var options = (ScrollViewer)panel.FindName("OptionsScroll");
            options.ScrollToEnd();
            await Settle();
            CheckWindowBounds(panel, start, "Search in a short popup");
            Require(start.IsVisible && options.VerticalOffset > 0, "The popup body must scroll in short windows.");
            Save(panel, ImagePath(output, "options-scrolled"));
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel)!, Environment.TickCount, Key.Escape)
                { RoutedEvent = Keyboard.KeyDownEvent };
            panel.RaiseEvent(escape);
            Require(escape.Handled && !search.IsSearchOptionsVisible, "Escape failed to dismiss search options.");
            await SearchAsync(search);
            AssertDatabaseHit(search, databasePath, HitRoute.Indexed);
            CheckBindings(window, search);
            checks.Add(CheckLayout(window, "minimum"));
            Save(window, ImagePath(output, "minimum"));

            ModernWpf.ThemeManager.Current.ApplicationTheme = ModernWpf.ApplicationTheme.Dark;
            foreach (var resource in new[] { "Styles/Compact.xaml", "Themes/AtlasDark.xaml" })
                window.Resources.MergedDictionaries.Add(new ResourceDictionary
                    { Source = new Uri($"pack://application:,,,/FileSearch.Gui;component/{resource}") });
            await Settle();
            checks.Add(CheckLayout(window, "compact-dark"));
            SaveHeader(window, ImagePath(output, "compact-dark"));
            replacement.ToggleCommand.Execute(null);
            togglePeer.Toggle();
            await Settle();
            Require(popup.IsOpen && start.Command == replacement.FindCommand && !modes.Any(mode => mode.IsVisible),
                "The popup should use the find command and replacement options in Replace mode.");
            Save(panel, ImagePath(output, "replace-options-dark"));
            replacement.MatchCase = true;
            reset.Command.Execute(null);
            Require(!replacement.MatchCase && search.UseIndex && search.SearchMode == QueryMode.PlainText,
                "Reset in Replace should leave hidden matching settings alone.");
            search.IsSearchOptionsVisible = false;
            replacement.ToggleCommand.Execute(null);

            SelectFindContentWithoutRewriting(search);
            await CheckSavedSearchReselection(window, history);
            checks.Add(new { check = "reload-same-saved-search-after-clear" });
            bool unchanged = sources.All(path => Hash(path) == hashes[path]);
            Require(unchanged, "A generated source file changed during read-only searching.");
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
            {
                fixtureRoot = root, sourcesUnchanged = unchanged, optionalOcrEnabled = search.EnableImageOcr,
                installedModelsRequired = false, powerToysRequired = false,
                scope = "Real main-window controls and generated files with fake settings/shell services; not physical input or OS-cold timing.",
                checks,
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { window.Close(); }
    }

    private static async Task CheckSavedSearchReselection(MainWindow window, HistoryViewModel history)
    {
        var section = (FrameworkElement)window.FindName("SavedSection");
        var toggle = Descendants(window).OfType<ToggleButton>().Single(b => b.CommandParameter == section);
        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        await Settle();
        var list = Descendants(section).OfType<ListBox>().Single();
        var saved = history.SavedSearches.First(item => item.QueryText == "renewal-agreement");
        var query = (TextBox)window.FindName("QueryBox");
        var clear = Descendants(window).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Clear search");
        list.SetCurrentValue(Selector.SelectedItemProperty, saved);
        await Settle();
        Require(list.IsVisible && query.Text == saved.QueryText && clear.IsVisible, "Saved search did not load.");
        ((IInvokeProvider)new ButtonAutomationPeer(clear).GetPattern(PatternInterface.Invoke)!).Invoke();
        await Settle();
        Require(query.Text.Length == 0, "The clear button did not empty the search field.");
        list.SetCurrentValue(Selector.SelectedItemProperty, saved);
        await Settle();
        Require(query.Text == saved.QueryText, "Selecting the same saved search after clearing did not reload it.");
    }

    private static void SelectFindContentWithoutRewriting(SearchViewModel search)
    {
        string query = search.QueryText;
        search.FindContentCommand.Execute(null);
        Require(search.QueryText == query && search.CurrentSearchTargets.SequenceEqual([SearchTarget.Content]),
            "Content preset rewrote the query or selected the wrong target.");
    }

    private static async Task CreateDatabaseAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE Records (Id INTEGER PRIMARY KEY, Notes TEXT, Owner TEXT); " +
            "INSERT INTO Records VALUES (1, 'alpha', 'beta'); INSERT INTO Records VALUES (2, 'john smith renewal-9342', 'ordinary owner');";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SearchAsync(SearchViewModel search)
    {
        await search.SearchCommand.ExecuteAsync(null);
        await Settle();
        Require(!search.IsSearching, "Search did not complete.");
    }

    private static WalkerOptions GetWalkerOptions(SearchViewModel search) =>
        (WalkerOptions)typeof(SearchViewModel).GetMethod("BuildWalkerOptions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(search, [SearchTarget.Content])!;

    private static void AssertDatabaseHit(SearchViewModel search, string path, HitRoute route)
    {
        var hits = search.Files.SelectMany(file => file.Hits).Where(hit => hit.Database is not null).ToArray();
        Require(hits.Length == 1 && hits[0].Path == path && hits[0].Database!.Table == "Records" &&
                hits[0].Database!.RowNumber == 2 && hits[0].Database!.Column == "Notes" && hits[0].Route == route,
            "Database search lost the expected file, table, row, column or route.");
    }

    private static void SelectPreset(Window window, string label)
    {
        var panel = (FrameworkElement)((Popup)window.FindName("SearchOptionsPopup")).Child;
        var button = Descendants(panel).OfType<Button>().Single(candidate => Equals(candidate.Content, label));
        Require(button.IsVisible && button.Command?.CanExecute(button.CommandParameter) == true, "Starting choice is unavailable: " + label);
        Require(!string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)), "Starting choice lacks an accessible name: " + label);
        CheckWindowBounds(panel, button, "Starting choice " + label);
        button.Command!.Execute(button.CommandParameter);
    }

    private static void CheckBindings(MainWindow window, SearchViewModel search)
    {
        var summary = (TextBlock)window.FindName("SearchSummary");
        Require(summary.IsVisible && summary.Text == $"{search.SearchContextText} · {search.QueryMeaningText}",
            "The visible search summary is out of date: " + summary.Text);
        var details = (ToolTip)summary.ToolTip;
        details.PlacementTarget = summary;
        details.IsOpen = true;
        details.UpdateLayout();
        foreach (var (name, expected) in new[]
                 { ("SearchMeaningText", search.QueryMeaningText), ("SearchScopeText", search.SearchScopeText), ("SearchCoverageText", search.SearchCoverageDetails) })
        {
            var block = (TextBlock)window.FindName(name);
            Require(block is not null && block.Text == expected && BindingOperations.GetBindingExpression(block, TextBlock.TextProperty)?.HasError == false,
                "Guidance binding failed: " + name);
            Require(!string.IsNullOrWhiteSpace(AutomationProperties.GetName(block!)), "Guidance lacks an accessible name: " + name);
        }
        details.IsOpen = false;
    }

    private static async Task<object> CheckMenu(MainWindow window, string output)
    {
        var menu = (Menu)window.FindName("MainMenu");
        var search = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "_Search"));
        Require(menu.ActualHeight <= (double)window.FindResource("AppDensity.TitleBarMinHeight"),
            "The menu is taller than the window caption.");
        search.IsSubmenuOpen = true;
        await Settle();
        var popup = (Popup)search.Template.FindName("PART_Popup", search);
        var quick = (MenuItem)window.FindName("QuickSearchMenuItem");
        Require(popup.IsOpen && quick.IsVisible && !string.IsNullOrEmpty(quick.InputGestureText),
            "Quick Search or its configured shortcut is missing from the Search menu.");
        Save((FrameworkElement)popup.Child, ImagePath(output, "search-menu"));
        search.IsSubmenuOpen = false;
        await Settle();
        return new { check = "search-menu", menu.ActualHeight, quick.InputGestureText };
    }

    private static async Task<object> CheckSplitter(MainWindow window, string output)
    {
        var splitter = (GridSplitter)window.FindName("SearchFieldSplitter");
        var path = (TextBox)window.FindName("SearchPathBox");
        var query = (TextBox)window.FindName("QueryBox");
        var peer = new GridSplitterAutomationPeer(splitter);
        var resize = (ITransformProvider)peer.GetPattern(PatternInterface.Transform)!;
        double original = path.ActualWidth, queryWidth = query.ActualWidth;
        Require(path.ExtentWidth > path.ViewportWidth && Equals(path.ToolTip, path.Text),
            "Expected a long folder path and a full-path tooltip.");
        SaveHeader(window, ImagePath(output, "default-path"));
        resize.Move(250, 0);
        await Settle();
        double expanded = path.ActualWidth;
        Require(expanded > Math.Max(250, original + 100) && query.ActualWidth < queryWidth,
            "The splitter did not give the folder field the available query space.");
        Require(path.ExtentWidth <= path.ViewportWidth + 1, "The expanded folder field still clips the sample path.");
        SaveHeader(window, ImagePath(output, "expanded-path"));
        resize.Move(3000, 0);
        await Settle();
        Require(query.ActualWidth > 60, "The search text disappeared at the widest path setting.");
        CheckLayout(window, "widest path");
        splitter.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = Control.MouseDoubleClickEvent });
        await Settle();
        Require(Math.Abs(original - path.ActualWidth) < 2, "Double-click failed to reset the folder width.");
        var right = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Right)
            { RoutedEvent = Keyboard.KeyDownEvent };
        splitter.RaiseEvent(right);
        await Settle();
        Require(right.Handled && path.ActualWidth > original, "Arrow keys did not resize the folder field.");
        resize.Move(original - path.ActualWidth, 0);
        await Settle();
        return new { check = "resize-and-reset-path", original, expanded, reset = path.ActualWidth };
    }

    private static object CheckLayout(MainWindow window, string layout)
    {
        var panel = (FrameworkElement)window.FindName("SearchGuidancePanel");
        var results = (FrameworkElement)window.FindName("ResultsArea");
        var bounds = panel.TransformToAncestor(window).TransformBounds(new Rect(panel.RenderSize));
        var resultBounds = results.TransformToAncestor(window).TransformBounds(new Rect(results.RenderSize));
        Require(panel.IsVisible && panel.ActualHeight > 24 && bounds.Left >= 0 && bounds.Right <= window.ActualWidth + 1 &&
                bounds.Bottom <= resultBounds.Top + 1 && results.ActualHeight > 120,
            "Guidance is clipped or overlaps results in the " + layout + " layout.");
        var types = (FrameworkElement)window.FindName("FileTypesButton");
        var start = (FrameworkElement)window.FindName("SearchStartButton");
        Require(types.TranslatePoint(new Point(types.ActualWidth, 0), window).X < start.TranslatePoint(new Point(), window).X,
            "The file type picker overlaps the Search button.");
        var headerControls = new List<object>();
        foreach (string name in new[] { "SearchPathBox", "SearchFieldSplitter", "QueryBox", "FileTypesButton", "SearchStartButton", "SearchSummary", "SaveSearchButton", "SearchOptionsButton" })
        {
            var control = (FrameworkElement)window.FindName(name);
            Require(control is not null && control.IsVisible && control.ActualWidth > 8 && control.ActualHeight > 8,
                "Search header control is unavailable in the " + layout + " layout: " + name);
            var controlBounds = CheckWindowBounds(window, control!, name + " in " + layout);
            headerControls.Add(new { name, left = controlBounds.Left, top = controlBounds.Top, width = controlBounds.Width, height = controlBounds.Height });
        }
        return new { check = "layout", layout, width = window.ActualWidth, height = window.ActualHeight,
            panelWidth = panel.ActualWidth, panelHeight = panel.ActualHeight, resultsHeight = results.ActualHeight, headerControls };
    }

    private static Rect CheckWindowBounds(FrameworkElement window, FrameworkElement control, string description)
    {
        var bounds = control.TransformToAncestor(window).TransformBounds(new Rect(control.RenderSize));
        Require(bounds.Left >= -1 && bounds.Top >= -1 && bounds.Right <= window.ActualWidth + 1 && bounds.Bottom <= window.ActualHeight + 1,
            "Control extends outside the window: " + description);
        return bounds;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static string ImagePath(string output, string suffix) => Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output) + "-" + suffix + ".png");
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Settle() { await Task.Delay(120); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
    private static void SaveHeader(Window window, string path)
    {
        var actions = (FrameworkElement)window.FindName("SearchGuidancePanel");
        var bottom = actions.TranslatePoint(new Point(0, actions.ActualHeight), window).Y + actions.Margin.Bottom;
        Save((FrameworkElement)window.Content, path, bottom);
    }

    private static void Save(FrameworkElement window, string path, double? height = null)
    {
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)(height ?? window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path); encoder.Save(file);
    }
}
