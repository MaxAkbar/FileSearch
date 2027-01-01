using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileSearch.Core.Engine;
using FileSearch.Core.Extractors;
using FileSearch.Core.Queries;
using FileSearch.Core.Replacement;
using FileSearch.Core.Walker;
using FileSearch.Gui;
using FileSearch.Gui.Highlighting;
using FileSearch.Gui.Services;
using FileSearch.Gui.Tests;
using FileSearch.Gui.ViewModels;

internal static class ResultRefinementSmoke
{
    public static async Task RunAsync(string output)
    {
        string root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "RenewalDocuments"));
        string targetPath = Path.Combine(root, "annual-renewal.txt"), otherPath = Path.Combine(root, "unrelated.txt"), pathOnly = Path.Combine(root, "RenewalDocuments", "evidence.txt");
        var lines = Enumerable.Range(1, 7).Select(line => line <= 4 ? "invoice ordinary line " + line : "invoice annual renewal line " + line).ToArray();
        File.WriteAllLines(targetPath, lines); File.WriteAllText(otherPath, "invoice unrelated"); File.WriteAllText(pathOnly, "invoice evidence");
        var settings = new FakeSettingsService(); var status = new StatusBarViewModel();
        var appSettings = new ApplicationSettingsViewModel(settings, status);
        var history = new HistoryViewModel(settings, appSettings, status); var launcher = new FakeFileLauncher();
        var plain = new PlainTextExtractor(); var registry = new ExtractorRegistry([plain], plain);
        using var search = new SearchViewModel(new Searcher(new FileWalker(), registry), registry, new QueryFactory(), new FilePreviewService(registry),
            launcher, settings, new FakeFileTypeOptionsStore(), new FakeFolderPicker(), history, status);
        using var index = new IndexViewModel(new FakeFileIndex(), new FakeIndexingService(), settings, appSettings, launcher, new InlineDispatcher(), search, status);
        using var replacements = new ReplacementService(new() { BackupDirectory = Path.Combine(root, "backups") });
        using var replacement = new ReplacementViewModel(replacements, search, settings, history, status);
        var main = new MainViewModel(search, index, history, appSettings, status, null!, new FakeThemeService(), new FakeStyleService(), new FakeShellIntegrationService(), replacement);
        var target = new FileResultViewModel(targetPath, launcher);
        target.AddHits(lines.Select((line, i) => new Hit(targetPath, i + 1, line, [new MatchSpan(0, 7)])).ToArray());
        var other = new FileResultViewModel(otherPath, launcher); other.AddHit(new Hit(otherPath, 1, "invoice unrelated", [new MatchSpan(0, 7)]));
        var pathFile = new FileResultViewModel(pathOnly, launcher); pathFile.AddHit(new Hit(pathOnly, 1, "invoice evidence", [new MatchSpan(0, 7)]));
        foreach (var file in new[] { target, other, pathFile }) search.Files.Add(file);
        search.QueryText = "invoice"; search.SearchPath = root; search.PreviewPaneWidth = 480;
        search.SelectedFile = target;
        var window = new MainWindow { DataContext = main, Width = 1440, Height = 900, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000 };
        try
        {
            window.Show(); await Settle();
            search.SearchPath = root;
            var box = (TextBox)window.FindName("ResultRefinementBox");
            var list = (ListBox)window.FindName("ResultsList");
            if (System.Windows.Automation.AutomationProperties.GetName(box) != "Filter current results" ||
                !System.Windows.Automation.AutomationProperties.GetHelpText(box).Contains("match excerpts")) throw new InvalidOperationException("The result filter has no clear accessible purpose.");
            var filter = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("ResultsFiltersButton");
            if (box.IsVisible) throw new InvalidOperationException("Filters must start collapsed.");
            filter.IsChecked = true;
            await Settle();
            box.Text = "annual renewal"; await Settle();
            if (search.FilesVisible != 1 || !ReferenceEquals(search.FilesView.Cast<FileResultViewModel>().Single(), target)) throw new InvalidOperationException("Filtering did not narrow the loaded results.");
            list.UpdateLayout();
            var card = (DependencyObject)list.ItemContainerGenerator.ContainerFromItem(target);
            var hitBlocks = Descendants(card).OfType<TextBlock>().Where(block => HitHighlight.GetHit(block) is not null).ToArray();
            if (hitBlocks.Length != 3 || hitBlocks.Any(block => HitHighlight.GetHit(block)!.LineNumber < 5)) throw new InvalidOperationException("Refinement did not reveal the late matching excerpts.");
            if (hitBlocks.Any(block => !Marked(block).Contains("invoice") || !Marked(block).Contains("annual renewal"))) throw new InvalidOperationException("Original and refinement highlights were not rendered together.");
            var tabs = Descendants(window).OfType<TabControl>().Single(control => System.Windows.Automation.AutomationProperties.GetName(control) == "Result preview views");
            tabs.SelectedIndex = 0; await Settle();
            if (!Descendants(tabs).OfType<TextBlock>().Any(block => Marked(block).Contains("annual renewal"))) throw new InvalidOperationException("The Matches pane did not highlight the result filter.");
            var bounds = box.TransformToAncestor(window).TransformBounds(new Rect(box.RenderSize));
            if (!box.IsVisible || bounds.Bottom > list.TransformToAncestor(window).Transform(new Point()).Y + 1 ||
                !Equals(filter.Content, "Filters (1)"))
                throw new InvalidOperationException("The filter is clipped or its state is missing.");
            Save(window, Path.ChangeExtension(output, ".png"));

            search.SelectedGroupOption = search.ResultGroupOptions.Single(option => option.Value == ResultGroupMode.Folder);
            box.Text = "RenewalDocuments"; await Settle();
            if (search.FilesVisible != 1 || !ReferenceEquals(search.FilesView.Cast<FileResultViewModel>().Single(), pathFile)) throw new InvalidOperationException("The advertised path filter did not match a folder.");
            if (!Descendants(list).OfType<TextBlock>().Any(block => Marked(block).Contains("RenewalDocuments"))) throw new InvalidOperationException("The folder-group path match was not highlighted.");
            search.SelectedGroupOption = search.ResultGroupOptions.Single(option => option.Value == ResultGroupMode.File);
            await Settle();
            if (!Descendants(list).OfType<TextBlock>().Any(block => Marked(block).Contains("RenewalDocuments"))) throw new InvalidOperationException("The card path match was not highlighted.");
            search.ClearRefinementCommand.Execute(null); await Settle();
            if (search.FilesVisible != 3 || target.VisibleHits.First().LineNumber != 1) throw new InvalidOperationException("Clearing refinement did not restore the original results.");
            if (!Descendants(list).OfType<TextBlock>().Any(block => Marked(block).Contains("invoice"))) throw new InvalidOperationException("Clearing refinement lost the primary search highlights.");
            if (Descendants(list).OfType<TextBlock>().Any(block => Marked(block).Contains("RenewalDocuments"))) throw new InvalidOperationException("Cleared refinement left stale path highlights.");
            filter.IsChecked = false;
            var atlas = Directory.CreateDirectory(Path.Combine(root, "Atlas")).FullName;
            var planning = Directory.CreateDirectory(Path.Combine(atlas, "Planning")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(atlas, "Data")).FullName;
            var code = Directory.CreateDirectory(Path.Combine(atlas, "Services")).FullName;
            var first = Path.Combine(planning, "Launch notes.txt");
            File.WriteAllLines(first, [
                "Launch plan", "Project Atlas", "",
                "This launch plan covers the four weeks before release and the first week after.", "",
                "Confirm the launch plan with support, sales and legal by Monday at 10:00.",
                "Post the launch plan checklist in the team channel every morning.",
                "Log every change in the project tracker so the launch plan stays current."]);
            File.WriteAllLines(Path.Combine(planning, "Release brief.md"), ["# Launch plan", "Review the launch plan with the team.", "Approve the launch plan on Friday."]);
            File.WriteAllLines(Path.Combine(planning, "Kickoff.html"), ["<title>Launch plan</title>", "See the launch plan for owners and dates."]);
            File.WriteAllLines(Path.Combine(data, "Project tracker.csv"), ["Name,Owner,Status", "Launch plan,Jordan,Active", "Launch plan review,Morgan,Open"]);
            File.WriteAllText(Path.Combine(data, "Projects.json"), """{ "project": "Atlas", "task": "Publish launch plan" }""");
            File.WriteAllText(Path.Combine(code, "LaunchPlanService.cs"), """var title = "Launch plan";""");
            search.SearchPath = atlas;
            history.AddLocation(atlas);
            search.QueryText = "\"launch plan\"";
            search.SelectedGroupOption = search.ResultGroupOptions.Single(option => option.Value == ResultGroupMode.Folder);
            search.PreviewPaneWidth = 0;
            search.SelectedSortOption = search.ResultSortOptions.Single(option => option.Value == ResultSortMode.Filename);
            await search.SearchCommand.ExecuteAsync(null);
            await Settle();
            if (search.SelectedFile is null || search.Files.Count != 6) throw new InvalidOperationException("Search did not select a result.");
            search.SelectedFile = search.Files.Single(file => file.FullPath == first);
            search.ToggleFavoriteResultCommand.Execute(search.SelectedFile);
            await Settle();
            var open = (Button)window.FindName("PreviewOpenButton");
            var defaultApp = (Button)window.FindName("PreviewDefaultAppButton");
            if (!open.IsVisible || open.Command != search.OpenPreviewTargetCommand ||
                !defaultApp.IsVisible || !defaultApp.IsEnabled || defaultApp.Command != search.SelectedFile.OpenInDefaultAppCommand)
                throw new InvalidOperationException("The preview must offer both open actions for the selected file.");
            defaultApp.Command.Execute(null);
            if (launcher.LastDefaultAppPath != first)
                throw new InvalidOperationException("Open in default app did not use the original file.");
            Save(window, Path.ChangeExtension(output, "results.png"));
            if (search.MatchRows.Count != 5 || search.SelectedFile.SelectedCardHits.Count() != 4 ||
                search.SelectedFile.CardHits.Count() != 2)
                throw new InvalidOperationException("The checklist of matches and row excerpts are inconsistent.");
            var passages = (ListBox)window.FindName("PreviewLinesList");
            passages.SelectedIndex = 2;
            if (search.PreviewMatchPositionText != "Match 3 of 5") throw new InvalidOperationException("Selecting a match did not navigate.");
            search.NextPreviewMatchCommand.Execute(null);
            if (passages.SelectedIndex != 3 || search.PreviewMatchPositionText != "Match 4 of 5") throw new InvalidOperationException("Next match did not navigate.");
            tabs.SelectedIndex = 1;
            await Settle();
            Save(window, Path.ChangeExtension(output, "file.png"));
            var document = Descendants(tabs).OfType<FileSearch.Gui.Controls.FileDocumentPreview>().Single();
            var editor = Descendants(document).OfType<ICSharpCode.AvalonEdit.TextEditor>().Single();
            var wrap = (System.Windows.Controls.Primitives.ToggleButton)document.FindName("TextWrapToggle");
            if (!wrap.IsVisible || !editor.WordWrap) throw new InvalidOperationException("File preview is missing its wrap control.");
            wrap.IsChecked = false;
            wrap.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var zoom = Descendants(document).OfType<Button>().Single(button => Equals(button.Content, "+"));
            double size = editor.FontSize;
            zoom.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if (editor.WordWrap || editor.FontSize <= size) throw new InvalidOperationException("File preview did not wrap or zoom.");
            ((Button)document.FindName("ZoomFitButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if (editor.FontSize != size) throw new InvalidOperationException("Fit did not restore the initial zoom.");
            search.CopyMatchesCommand.Execute(null);
            if (launcher.LastClipboardText?.Contains("Line 8") != true)
                throw new InvalidOperationException("Copy matches omitted a result.");
            tabs.SelectedIndex = 0;
            search.SetCompactResultLayoutCommand.Execute(null);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await Settle();
            Save(window, Path.ChangeExtension(output, "compact.png"));
            search.TogglePreviewPaneCommand.Execute(null);
            await Settle();
            if (tabs.IsVisible || !list.IsVisible) throw new InvalidOperationException("Preview did not collapse.");
            search.TogglePreviewPaneCommand.Execute(null);
            search.PreviewPaneWidth = SearchViewModel.MinimumPreviewPaneWidth;
            await Settle();
            var actions = (FrameworkElement)window.FindName("PreviewActions");
            if (!open.IsVisible || !defaultApp.IsVisible || actions.ActualWidth > ((FrameworkElement)actions.Parent).ActualWidth ||
                actions.TranslatePoint(new Point(actions.ActualWidth, 0), window).X > window.ActualWidth)
                throw new InvalidOperationException("The preview actions are clipped when the pane is narrow.");
            ModernWpf.ThemeManager.Current.ApplicationTheme = ModernWpf.ApplicationTheme.Dark;
            window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/FileSearch.Gui;component/Themes/AtlasDark.xaml") });
            await Settle();
            Save(window, Path.ChangeExtension(output, "dark.png"));
            File.WriteAllText(output, JsonSerializer.Serialize(new { filterPurpose = true, literalMatchedText = true, lateExcerptVisible = true,
                originalHighlightRetained = true, matchesPaneHighlight = true, groupedFolderHighlight = true, cardPathHighlight = true, clearRestoresResults = true }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { window.Close(); }
    }

    private static async Task Settle()
    {
        await Task.Delay(550);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    private static string[] Marked(TextBlock block) => block.Inlines.OfType<Run>().Where(run => run.Background is not null).Select(run => run.Text).ToArray();
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
    private static void Save(Window window, string path)
    {
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path); encoder.Save(file);
    }
}
