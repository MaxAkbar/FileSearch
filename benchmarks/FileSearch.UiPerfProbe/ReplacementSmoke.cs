using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileSearch.Core.Engine;
using FileSearch.Core.Extractors;
using FileSearch.Core.Queries;
using FileSearch.Core.Replacement;
using FileSearch.Core.Walker;
using FileSearch.Gui;
using FileSearch.Gui.Controls;
using FileSearch.Gui.Settings;
using FileSearch.Gui.Tests;
using FileSearch.Gui.ViewModels;

internal static class ReplacementSmoke
{
    public static async Task RunAsync(string output, bool timePreview)
    {
        ModernWpf.ThemeManager.Current.ApplicationTheme = ModernWpf.ApplicationTheme.Light;
        var root = Path.Combine(Path.GetTempPath(), "filesearch-replacement-smoke-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Combine(root, "Atlas");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var screenshot = Path.ChangeExtension(output, ".png");
        var path = Path.Combine(directory, "needle.txt");
        File.WriteAllText(path, "A needle in the first line.\r\nAnother needle here.\r\n");
        var excluded = Path.Combine(directory, "excluded.txt");
        File.WriteAllText(excluded, "Keep this needle.");
        var status = new StatusBarViewModel(); var settings = new FakeSettingsService();
        var appSettings = new ApplicationSettingsViewModel(settings, status); var history = new HistoryViewModel(settings, appSettings, status);
        var launcher = new FakeFileLauncher(); var plain = new PlainTextExtractor(); var registry = new ExtractorRegistry([plain], plain);
        using var search = new SearchViewModel(new Searcher(new FileWalker(), registry), registry, new QueryFactory(), new FakePreviewService(), launcher, settings,
            new FakeFileTypeOptionsStore(), new FakeFolderPicker(), history, status);
        search.SearchPath = directory;
        history.AddLocation(directory);
        using var service = new ReplacementService(new() { BackupDirectory = Path.Combine(root, "backups") });
        using var replacement = new ReplacementViewModel(service, search, settings, history, status);
        using var index = new IndexViewModel(new FakeFileIndex(), new FakeIndexingService(), settings, appSettings, launcher, new InlineDispatcher(), search, status);
        var main = new MainViewModel(search, index, history, appSettings, status, null!, new FakeThemeService(), new FakeStyleService(), new FakeShellIntegrationService(), replacement);
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900, Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            window.Show(); await Settle(window);
            if (timePreview)
            {
                await MeasurePreviewAsync(window, search, replacement, directory, output);
                return;
            }
            var shortcut = typeof(MainWindow).GetMethod("TryExecuteShortcut", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var query = (TextBox)window.FindName("QueryBox");
            var results = Descendants(window).OfType<ReplacementResultsView>().Single();
            var grid = (ListBox)results.FindName("ReplacementGrid");
            var apply = Descendants(results).OfType<Button>().Single(button => Equals(button.Content, "Apply checked"));
            var undo = Descendants(results).OfType<Button>().Single(button => Equals(button.Content, "Undo last batch"));
            var preview = (Button)window.FindName("ReplacementPreviewButton");
            var replace = (TextBox)window.FindName("ReplacementTextBox");

            // Reproduce the normal Search → Replace flow without retyping the find text.
            var start = (Button)window.FindName("SearchStartButton");
            var toggle = Descendants(window).OfType<Button>().Single(button => Equals(button.Content, "Replace"));
            query.Text = "needle";
            query.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            ((IInvokeProvider)new ButtonAutomationPeer(start).GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle(window);
            while (search.IsSearching) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Settle(window);
            Require(search.SearchMode == QueryMode.Unified && search.Files.Count == 2, "The default search did not return both test files.");
            ((IInvokeProvider)new ButtonAutomationPeer(toggle).GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle(window);
            replace.Text = "Test";
            replace.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            await Settle(window);
            Require(grid.Items.Count == 2 && grid.SelectedIndex == -1 && replacement.Items.All(row => row.Item.Changes.Count == 0),
                "Opening Replace should immediately transfer search results without comparing any files.");
            Save(window, Path.ChangeExtension(output, "from-search.png"));
            Require(replacement.IsOpen && query.Text == "needle" && Equals(start.Content, "Search") &&
                start.IsEnabled && preview.IsEnabled && apply.IsEnabled,
                "Opening Replace should keep the query and offer Search and Preview changes.");

            var matches = (FrameworkElement)window.FindName("ResultsArea");
            query.Text = "Keep this";
            query.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            ((IInvokeProvider)new ButtonAutomationPeer(start).GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle(window);
            while (search.IsSearching) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Settle(window);
            Require(matches.IsVisible && !results.IsVisible && replace.IsVisible && replace.Text == "Test" &&
                search.Files.Count == 1 && search.Files[0].FullPath == excluded && grid.Items.Count == 0 && !apply.IsEnabled,
                "Search must show normal matches for the visible query while keeping Replace open.");
            Save(window, Path.ChangeExtension(output, "matches.png"));

            query.Text = "needle";
            query.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            PressEnter(window, query);
            while (search.IsSearching) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Settle(window);
            Require(search.Files.Count == 2 && matches.IsVisible && !results.IsVisible && grid.Items.Count == 0,
                "Enter in the search box should run Search.");
            var newFile = Path.Combine(directory, "later.txt");
            File.WriteAllText(newFile, "A new needle.");
            ((IInvokeProvider)new ButtonAutomationPeer(preview).GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle(window);
            while (replacement.IsBusy) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Settle(window);
            Require(!matches.IsVisible && results.IsVisible && apply.IsEnabled && replacement.CheckedCount == 2 &&
                File.ReadAllText(path).Contains("needle") && replacement.Items.All(item => item.Path != newFile && item.Item.Changes.Count == 0),
                "Preview must only show existing matches and wait for a selection.");
            File.WriteAllText(newFile, "No match here.");

            shortcut.Invoke(window, [AppShortcutAction.FindAndReplace, main]);
            await Settle(window);
            search.SearchMode = QueryMode.Unified;
            query.Text = "type:txt needle";
            query.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            Require(shortcut.Invoke(window, [AppShortcutAction.FindAndReplace, main]) is true && replacement.IsOpen, "Find and Replace shortcut opens the panel.");
            await Settle(window);
            Require(query.Text == "" && !preview.IsEnabled && !apply.IsEnabled,
                "A filtered query should not reuse the previous find or preview.");
            replacement.ReplaceWith = "";
            query.Text = "launch plan";
            query.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            await Settle(window);
            Require(results.IsVisible && results.ActualHeight > 250, "Replacement results occupy the results area.");
            Require(Equals(start.Content, "Search") && start.IsEnabled && !preview.IsEnabled &&
                !apply.IsEnabled && !undo.IsEnabled && grid.Items.Count == 0,
                "Only Search should be available without current results.");
            Require(Descendants(results).OfType<TextBlock>().Any(block => block.IsVisible && block.Text == "Before and after"),
                "The initial comparison header is missing.");
            Save(window, Path.ChangeExtension(output, "empty.png"));
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            replacement.Target = ReplacementTarget.Names;
            await Settle(window);
            Require(preview.TranslatePoint(new Point(preview.ActualWidth, 0), window).X < window.ActualWidth &&
                ((TextBox)window.FindName("ReplacementTextBox")).ActualWidth > 90,
                "The Names controls clipped the input or Preview at minimum width.");
            Save(window, Path.ChangeExtension(output, "names.png"));
            replacement.FindText = "needle";
            replacement.ReplaceWith = "thread";
            await replacement.FindCommand.ExecuteAsync(null);
            await replacement.PreviewCommand.ExecuteAsync(null);
            grid.SelectedItem = replacement.Items.Single(item => item.Path == path);
            await replacement.ComparisonTask;
            ModernWpf.ThemeManager.Current.ApplicationTheme = ModernWpf.ApplicationTheme.Dark;
            var dark = new ResourceDictionary { Source = new Uri("pack://application:,,,/FileSearch.Gui;component/Themes/AtlasDark.xaml") };
            window.Resources.MergedDictionaries.Add(dark);
            await Settle(window);
            Require(replacement.SelectedItem?.Destination == Path.Combine(directory, "thread.txt") &&
                Descendants(results).OfType<TextBlock>().Any(block => block.IsVisible && block.Text.Contains("thread.txt")),
                "The rename preview did not show the proposed destination.");
            Save(window, Path.ChangeExtension(output, "dark-names.png"));
            window.Resources.MergedDictionaries.Remove(dark);
            ModernWpf.ThemeManager.Current.ApplicationTheme = ModernWpf.ApplicationTheme.Light;
            replacement.FindText = "launch plan";
            replacement.ReplaceWith = "";
            replacement.Target = ReplacementTarget.Contents;
            await replacement.FindCommand.ExecuteAsync(null);
            await Settle(window);
            ((IInvokeProvider)new ButtonAutomationPeer(preview).GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle(window);
            while (replacement.IsBusy) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(replacement.NoMatches && !apply.IsEnabled, "An empty preview must not enable Apply.");
            // Unsupported search hits should show their reason without a comparison.
            for (int i = 0; i < 48; i++)
                File.WriteAllText(Path.Combine(directory, $"asset-{i:D3}.ico"), "Never change this needle.");
            replacement.FindText = "Never change this";
            await replacement.FindCommand.ExecuteAsync(null);
            await replacement.PreviewCommand.ExecuteAsync(null);
            await Settle(window);
            var switchList = (Button)results.FindName("SwitchListButton");
            Require(replacement.ShowingSkipped && grid.Items.Count == 48 && !switchList.IsVisible &&
                !apply.IsEnabled && !Descendants(results).OfType<CheckBox>().Any(box => box.IsVisible) &&
                Descendants(results).OfType<TextBlock>().Any(block => block.IsVisible && block.Text == "Why this item was skipped"),
                "A preview with only skipped items should explain them without showing checkboxes.");
            Save(window, Path.ChangeExtension(output, "only-skipped.png"));
            window.Width = 1440;
            window.Height = 900;
            query.Text = "needle"; query.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            replace.Text = "thread"; replace.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            await replacement.FindCommand.ExecuteAsync(null);
            await Settle(window);
            PressEnter(window, replace);
            while (replacement.IsBusy) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Settle(window);
            Require(File.ReadAllText(path).Contains("needle"), "Enter preview does not write.");
            Require(replacement.Items.Count == 2 && replacement.CheckedCount == 2, "Preview contains the checked items.");
            Require(grid.Items.Count == 2 && Descendants(grid).OfType<ListBoxItem>().Any(), "Preview row is realized.");
            Require(grid.SelectedIndex == -1 && replacement.SelectedItem is null &&
                !Descendants(results).OfType<TextBox>().Any(box => box.IsVisible && AutomationProperties.GetName(box) == "After"),
                "No comparison should be rendered before selecting a file.");
            Require(switchList.IsVisible && Equals(switchList.Content, "View skipped (48)"), "The skipped count is missing.");
            grid.SelectedItem = replacement.Items.Single(item => item.Path == path);
            await replacement.ComparisonTask;
            await Settle(window);
            Require(replacement.SelectedItem?.ChangeCount == 2 &&
                replacement.Items.Single(item => item.Path == excluded).Item.Changes.Count == 0, "Only the selected result should be compared.");
            var excerpts = Descendants(results).OfType<TextBox>().Where(box => box.IsVisible).ToList();
            Require(excerpts.Any(box => AutomationProperties.GetName(box) == "Before" && box.Text.Contains("needle")) &&
                    excerpts.Any(box => AutomationProperties.GetName(box) == "After" && box.Text.Contains("thread")),
                "The selected item's before and after excerpts were not rendered.");
            var all = Descendants(results).OfType<CheckBox>().Single(box => AutomationProperties.GetName(box) == "Select all available replacements");
            ToggleCheckBox(window, all);
            await Settle(window);
            Require(!apply.IsEnabled && replacement.CheckedCount == 0, "Clearing the batch must disable Apply.");
            ToggleCheckBox(window, all);
            await Settle(window);
            Require(replacement.CheckedCount == 2, "Select all did not restore the ready items.");
            var skip = Descendants(grid).OfType<CheckBox>().Single(box => box.DataContext is ReplacementItemViewModel item && item.Path == excluded);
            ToggleCheckBox(window, skip);
            await Settle(window);
            Require(replacement.CheckedCount == 1 && all.IsChecked == false, "Unchecking a row did not update the batch.");
            ((IInvokeProvider)new ButtonAutomationPeer(switchList).GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle(window);
            Require(grid.Items.Count == 48 && grid.SelectedIndex == 0 && !apply.IsEnabled &&
                !Descendants(results).OfType<CheckBox>().Any(box => box.IsVisible) &&
                replacement.SelectedItem?.Status.Contains("supported for text") == true,
                "Skipped items should have a reason and no visible checkboxes.");
            Save(window, Path.ChangeExtension(output, "skipped.png"));
            grid.SelectedIndex = 47;
            await Settle(window);
            ((IInvokeProvider)new ButtonAutomationPeer(switchList).GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle(window);
            Require(replacement.SelectedItem?.Path == path && grid.Items.Count == 2 && replacement.CheckedCount == 1 &&
                apply.IsEnabled && Descendants(grid).OfType<CheckBox>().Count(box => box.IsVisible && box.IsEnabled) == 2,
                "Returning to changes must restore the selected comparison and checked rows.");
            PressEnter(window, apply);
            await Settle(window);
            Require(File.ReadAllText(path).Contains("needle") && !replacement.CanUndo && !replacement.IsBusy &&
                replacement.CheckedCount == 1, "Enter during review must not apply changes or reset the selection.");
            Save(window, screenshot);
            Require(apply.IsEnabled, "Apply is enabled only after preview.");
            ((IInvokeProvider)new ButtonAutomationPeer(apply).GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle(window);
            while (replacement.IsBusy) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Settle(window);
            Require(File.ReadAllText(path).Contains("thread") && !File.ReadAllText(path).Contains("needle"), "Apply changes the file.");
            Require(File.ReadAllText(excluded) == "Keep this needle.", "Apply modified an unchecked file.");
            Require(Directory.EnumerateFiles(directory, "*.ico").All(file => File.ReadAllText(file) == "Never change this needle."),
                "Apply modified a skipped file.");
            Require(replacement.Items.Single(item => item.Path == excluded).Status == "Not applied" &&
                Descendants(grid).OfType<TextBlock>().Any(block => block.IsVisible && block.Text.Contains("Not applied")),
                "The skipped file should no longer appear ready after the batch.");
            Require(!apply.IsEnabled && undo.IsEnabled, "A completed batch disables Apply and enables Undo.");
            ((IInvokeProvider)new ButtonAutomationPeer(undo).GetPattern(PatternInterface.Invoke)).Invoke();
            await Settle(window);
            while (replacement.IsBusy) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Settle(window);
            Require(File.ReadAllText(path).Contains("needle") && !File.ReadAllText(path).Contains("thread"), "Undo restores the original file.");
            shortcut.Invoke(window, [AppShortcutAction.FindAndReplace, main]); await Settle(window);
            Require(query.Text == "needle" && search.SearchMode == QueryMode.PlainText, "Closing restores normal search state.");
            Require(!results.IsVisible, "Replacement results collapse on close.");

            File.WriteAllText(output, JsonSerializer.Serialize(new { passed = true, screenshot, summary = replacement.Summary }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { window.Close(); Directory.Delete(root, true); }
    }

    private static async Task MeasurePreviewAsync(Window window, SearchViewModel search, ReplacementViewModel replacement,
        string directory, string output)
    {
        const string find = "Sweepstakes Details";
        await Task.Run(() =>
        {
            var text = new string('x', 1980) + "\n";
            var icon = new byte[2048];
            for (int i = 0; i < 100; i++)
            {
                var folder = Directory.CreateDirectory(Path.Combine(directory, $"web-{i:D3}")).FullName;
                for (int j = 0; j < (i < 70 ? 87 : 86); j++)
                {
                    if (j % 2 == 0) File.WriteAllBytes(Path.Combine(folder, $"icon-{j:D2}.ico"), icon);
                    else File.WriteAllText(Path.Combine(folder, $"service-{j:D2}.config"), text);
                }
                for (int j = 0; j < 10; j++) File.WriteAllText(Path.Combine(folder, $"other-{j:D2}.cshtml"), text);
                if (i < 16) File.WriteAllText(Path.Combine(folder, $"promotion-{i + 1:D2}.cshtml"),
                    text + "<section class=\"promotion\" aria-label=\"Current promotion\">\n    <header class=\"promotion-heading\">\n" +
                    $"        <h2>{find}</h2>\n        <a href=\"#details\">{find}</a>\n" +
                    (i < 2 ? $"        <span>{find}</span>\n" : "") + "    </header>\n</section>");
            }
        });

        search.QueryText = find;
        await search.SearchCommand.ExecuteAsync(null);
        Require(search.Files.Count == 16, "The search should find all 16 matches.");
        replacement.ReplaceWith = "test";
        var checklist = new List<double>();
        var comparison = new List<double>();
        for (int run = 0; run <= 5; run++)
        {
            replacement.IsOpen = false;
            await Settle(window);
            var timer = Stopwatch.StartNew();
            replacement.IsOpen = true;
            await replacement.PreviewCommand.ExecuteAsync(null);
            await Settle(window);
            timer.Stop();
            Require(replacement.CheckedCount == 16 && replacement.SelectedItem is null &&
                replacement.Items.All(item => item.Item.Changes.Count == 0), "The checklist performed a comparison.");
            if (run > 0) checklist.Add(timer.Elapsed.TotalMilliseconds);
            if (run == 0) Save(window, Path.ChangeExtension(output, "list.png"));
            timer.Restart();
            replacement.SelectedItem = replacement.Items.Single(item => item.FileName == "promotion-01.cshtml");
            await replacement.ComparisonTask;
            await Settle(window);
            timer.Stop();
            Require(replacement.SelectedItem.ChangeCount == 3 && replacement.Items.Count(item => item.Item.Changes.Count > 0) == 1,
                "Comparison should only load the selected item.");
            if (run > 0) comparison.Add(timer.Elapsed.TotalMilliseconds);
        }
        Save(window, Path.ChangeExtension(output, "png"));
        var files = replacement.Items.Select(row => row.Path).ToArray();
        await replacement.ApplyCommand.ExecuteAsync(null);
        Require(files.Sum(file => File.ReadAllText(file).Split("test").Length - 1) == 34, "Apply should change all checked matches.");
        await replacement.UndoCommand.ExecuteAsync(null);
        Require(files.Sum(file => File.ReadAllText(file).Split(find).Length - 1) == 34, "Undo must restore the whole batch.");
        File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            files = 16, changes = 34, unsupported = 8670, warmupRuns = 1,
            checklistMedianMs = checklist.Order().ElementAt(2), comparisonMedianMs = comparison.Order().ElementAt(2),
            checklistMs = checklist, comparisonMs = comparison
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void ToggleCheckBox(Window window, CheckBox box)
    {
        var hit = window.InputHitTest(box.TranslatePoint(new Point(10, box.ActualHeight / 2), window));
        Require(box.IsVisible && box.IsEnabled && (hit == box || hit is DependencyObject child && box.IsAncestorOf(child)),
            "The checkbox does not receive input.");
        ((IToggleProvider)new CheckBoxAutomationPeer(box).GetPattern(PatternInterface.Toggle)).Toggle();
    }

    private static void PressEnter(Window window, UIElement control)
    {
        var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Return)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        control.RaiseEvent(key);
        Require(key.Handled, "Enter should be handled in the focused control.");
    }

    private static void Save(Window window, string path)
    {
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Settle(Window window) { window.UpdateLayout(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); window.UpdateLayout(); }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
