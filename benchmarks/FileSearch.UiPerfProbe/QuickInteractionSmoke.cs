using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FileSearch.Core.Engine;
using FileSearch.Core.Extractors;
using FileSearch.Core.Queries;
using FileSearch.Core.Volumes;
using FileSearch.Gui;
using FileSearch.Gui.Services;
using FileSearch.Gui.Settings;
using FileSearch.Gui.Tests;
using FileSearch.Gui.ViewModels;

internal static class QuickInteractionSmoke
{
    public static async Task RunAsync(string output)
    {
        output = Path.GetFullPath(output);
        string root = Path.Combine(Path.GetDirectoryName(output)!, "quick-interaction-fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var paths = Enumerable.Range(0, 70).Select(index => Path.Combine(root, $"ordinary-needle-{index:00}.txt")).ToArray();
        string best = Path.Combine(root, "needle.txt");
        foreach (string path in paths.Append(best)) File.WriteAllLines(path, [$"needle matching text from {Path.GetFileName(path)}", "Another needle on this line"]);
        var settings = new FakeSettingsService();
        settings.Current.QuickSearchDefaultScope = QuickSearchScopeKind.CurrentFolder;
        settings.Current.QuickSearchLastScope = QuickSearchScopeKind.CurrentFolder;
        settings.Current.QuickSearchFolderPath = root;
        settings.Current.QuickSearchIncludeContent = true;
        var status = new StatusBarViewModel();
        var applicationSettings = new ApplicationSettingsViewModel(settings, status);
        var history = new HistoryViewModel(settings, applicationSettings, status);
        var launcher = new RecordingLauncher();
        var plain = new PlainTextExtractor();
        var registry = new ExtractorRegistry([plain], plain);
        var preview = new FilePreviewService(registry);
        var source = new GatedSearcher(paths, best);
        await using var volume = new CoveredVolumeIndex();
        using var main = new SearchViewModel(source, registry, new QueryFactory(), preview, launcher, settings,
            new FakeFileTypeOptionsStore(), new FakeFolderPicker(), history, status);
        main.SearchPath = root;
        using var quick = new QuickSearchViewModel(source, new QueryFactory(), preview, launcher, settings, main,
            new FakeFolderPicker(), volumeNameIndex: volume);
        var window = new QuickSearchWindow { DataContext = quick, Left = -32000, Top = -32000,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false };
        var rows = new List<object>();
        try
        {
            window.Show(); quick.PrepareForShow(); await Settle();
            Save(window, Path.ChangeExtension(output, ".empty.png"));
            var folder = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("QuickFolderButton");
            var folderPath = (TextBox)window.FindName("QuickFolderBox");
            folder.IsChecked = true;
            await Settle();
            Require(folderPath.IsVisible && folderPath.Text == root, "Selected folder popup lost the current search path.");
            Require(Route(window, folder, Key.Escape) && folder.IsChecked == false && window.IsVisible,
                "Escape did not close only the folder popup.");
            rows.Add(new { check = "selected-folder-popup-retains-path" });
            var targets = (ToggleButton)window.FindName("QuickTargetsButton");
            var popup = (Popup)window.FindName("QuickTargetsPopup");
            targets.IsChecked = true; await Settle();
            var choices = Descendants(popup.Child).OfType<CheckBox>().ToDictionary(box => (string)box.Content);
            Require(choices.Count == 3 && choices.Values.All(box => box.IsChecked == true), "Search targets did not default to all three.");
            choices["File names"].SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            choices["Folder names"].SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            await Settle();
            Require(!choices["Contents"].IsEnabled && quick.QuickSearchTargets.Caption == "Contents only" &&
                    !settings.Current.QuickSearchIncludeFileNames && !settings.Current.QuickSearchIncludeFolderNames,
                "Contents-only selection was not saved or the last checked target could be removed.");
            Save((FrameworkElement)popup.Child, Path.ChangeExtension(output, ".targets.png"));
            Save(window, Path.ChangeExtension(output, ".contents-only.png"));
            targets.IsChecked = false;
            quick.SelectedScope = quick.ScopeOptions.Single(option => option.Value == QuickSearchScopeKind.EntireMachineMetadata);
            targets.IsChecked = true; await Settle();
            Require(choices["Contents"].IsChecked == false && !choices["Contents"].IsEnabled &&
                    choices["File names"].IsChecked == true && choices["Folder names"].IsChecked == true,
                "Entire machine scope should temporarily offer names only.");
            Save((FrameworkElement)popup.Child, Path.ChangeExtension(output, ".machine.png"));
            targets.IsChecked = false;
            quick.SelectedScope = quick.ScopeOptions.Single(option => option.Value == QuickSearchScopeKind.CurrentFolder);
            targets.IsChecked = true; await Settle();
            Require(choices["Contents"].IsChecked == true && choices["File names"].IsChecked == false &&
                    choices["Folder names"].IsChecked == false, "Returning to a folder lost the contents-only selection.");
            rows.Add(new { check = "machine-scope-temporary-names" });
            choices["Folder names"].SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            choices["File names"].SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Require(Route(window, targets, Key.Escape) && targets.IsChecked == false && window.IsVisible,
                "Escape did not close only the search targets popup.");
            rows.Add(new { check = "search-in-multiple-targets-last-choice-and-save" });
            quick.SearchText = "needle";
            await WaitUntil(() => quick.Results.Count == paths.Length);
            await Settle();
            var list = (ListBox)window.FindName("ResultsList");
            var query = (TextBox)window.FindName("SearchBox");
            var scope = (ComboBox)window.FindName("QuickLocationScope");
            var matches = (TextBox)window.FindName("QuickMatchesPreview");
            Require(AutomationProperties.GetName(query) == "Quick Search query" &&
                AutomationProperties.GetName(list) == "Quick Search results" &&
                AutomationProperties.GetName(matches) == "Quick Search matching text preview", "Core Quick Search controls have no accessible names.");
            rows.Add(new { check = "query-results-preview-accessible-names" });

            var header = (FrameworkElement)window.FindName("QuickSearchBar");
            var handle = (FrameworkElement)window.FindName("QuickMoveHandle");
            Require(header.InputHitTest(new Point(14, header.ActualHeight / 2)) == handle &&
                    header.InputHitTest(new Point(header.ActualWidth / 2, 6)) == handle,
                "The move grip or top padding is not draggable.");
            foreach (var control in new FrameworkElement[] { query, scope, folder, targets })
            {
                var center = control.TranslatePoint(new Point(control.ActualWidth / 2, control.ActualHeight / 2), header);
                Require(header.InputHitTest(center) is DependencyObject hit && (hit == control || control.IsAncestorOf(hit)),
                    $"The move surface intercepted {control.Name}.");
            }
            rows.Add(new { check = "window-move-grip-and-toolbar-hit-targets" });

            var tabs = (TabControl)window.FindName("QuickPreviewTabs");
            var matchList = (ListBox)window.FindName("QuickMatchList");
            var next = (Button)window.FindName("QuickNextMatch");
            var pane = (FrameworkElement)window.FindName("InlinePreviewBorder");
            Require(quick.IsPreviewVisible && pane.IsVisible && tabs.SelectedIndex == 1 &&
                list.ActualWidth <= pane.TranslatePoint(new Point(), window).X && Math.Abs(pane.ActualHeight - list.ActualHeight) < 2,
                "File preview did not open beside the results.");
            await WaitUntil(() => quick.Matches.Count == 2 && quick.MatchPosition == "1 of 2");
            Save(window, Path.ChangeExtension(output, ".preview.png"));
            var splitter = (GridSplitter)window.FindName("QuickPreviewSplitter");
            var dividerPoint = splitter.TranslatePoint(new Point(splitter.ActualWidth / 2, 20), window);
            Require(window.InputHitTest(dividerPoint) is DependencyObject dividerHit &&
                    (dividerHit == splitter || splitter.IsAncestorOf(dividerHit)),
                "The divider outside the grip does not receive mouse input.");
            var resize = (ITransformProvider)new GridSplitterAutomationPeer(splitter).GetPattern(PatternInterface.Transform)!;
            double initialResults = list.ActualWidth, initialPreview = pane.ActualWidth;
            resize.Move(150, 0); await Settle();
            double widened = list.ActualWidth;
            Require(widened > initialResults + 140 && pane.ActualWidth < initialPreview - 140,
                "Moving the divider did not transfer space from preview to results.");
            Save(window, Path.ChangeExtension(output, ".wide-results.png"));
            resize.Move(-3000, 0); await Settle();
            Require(list.ActualWidth >= 199 && pane.ActualWidth > initialPreview, "The results collapsed at the left limit.");
            resize.Move(3000, 0); await Settle();
            Require(pane.ActualWidth >= 339 && list.ActualWidth > widened, "The preview collapsed at the right limit.");
            splitter.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent });
            await Settle();
            Require(Math.Abs(list.ActualWidth - initialResults) < 2, "Double-click did not restore the default split.");
            Press(window, splitter, Key.Right); await Settle();
            Require(list.ActualWidth > initialResults + 10, "The splitter ignored the right arrow key.");
            rows.Add(new { check = "resize-limit-reset-and-keyboard-split", initialResults, widened, initialPreview });
            tabs.SelectedIndex = 0; await Settle();
            Invoke(next); await Settle();
            Require(quick.MatchPosition == "2 of 2" && matchList.SelectedIndex == 1 && quick.PreferredHit?.LineNumber == 2,
                "Next match did not update the selected line and document target.");
            Save(window, Path.ChangeExtension(output, ".matches.png"));
            Invoke(next); await Settle();
            Require(quick.MatchPosition == "1 of 2" && matchList.SelectedIndex == 0, "Next match did not wrap.");
            tabs.SelectedIndex = 1;
            window.Width = 760; window.Height = 600; await Settle();
            rows.Add(new { check = "side-by-side-default-and-next-match-wrap" });

            Require(Route(window, query, Key.Down), "Down from query did not focus results.");
            var initiallySelected = quick.SelectedResult;
            Require(initiallySelected is not null, "Down did not select a result.");
            list.SelectedItem = quick.Results[35];
            list.ScrollIntoView(list.SelectedItem); list.UpdateLayout();
            var selectedRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem);
            Press(window, selectedRow, Key.Down);
            var chosen = quick.SelectedResult ?? throw new InvalidOperationException("Keyboard navigation lost its selection.");
            Require(!ReferenceEquals(chosen, initiallySelected), "Keyboard navigation did not change the selection.");
            double beforeToggle = list.ActualWidth;
            Require(Route(window, selectedRow, Key.F4) && !quick.IsPreviewVisible, "Preview shortcut did not hide the pane.");
            await Settle();
            var client = (FrameworkElement)window.FindName("QuickSearchLayout");
            Require(!splitter.IsVisible && Math.Abs(list.ActualWidth - client.ActualWidth) < 1, "Results did not fill the hidden preview space.");
            Require(Route(window, selectedRow, Key.F4) && quick.IsPreviewVisible, "Preview shortcut did not reopen the pane.");
            await Settle();
            Require(splitter.IsVisible && Math.Abs(list.ActualWidth - beforeToggle) < 2, "F4 lost the adjusted split.");
            tabs.SelectedIndex = 0;
            quick.IsContextVisible = true;
            await WaitUntil(() => quick.IsPreviewVisible && quick.PreviewContent.Contains(Path.GetFileName(chosen.FullPath), StringComparison.Ordinal));
            string previewBeforeArrival = quick.PreviewContent;
            // Raise WPF's real deactivation event without taking focus from the desktop.
            typeof(Window).GetMethod("OnDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [EventArgs.Empty]);
            await Settle();
            Require(window.IsVisible && quick.IsSearching && query.Text == "needle" &&
                    ReferenceEquals(quick.SelectedResult, chosen) && quick.IsPreviewVisible && quick.PreviewContent == previewBeforeArrival,
                "Switching to another window dismissed Quick Search or interrupted the query, selection, or preview.");
            window.ShowFromHotkey();
            await Settle();
            Require(quick.IsSearching && query.Text == "needle" && ReferenceEquals(quick.SelectedResult, chosen) &&
                    tabs.SelectedIndex == 0 && quick.PreviewContent == previewBeforeArrival,
                "Returning with the hotkey reset the active search or preview.");
            rows.Add(new { check = "deactivation-preserves-running-search-selection-and-preview" });
            source.Release.TrySetResult();
            await WaitUntil(() => !quick.IsSearching && quick.Results.Count == paths.Length + 1);
            Require(ReferenceEquals(quick.SelectedResult, chosen) && quick.PreviewContent == previewBeforeArrival,
                "A delayed higher-ranked arrival stole the explicit keyboard selection or preview.");
            rows.Add(new { check = "streaming-arrival-preserves-keyboard-selection-and-preview", selected = chosen.ResultKey,
                selectedIndex = quick.Results.IndexOf(chosen), first = quick.Results[0].ResultKey });

            int actions = launcher.ActionCount;
            Require(!Route(window, scope, Key.Enter) && !Route(window, targets, Key.Enter),
                "Native scope/content Enter was intercepted by the result shortcut.");
            Require(launcher.ActionCount == actions && window.IsVisible, "Native control Enter opened a result.");
            rows.Add(new { check = "scope-and-content-enter-remain-native" });

            matches.SelectAll();
            Require(!Route(window, matches, Key.C, ModifierKeys.Control) && !Route(window, matches, Key.Enter),
                "Matches preview native copy/Enter was intercepted.");
            Require(!Route(window, query, Key.C, ModifierKeys.Control) && launcher.ActionCount == actions && window.IsVisible,
                "Text editing copied a path or hid Quick Search.");
            rows.Add(new { check = "query-and-matches-native-copy-enter", selectedCharacters = matches.SelectionLength });

            list.ScrollIntoView(chosen); list.UpdateLayout();
            selectedRow = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(chosen);
            Require(UIElementAutomationPeer.CreatePeerForElement(selectedRow)?.GetName() == chosen.DisplayName, "Result row has no accessible filename.");
            var buttons = Descendants(selectedRow).OfType<Button>().Where(button => button.IsVisible).ToArray();
            foreach (var name in new[] { "Open result", "Reveal result in Explorer", "Copy result path", chosen.PinActionText })
                Require(buttons.Any(button => new ButtonAutomationPeer(button).GetName() == name), $"Result action lacks accessible name: {name}");
            var open = buttons.Single(button => AutomationProperties.GetName(button) == "Open result");
            Require(!Route(window, open, Key.Enter), "Enter on a row action was intercepted by selected-result open.");
            DoubleClick(window, list);
            DoubleClick(window, open);
            Require(launcher.ActionCount == actions, "Double-clicking list whitespace or an interactive child opened a result.");
            rows.Add(new { check = "row-accessibility-and-double-click-source-guards" });

            quick.SelectedResult = quick.Results.First(result => !ReferenceEquals(result, chosen));
            Invoke(buttons.Single(button => AutomationProperties.GetName(button) == "Copy result path"));
            await WaitUntil(() => launcher.Copied is not null);
            Require(launcher.Copied == chosen.FullPath && window.IsVisible, "Copy used the wrong result or dismissed Quick Search.");
            Invoke(buttons.Single(button => AutomationProperties.GetName(button) == "Reveal result in Explorer"));
            await WaitUntil(() => launcher.Revealed is not null);
            Require(launcher.Revealed == chosen.FullPath && window.IsVisible, "Reveal used the wrong result or dismissed Quick Search.");
            Invoke(open); await WaitUntil(() => launcher.Opened is not null);
            Require(launcher.Opened == chosen.FullPath && window.IsVisible, "Open used the wrong result or dismissed Quick Search.");
            rows.Add(new { check = "uia-copy-reveal-open-use-row-target", copied = launcher.Copied, revealed = launcher.Revealed, opened = launcher.Opened });

            // Pinning can move the row and recycle its old ListBoxItem.
            ListBoxItem ChosenRow()
            {
                list.ScrollIntoView(chosen); list.UpdateLayout();
                return (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(chosen);
            }
            Button PinButton() => Descendants(ChosenRow()).OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == chosen.PinActionText);
            Invoke(PinButton()); await Settle();
            Require(settings.Current.QuickSearchPinnedPaths.Contains(chosen.FullPath) && chosen.IsPinned && window.IsVisible,
                "Pin used the wrong result or dismissed Quick Search.");
            Invoke(PinButton()); await Settle();
            Require(!settings.Current.QuickSearchPinnedPaths.Contains(chosen.FullPath) && !chosen.IsPinned && window.IsVisible,
                "Unpin action changed target or unexpectedly dismissed.");
            rows.Add(new { check = "uia-pin-unpin-and-dynamic-accessible-name", pinName = new ButtonAutomationPeer(PinButton()).GetName() });

            quick.SelectedResult = chosen;
            selectedRow = ChosenRow();
            launcher.Copied = launcher.Revealed = launcher.Opened = null;
            Require(Route(window, selectedRow, Key.C, ModifierKeys.Control), "Result copy shortcut was not handled.");
            Require(launcher.Copied == chosen.FullPath && window.IsVisible, "Copy shortcut failed or dismissed Quick Search.");
            Require(Route(window, selectedRow, Key.R, ModifierKeys.Control), "Result reveal shortcut was not handled.");
            Require(launcher.Revealed == chosen.FullPath && window.IsVisible, "Reveal shortcut failed or dismissed Quick Search.");
            Require(Route(window, query, Key.Enter), "Query Enter did not open the selected result.");
            await WaitUntil(() => launcher.Opened is not null);
            Require(launcher.Opened == chosen.FullPath && window.IsVisible, "Query Enter opened the wrong result or dismissed Quick Search.");
            Require(Route(window, selectedRow, Key.P, ModifierKeys.Control), "Result pin shortcut was not handled.");
            Require(chosen.IsPinned && window.IsVisible, "Pin shortcut failed or dismissed Quick Search.");
            Require(Route(window, ChosenRow(), Key.P, ModifierKeys.Control), "Result unpin shortcut was not handled.");
            Require(!chosen.IsPinned && window.IsVisible && quick.IsPreviewVisible && query.Text == "needle" &&
                    ReferenceEquals(quick.SelectedResult, chosen), "Result actions changed the active search or dismissed Quick Search.");
            rows.Add(new { check = "keyboard-copy-reveal-open-pin-unpin", selected = chosen.ResultKey });

            quick.IsPreviewVisible = false;
            list.SelectedItem = quick.Results[^1];
            var last = quick.SelectedResult!;
            list.ScrollIntoView(quick.Results[0]); list.UpdateLayout(); await Settle();
            Require(Route(window, query, Key.Down), "Down did not restore the selected virtualized result.");
            var lastRow = list.ItemContainerGenerator.ContainerFromItem(last) as ListBoxItem;
            Require(lastRow is not null && lastRow.IsVisible && ReferenceEquals(quick.SelectedResult, last),
                "Focus results failed to realize and retain the offscreen selected row.");
            rows.Add(new { check = "focus-results-realizes-offscreen-selection", selected = last.ResultKey });

            actions = launcher.ActionCount;
            quick.SearchText = "different query";
            Route(window, query, Key.Enter);
            Require(launcher.ActionCount == actions && window.IsVisible, "Immediate Enter after query change opened a stale result during debounce.");
            rows.Add(new { check = "query-change-immediate-enter-cannot-open-old-selection" });
            Save(window, Path.ChangeExtension(output, ".png"));
            Require(Route(window, query, Key.Escape) && !window.IsVisible && !quick.IsSearching,
                "Escape did not dismiss Quick Search and stop the running search.");
            window.Show();
            quick.PrepareForShow();
            await Settle();
            Invoke(Descendants(window).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Close Quick Search"));
            await WaitUntil(() => !window.IsVisible);
            rows.Add(new { check = "escape-and-close-button-dismiss-quick-search" });
            File.WriteAllText(output, JsonSerializer.Serialize(new { verification = "Scripted WPF routes and UI Automation; fake shell, no physical input", rows }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            if (!window.IsVisible) window.Show();
            Save(window, Path.ChangeExtension(output, ".failed.png"));
            File.WriteAllText(output + ".partial.json", JsonSerializer.Serialize(new { rows }, new JsonSerializerOptions { WriteIndented = true }));
            throw;
        }
        finally { source.Release.TrySetResult(); window.Close(); }
    }

    private static bool Route(QuickSearchWindow window, object source, Key key, ModifierKeys modifiers = ModifierKeys.None) =>
        (bool)typeof(QuickSearchWindow).GetMethod("TryHandleQuickKey", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [source, key, modifiers])!;
    private static void Press(QuickSearchWindow window, UIElement target, Key key)
    {
        if (Route(window, target, key)) return;
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), Environment.TickCount, key)
            { RoutedEvent = Keyboard.KeyDownEvent });
    }
    private static void DoubleClick(QuickSearchWindow window, UIElement target)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Control.MouseDoubleClickEvent, Source = target };
        typeof(QuickSearchWindow).GetMethod("OnResultDoubleClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [target, args]);
    }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    private static async Task Settle() { await Task.Delay(80); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static async Task WaitUntil(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (!condition()) await Task.Delay(20, deadline.Token);
        await Settle();
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
    private static void Save(FrameworkElement window, string path)
    {
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path); encoder.Save(file);
    }
    private sealed class RecordingLauncher : IFileLauncher
    {
        public string? Opened, Revealed, Copied;
        public int ActionCount;
        public void Open(string path) { Opened = path; ActionCount++; }
        public void OpenInDefaultApp(string path) => Open(path);
        public Task<bool> OpenAtLocationAsync(string path, Hit hit, CancellationToken cancellationToken) { Open(path); return Task.FromResult(true); }
        public void OpenImageOcrPreview(ImageOcrPreviewViewModel preview) => throw new InvalidOperationException("Unexpected OCR action.");
        public void RevealInExplorer(string path) { Revealed = path; ActionCount++; }
        public void CopyToClipboard(string text) { Copied = text; ActionCount++; }
    }
    private sealed class GatedSearcher(string[] paths, string best) : ISearcher
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<Hit> SearchAsync(SearchRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (string path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new Hit(path, 1, $"needle matching text from {Path.GetFileName(path)}", [new(0, 6)], Score: 1);
                yield return new Hit(path, 2, "Another needle on this line", [new(8, 6)], Score: 1);
            }
            await Release.Task.WaitAsync(cancellationToken);
            yield return new Hit(best, 1, "needle matching text", [], Score: 100);
        }
    }
    private sealed class CoveredVolumeIndex : IVolumeNameIndex
    {
        public event EventHandler<VolumeIndexStatus>? StatusChanged { add { } remove { } }
        public Task<VolumeTermSearchResult> SearchAsync(VolumeTermSearchRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new VolumeTermSearchResult([], 0, request.ScopeRoots ?? [], [], TimeSpan.Zero));
        public IReadOnlyList<VolumeIndexCandidate> GetCandidateVolumes() => [];
        public IReadOnlyList<VolumeIndexStatus> GetStatuses() => [];
        public Task StartTrackingAsync(IReadOnlyCollection<string> volumeRoots, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<VolumeIndexStatus> BuildAsync(string volumeRoot, VolumeBuildMethod method, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RemoveAsync(string volumeRoot, CancellationToken cancellationToken) => Task.CompletedTask;
        public bool IsReady(string path) => true;
        public Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
