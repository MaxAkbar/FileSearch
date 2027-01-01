using FileSearch.Core.Engine;
using FileSearch.Core.Extractors;
using FileSearch.Core.Queries;
using FileSearch.Core.Replacement;
using FileSearch.Core.Walker;
using FileSearch.Gui.Settings;
using FileSearch.Gui.ViewModels;

namespace FileSearch.Gui.Tests;

public sealed class ReplacementViewModelTests
{
    [Fact]
    public void VisibleResultsOnlyAreCandidatesAndNoNewFilesAreDiscoveredUntilSearch()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            var hidden = Path.Combine(search.SearchPath, "hidden.txt");
            var later = Path.Combine(search.SearchPath, "later.txt");
            File.WriteAllText(hidden, "needle");
            Execute(pump, search.SearchCommand.ExecuteAsync(null));
            search.RefinementQuery = "needle.txt";
            pump.PumpUntil(() => search.FilesVisible == 1, TimeSpan.FromSeconds(10));
            File.WriteAllText(later, "needle");
            replacement.IsOpen = true;
            replacement.ReplaceWith = "thread";
            var row = Assert.Single(replacement.Items);
            Assert.Equal("needle.txt", row.FileName);
            Assert.Null(replacement.SelectedItem);
            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.Empty(row.Item.Changes);
            Execute(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.Equal("thread thread", File.ReadAllText(row.Path));
            Assert.Equal("needle", File.ReadAllText(hidden));
            Assert.Equal("needle", File.ReadAllText(later));
            Assert.Equal(hidden, Assert.Single(search.Files).FullPath);
            Execute(pump, replacement.UndoCommand.ExecuteAsync(null));
            Assert.Equal("needle needle", File.ReadAllText(row.Path));
        });
    }

    [Fact]
    public void EditingReplacementClearsOnlyComparisonsAndPreservesUncheckedRows()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            Execute(pump, search.SearchCommand.ExecuteAsync(null));
            replacement.IsOpen = true;
            var original = Assert.Single(replacement.Items);
            replacement.SelectedItem = original;
            Execute(pump, replacement.ComparisonTask);
            Assert.Equal(2, original.ChangeCount);
            replacement.AllChecked = false;
            replacement.ReplaceWith = "thread";
            Assert.Empty(original.Item.Changes);
            Assert.False(original.IsChecked);
            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.Same(original, Assert.Single(replacement.Items));
            Assert.Contains("thread", Assert.Single(original.Item.Changes).After);
            Assert.False(replacement.ApplyCommand.CanExecute(null));
            replacement.AllChecked = true;
            Assert.True(replacement.ApplyCommand.CanExecute(null));
            search.IncludeSubfolders = false;
            Assert.Empty(replacement.Items);
            Assert.False(replacement.PreviewCommand.CanExecute(null));
            Assert.False(replacement.ApplyCommand.CanExecute(null));
        });
    }

    [Fact]
    public void UnreviewedFileChangedAfterSearchIsSkippedWithoutLosingOtherCheckedChanges()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            var stale = Path.Combine(search.SearchPath, "stale.txt");
            File.WriteAllText(stale, "needle");
            Execute(pump, search.SearchCommand.ExecuteAsync(null));
            File.WriteAllText(stale, "needle added after search");
            replacement.IsOpen = true;
            replacement.ReplaceWith = "thread";
            Execute(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.Contains("Changed since search", replacement.Items.Single(row => row.Path == stale).Status);
            Assert.Equal("needle added after search", File.ReadAllText(stale));
            Assert.Equal("thread thread", File.ReadAllText(Path.Combine(search.SearchPath, "needle.txt")));
            Assert.Equal(stale, Assert.Single(search.Files).FullPath);
        });
    }

    [Fact]
    public void ReviewedFileChangedOnDiskIsSkippedAndUncheckedFileIsUntouched()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            var excluded = Path.Combine(search.SearchPath, "other.txt");
            File.WriteAllText(excluded, "needle");
            Execute(pump, search.SearchCommand.ExecuteAsync(null));
            replacement.IsOpen = true;
            replacement.ReplaceWith = "thread";
            replacement.Items.Single(row => row.Path == excluded).IsChecked = false;
            var selected = replacement.Items.Single(row => row.Path != excluded);
            replacement.SelectedItem = selected;
            Execute(pump, replacement.ComparisonTask);
            File.WriteAllText(selected.Path, "needle edited");
            Execute(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.Contains("Changed since preview", selected.Status);
            Assert.Equal("needle edited", File.ReadAllText(selected.Path));
            Assert.Equal("needle", File.ReadAllText(excluded));
        });
    }

    [Fact]
    public void SavingInReplaceUsesTheVisibleFindOptionsAndLeavesNormalSearchAlone()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            var main = new MainViewModel(search, null!, history, new ApplicationSettingsViewModel(settings, new()), new(),
                null!, new FakeThemeService(), new FakeStyleService(), new FakeShellIntegrationService(), replacement);
            search.QueryText = "type:txt original";
            search.SearchMode = QueryMode.Unified;
            replacement.ToggleCommand.Execute(null);
            main.ActiveQueryText = "needle";
            main.ActiveRegex = true;
            main.ActiveMatchCase = true;
            replacement.Target = ReplacementTarget.Names;
            replacement.ReplaceWith = "thread";
            main.ActiveSaveSearchCommand.Execute(null);

            var saved = Assert.Single(history.SavedSearches);
            Assert.Equal("needle", saved.QueryText);
            Assert.Equal(QueryMode.Regex, saved.SearchMode);
            Assert.True(saved.MatchCase);
            Assert.False(saved.UseQuickSearchMatching);
            Assert.Equal(new[] { SearchTarget.FileNames, SearchTarget.FolderNames }, saved.GetSearchTargets());
            replacement.ToggleCommand.Execute(null);
            Assert.Equal("type:txt original", main.ActiveQueryText);
            Assert.Equal(QueryMode.Unified, search.SearchMode);
            Assert.Same(search.SaveCurrentSearchCommand, main.ActiveSaveSearchCommand);
        });
    }

    [Theory]
    [InlineData("needle", "needle")]
    [InlineData("launch plan", "launch plan")]
    [InlineData("\"launch plan\"", "launch plan")]
    [InlineData("content:\"launch plan\"", "launch plan")]
    [InlineData("type:txt needle", "")]
    [InlineData("needle AND thread", "")]
    [InlineData("needle OR thread", "")]
    [InlineData("needle*", "")]
    [InlineData("semantic:needle", "")]
    public void OpeningReplaceUsesOnlyTextFromTheDefaultSearch(string query, string find)
    {
        Run((pump, search, replacement, settings, history) =>
        {
            search.QueryText = query;
            Assert.Equal(QueryMode.Unified, search.SearchMode);
            replacement.ToggleCommand.Execute(null);
            replacement.ReplaceWith = "Test";
            Assert.Equal(find, replacement.FindText);
            Assert.False(replacement.PreviewCommand.CanExecute(null));
            Assert.False(replacement.ApplyCommand.CanExecute(null));
            if (find.Length == 0)
                Assert.Contains("top search box", replacement.ScopeText);
            replacement.ToggleCommand.Execute(null);
            Assert.Equal(query, search.QueryText);
        });
    }

    [Fact]
    public void ChangingTheNormalSearchReplacesThePreviousFindAndInvalidatesItsPreview()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            replacement.ToggleCommand.Execute(null);
            replacement.FindText = "need";
            replacement.ReplaceWith = "Test";
            Execute(pump, replacement.FindCommand.ExecuteAsync(null));
            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.True(replacement.ApplyCommand.CanExecute(null));
            replacement.ToggleCommand.Execute(null);
            replacement.ToggleCommand.Execute(null);
            Assert.Equal("need", replacement.FindText);
            replacement.ToggleCommand.Execute(null);

            search.QueryText = "thread";
            replacement.ToggleCommand.Execute(null);
            Assert.Equal("thread", replacement.FindText);
            Assert.False(replacement.PreviewCommand.CanExecute(null));
            Assert.Empty(replacement.Items);
            Assert.False(replacement.ApplyCommand.CanExecute(null));
        });
    }

    [Fact]
    public void ReplacementDefaultsStayIndependentOfNormalMatchingOptions()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            search.SearchMode = QueryMode.Regex; search.MatchCase = true;
            replacement.ToggleCommand.Execute(null);
            Assert.Equal(ReplacementTarget.Contents, replacement.Target);
            Assert.False(replacement.UseRegex); Assert.False(replacement.MatchCase);
            Assert.False(replacement.IncludeFormulas); Assert.False(replacement.IncludeExtensions);
            replacement.ToggleCommand.Execute(null);
            Assert.Equal(QueryMode.Regex, search.SearchMode); Assert.True(search.MatchCase);
        });
    }

    [Fact]
    public void PreviewLeavesTheOriginalUnifiedSearchUntouched()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            var appSettings = new ApplicationSettingsViewModel(settings, new());
            var main = new MainViewModel(search, null!, history, appSettings, new(), null!, new FakeThemeService(), new FakeStyleService(), new FakeShellIntegrationService(), replacement);
            search.QueryText = "type:txt needle"; search.SearchMode = QueryMode.Unified;
            replacement.ToggleCommand.Execute(null); Assert.Equal("", main.ActiveQueryText);
            main.ActiveQueryText = "needle"; main.ActiveRegex = true; main.ActiveMatchCase = true;
            Assert.Equal("type:txt needle", search.QueryText); Assert.Equal(QueryMode.Unified, search.SearchMode);
            Assert.False(main.ShowSearchResults);
            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.Equal("needle needle", File.ReadAllText(Path.Combine(search.SearchPath, "needle.txt")));
            replacement.ToggleCommand.Execute(null);
            Assert.Equal("type:txt needle", main.ActiveQueryText); Assert.Equal(QueryMode.Unified, search.SearchMode); Assert.False(main.ActiveRegex);
        });
    }

    [Fact]
    public void SearchWhileReplacingUsesVisibleFindSettingsAndReturnsToPreviewOnRequest()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            var main = new MainViewModel(search, null!, history, new ApplicationSettingsViewModel(settings, new()), new(),
                null!, new FakeThemeService(), new FakeStyleService(), new FakeShellIntegrationService(), replacement);
            search.QueryText = "old query";
            replacement.ToggleCommand.Execute(null);
            main.ActiveQueryText = @"^nee\w+\.txt$";
            main.ActiveRegex = true;
            main.ActiveMatchCase = true;
            replacement.Target = ReplacementTarget.Names;
            replacement.NameTarget = ReplacementNameTarget.Files;
            replacement.IncludeExtensions = true;
            replacement.ReplaceWith = "thread.txt";

            Execute(pump, main.ActiveStartCommand.ExecuteAsync(null));
            Assert.True(main.ShowSearchResults);
            Assert.True(replacement.IsOpen);
            Assert.Equal("thread.txt", replacement.ReplaceWith);
            Assert.Equal(main.ActiveQueryText, search.QueryText);
            Assert.Equal(QueryMode.Regex, search.SearchMode);
            Assert.True(search.MatchCase);
            Assert.Equal([SearchTarget.FileNames], search.CurrentSearchTargets);
            Assert.Equal("needle.txt", Path.GetFileName(Assert.Single(search.Files).FullPath));
            Assert.Empty(replacement.Items);
            Assert.False(replacement.ApplyCommand.CanExecute(null));

            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.False(main.ShowSearchResults);
            Assert.Single(replacement.Items);
            Assert.True(replacement.ApplyCommand.CanExecute(null));

            Execute(pump, main.ActiveStartCommand.ExecuteAsync(null));
            Assert.True(main.ShowSearchResults);
            Assert.Empty(replacement.Items);
            Assert.False(replacement.ApplyCommand.CanExecute(null));
            Assert.True(File.Exists(Path.Combine(search.SearchPath, "needle.txt")));
            replacement.ToggleCommand.Execute(null);
            Assert.Same(search.SearchCommand, main.ActiveStartCommand);
            Assert.True(main.ShowSearchResults);
        });
    }

    [Fact]
    public void ApplyingAndUndoingPersistPathReferencesWithoutRescanning()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            var oldPath = Path.Combine(search.SearchPath, "needle.txt"); var newPath = Path.Combine(search.SearchPath, "thread.txt");
            history.FavoriteResults.Add(new() { Path = oldPath });
            settings.Current.QuickSearchPinnedPaths.Add(oldPath);
            history.Workspaces.Add(new() { Name = "test", Search = new() { SearchPath = search.SearchPath, QueryText = "needle" }, PinnedPaths = [oldPath] });
            replacement.IsOpen = true; replacement.Target = ReplacementTarget.Names; replacement.FindText = "needle"; replacement.ReplaceWith = "thread";
            Execute(pump, replacement.FindCommand.ExecuteAsync(null));
            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null)); Execute(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.True(File.Exists(newPath)); Assert.False(replacement.ApplyCommand.CanExecute(null)); Assert.True(replacement.CanUndo);
            Assert.Equal(newPath, Assert.Single(history.FavoriteResults).Path); Assert.Equal(newPath, Assert.Single(settings.Current.QuickSearchPinnedPaths));
            Assert.Equal(newPath, Assert.Single(history.Workspaces).PinnedPaths.Single());
            Execute(pump, replacement.UndoCommand.ExecuteAsync(null));
            Assert.True(File.Exists(oldPath)); Assert.Equal(oldPath, Assert.Single(history.FavoriteResults).Path); Assert.False(replacement.CanUndo);
        });
    }

    [Fact]
    public void SkippedItemsDoNotObscureChangesOrParticipateInSelection()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            var unsupported = Path.Combine(search.SearchPath, "asset.ico");
            File.WriteAllText(unsupported, "needle");
            Execute(pump, search.SearchCommand.ExecuteAsync(null));
            replacement.IsOpen = true;
            replacement.FindText = "needle";
            replacement.ReplaceWith = "thread";
            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null));

            var change = Assert.Single(replacement.DisplayedItems);
            Assert.Null(replacement.SelectedItem);
            replacement.SelectedItem = change;
            Execute(pump, replacement.ComparisonTask);
            Assert.True(change.CanApply);
            Assert.Equal(2, change.ChangeCount);
            Assert.True(replacement.CanSwitchLists);
            Assert.Contains("thread", Assert.Single(change.Item.Changes).After);

            replacement.SwitchListCommand.Execute(null);
            var skipped = Assert.Single(replacement.DisplayedItems);
            Assert.Same(skipped, replacement.SelectedItem);
            Assert.Equal(unsupported, skipped.Path);
            Assert.NotEmpty(skipped.Status);
            Assert.False(skipped.CanApply);
            Assert.False(replacement.CanChooseItems);
            Assert.False(replacement.ApplyCommand.CanExecute(null));

            replacement.SwitchListCommand.Execute(null);
            Assert.Same(change, replacement.SelectedItem);
            Assert.True(replacement.AllChecked);
            Assert.True(replacement.ApplyCommand.CanExecute(null));
            Execute(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.Equal("needle", File.ReadAllText(unsupported));
            Assert.Equal("thread thread", File.ReadAllText(change.Path));
            Execute(pump, replacement.UndoCommand.ExecuteAsync(null));
            Assert.False(replacement.CanSwitchLists);
            Assert.False(replacement.ShowingSkipped);
            Assert.Equal("needle needle", File.ReadAllText(change.Path));
        });
    }

    [Fact]
    public void OnlySkippedItemsShowReasonsAndResetWhenTheQueryChanges()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            File.WriteAllText(Path.Combine(search.SearchPath, "asset.ico"), "untouched");
            replacement.IsOpen = true;
            replacement.FindText = "untouched";
            Execute(pump, replacement.FindCommand.ExecuteAsync(null));
            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.True(replacement.ShowingSkipped);
            Assert.False(replacement.CanSwitchLists);
            Assert.False(replacement.CanChooseItems);
            Assert.False(replacement.ApplyCommand.CanExecute(null));
            Assert.Equal("asset.ico", replacement.SelectedItem?.FileName);
            Assert.Equal(0, replacement.CheckedCount);

            replacement.FindText = "needle";
            Assert.False(replacement.ShowingSkipped);
            Assert.Empty(replacement.DisplayedItems);
            Assert.Null(replacement.SelectedItem);
            Execute(pump, replacement.FindCommand.ExecuteAsync(null));
            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.Equal("needle.txt", Assert.Single(replacement.Items).FileName);
        });
    }

    [Fact]
    public void UncheckingRowsPreventsApplyAndChangesExactCounts()
    {
        Run((pump, search, replacement, settings, history) =>
        {
            Execute(pump, search.SearchCommand.ExecuteAsync(null));
            replacement.IsOpen = true;
            replacement.FindText = "needle"; replacement.ReplaceWith = "thread";
            Execute(pump, replacement.PreviewCommand.ExecuteAsync(null));
            replacement.Items[0].IsChecked = false; Assert.Equal(0, replacement.CheckedCount); Assert.False(replacement.ApplyCommand.CanExecute(null));
        });
    }

    [Fact]
    public void CtrlHDefaultCanBeConfiguredAndPersists()
    {
        var settings = new FakeSettingsService(); var vm = new ApplicationSettingsViewModel(settings, new());
        Assert.Equal(AppShortcutGesture.CtrlH, vm.GetShortcut(AppShortcutAction.FindAndReplace));
        var binding = Assert.Single(vm.ShortcutBindings, binding => binding.Action == AppShortcutAction.FindAndReplace);
        binding.SetGesture(AppShortcutGesture.CtrlO);
        Assert.Equal(AppShortcutGesture.CtrlO, settings.Current.Shortcuts.FindAndReplace);
        var reloaded = new ApplicationSettingsViewModel(settings, new());
        Assert.Equal(AppShortcutGesture.CtrlO, reloaded.GetShortcut(AppShortcutAction.FindAndReplace));
    }

    private static void Execute(PumpingSynchronizationContext pump, Task task)
    {
        pump.PumpUntil(() => task.IsCompleted, TimeSpan.FromSeconds(20)); task.GetAwaiter().GetResult();
    }
    private static void Run(Action<PumpingSynchronizationContext, SearchViewModel, ReplacementViewModel, FakeSettingsService, HistoryViewModel> action) => StaTestDispatcher.Run(() =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "replacement-gui-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var previous = SynchronizationContext.Current; var pump = new PumpingSynchronizationContext(); SynchronizationContext.SetSynchronizationContext(pump);
        try
        {
            File.WriteAllText(Path.Combine(directory, "needle.txt"), "needle needle");
            var settings = new FakeSettingsService(); var status = new StatusBarViewModel(); var appSettings = new ApplicationSettingsViewModel(settings, status);
            var history = new HistoryViewModel(settings, appSettings, status); var plain = new PlainTextExtractor(); var registry = new ExtractorRegistry([plain], plain);
            using var search = new SearchViewModel(new Searcher(new FileWalker(), registry), registry, new QueryFactory(), new FakePreviewService(), new FakeFileLauncher(), settings,
                new FakeFileTypeOptionsStore(), new FakeFolderPicker(), history, status);
            search.SearchPath = directory; search.QueryText = "needle";
            using var service = new ReplacementService(new() { BackupDirectory = Path.Combine(directory, "backups") });
            using var replacement = new ReplacementViewModel(service, search, settings, history, status);
            action(pump, search, replacement, settings, history);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); Directory.Delete(directory, true); }
    });
}
