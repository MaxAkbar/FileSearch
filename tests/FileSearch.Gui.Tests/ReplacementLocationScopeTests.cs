using System.Runtime.CompilerServices;
using FileSearch.Core.Engine;
using FileSearch.Core.Extractors;
using FileSearch.Core.Queries;
using FileSearch.Core.Replacement;
using FileSearch.Gui.Settings;
using FileSearch.Gui.ViewModels;

namespace FileSearch.Gui.Tests;

public sealed class ReplacementLocationScopeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FileSearchReplacementScope-" + Guid.NewGuid().ToString("N"));

    public ReplacementLocationScopeTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(LocationScopeKind.SelectedIndexedLocations)]
    [InlineData(LocationScopeKind.AllIndexedLocations)]
    public void IndexedScopeCannotPreviewOrApplyToTheUnusedRememberedFolder(LocationScopeKind scope)
    {
        Run(new RecordingReplacementService(), (pump, search, replacement, service, file) =>
        {
            search.SelectedLocationScope = scope;
            replacement.FindText = "needle";
            replacement.ReplaceWith = "thread";

            Assert.False(replacement.PreviewCommand.CanExecute(null));
            Assert.False(replacement.ApplyCommand.CanExecute(null));
            Assert.Contains("Choose Selected folder", replacement.ScopeText);
            Assert.Contains("Browse", replacement.ScopeText);
            Assert.DoesNotContain(search.SearchPath, replacement.ScopeText);
            Complete(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Complete(pump, replacement.ApplyCommand.ExecuteAsync(null));

            Assert.Empty(service.PreviewRequests);
            Assert.Equal(0, service.ApplyCalls);
            Assert.Empty(replacement.Items);
            Assert.Equal("needle", File.ReadAllText(file));
        });
    }

    [Theory]
    [InlineData("live")]
    [InlineData("indexed")]
    public void OnlySelectingARowReadsItAndApplyUsesCheckedPathsWithoutSearchingAgain(string route)
    {
        var searcher = new TestSearcher(route);
        Run(new RecordingReplacementService(), (pump, search, replacement, service, file) =>
        {
            search.QueryText = "Sweepstakes Details";
            Complete(pump, search.SearchCommand.ExecuteAsync(null));
            Assert.Equal(SearchRunState.Finished, search.RunState);
            replacement.IsOpen = true;
            replacement.ReplaceWith = "test";
            var row = Assert.Single(replacement.Items);
            Assert.Null(replacement.SelectedItem);
            Complete(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.Empty(service.PreviewRequests);
            Assert.Equal(1, searcher.Calls);

            replacement.SelectedItem = row;
            Complete(pump, replacement.ComparisonTask);
            var request = Assert.Single(service.PreviewRequests);
            Assert.Equal([file], request.SourcePaths);
            Assert.True(request.RecheckSourceMetadata);
            Assert.NotEmpty(row.Item.Changes);
            replacement.SelectedItem = null;
            replacement.SelectedItem = row;
            Assert.Single(service.PreviewRequests);
            Complete(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.Equal(file, Assert.Single(service.Applied).Path);
            Assert.Same(row.Item, service.Applied[0].Preview);
            Complete(pump, replacement.UndoCommand.ExecuteAsync(null));
            Assert.Equal(1, searcher.Calls);
            Assert.Single(service.PreviewRequests);
        }, searcher);
    }

    [Theory]
    [InlineData("stop", SearchRunState.Stopped)]
    [InlineData("partial", SearchRunState.Partial)]
    [InlineData("skipped", SearchRunState.Partial)]
    [InlineData("read-error", SearchRunState.Partial)]
    public void IncompleteResultsRequireConfirmationAndNeverExpandToTheFolder(string scenario, SearchRunState expectedState)
    {
        var searcher = new TestSearcher(scenario);
        var confirmed = false;
        string? warning = null;
        Run(new RecordingReplacementService(), (pump, search, replacement, service, file) =>
        {
            search.QueryText = "needle";
            var task = search.SearchCommand.ExecuteAsync(null);
            if (scenario == "stop")
            {
                pump.PumpUntil(() => search.Files.Count == 1, TimeSpan.FromSeconds(10));
                Assert.Equal(SearchRunState.Searching, search.RunState);
                Assert.False(replacement.ToggleCommand.CanExecute(null));
                Assert.False(replacement.PreviewCommand.CanExecute(null));
                search.CancelCommand.Execute(null);
            }
            Complete(pump, task);
            Assert.Equal(expectedState, search.RunState);
            Assert.True(replacement.ToggleCommand.CanExecute(null));
            replacement.IsOpen = true;
            replacement.ReplaceWith = "test";
            Assert.True(replacement.HasPartialResults);
            Assert.Single(replacement.Items);
            Complete(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.Contains("Only checked", warning);
            Assert.Equal(0, service.ApplyCalls);
            confirmed = true;
            Complete(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.Equal(file, Assert.Single(service.Applied).Path);
            Assert.Null(service.Applied[0].Preview);
            Assert.Empty(service.PreviewRequests);
            Assert.Equal(1, searcher.Calls);
        }, searcher, message => { warning = message; return confirmed; });
    }

    [Theory]
    [InlineData("failure", SearchRunState.Failed)]
    [InlineData("changed", SearchRunState.Idle)]
    public void InvalidSearchNeverFallsBackToScanning(string scenario, SearchRunState expectedState)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Run(new RecordingReplacementService(), (pump, search, replacement, service, file) =>
        {
            search.QueryText = "needle";
            var task = search.SearchCommand.ExecuteAsync(null);
            if (scenario == "changed") search.FileNamePattern = "*.txt";
            ready.TrySetResult();
            Complete(pump, task);
            Assert.Equal(expectedState, search.RunState);
            replacement.IsOpen = true;
            Assert.False(replacement.PreviewCommand.CanExecute(null));
            Complete(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.Empty(service.PreviewRequests);
            Assert.Empty(replacement.Items);
        }, new TestSearcher(scenario, ready.Task));
    }

    [Fact]
    public void SwitchingScopeInvalidatesThePlanAndReturningToFolderRequiresAFreshPreview()
    {
        Run(new RecordingReplacementService(), (pump, search, replacement, service, file) =>
        {
            search.QueryText = "needle";
            Complete(pump, search.SearchCommand.ExecuteAsync(null));
            replacement.IsOpen = true;
            replacement.ReplaceWith = "thread";
            Assert.Single(replacement.Items);
            Assert.True(replacement.ApplyCommand.CanExecute(null));

            search.SelectedLocationScope = LocationScopeKind.AllIndexedLocations;
            Assert.Empty(replacement.Items);
            Assert.False(replacement.ApplyCommand.CanExecute(null));
            Assert.False(replacement.PreviewCommand.CanExecute(null));
            Complete(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.Equal(0, service.ApplyCalls);

            search.SelectedLocationScope = LocationScopeKind.SelectedFolder;
            Assert.False(replacement.PreviewCommand.CanExecute(null));
            Assert.False(replacement.ApplyCommand.CanExecute(null));
            Complete(pump, replacement.FindCommand.ExecuteAsync(null));
            Complete(pump, replacement.PreviewCommand.ExecuteAsync(null));
            Assert.Empty(service.PreviewRequests);
            Assert.True(replacement.ApplyCommand.CanExecute(null));
            Assert.Equal("needle", File.ReadAllText(file));
        }, new TestSearcher("live"));
    }

    [Fact]
    public void AComparisonThatIgnoresCancellationCannotPublishAfterScopeChanges()
    {
        Run(new RecordingReplacementService(deferPreview: true), (pump, search, replacement, service, file) =>
        {
            search.QueryText = "needle";
            Complete(pump, search.SearchCommand.ExecuteAsync(null));
            replacement.IsOpen = true;
            replacement.ReplaceWith = "thread";
            var row = Assert.Single(replacement.Items);
            replacement.SelectedItem = row;
            var pending = replacement.ComparisonTask;
            Assert.Single(service.PreviewRequests);
            search.SelectedLocationScope = LocationScopeKind.SelectedIndexedLocations;
            Assert.True(service.PreviewToken.IsCancellationRequested);
            service.CompletePreview();
            Complete(pump, pending);

            Assert.Empty(row.Item.Changes);
            Assert.Empty(replacement.Items);
            Assert.False(replacement.ApplyCommand.CanExecute(null));
            Assert.Contains("Choose Selected folder", replacement.Summary);
            Complete(pump, replacement.ApplyCommand.ExecuteAsync(null));
            Assert.Equal(0, service.ApplyCalls);
        }, new TestSearcher("live"));
    }

    [Fact]
    public void ExplicitUndoRemainsAvailableInAnIndexedScope()
    {
        Run(new RecordingReplacementService(canUndo: true), (pump, search, replacement, service, file) =>
        {
            search.SelectedLocationScope = LocationScopeKind.AllIndexedLocations;
            Assert.True(replacement.UndoCommand.CanExecute(null));
            Complete(pump, replacement.UndoCommand.ExecuteAsync(null));

            Assert.Equal(1, service.UndoCalls);
            Assert.Empty(service.PreviewRequests);
            Assert.Equal(0, service.ApplyCalls);
            Assert.Equal("needle", File.ReadAllText(file));
        });
    }

    private void Run(RecordingReplacementService service,
        Action<PumpingSynchronizationContext, SearchViewModel, ReplacementViewModel, RecordingReplacementService, string> action,
        ISearcher? searcher = null, Func<string, bool>? confirm = null) => StaTestDispatcher.Run(() =>
    {
        string file = Path.Combine(_root, "needle.txt");
        File.WriteAllText(file, "needle");
        var previous = SynchronizationContext.Current;
        var pump = new PumpingSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(pump);
        try
        {
            var settings = new FakeSettingsService();
            var status = new StatusBarViewModel();
            var history = new HistoryViewModel(settings, new ApplicationSettingsViewModel(settings, status), status);
            using var search = new SearchViewModel(searcher ?? new EmptySearcher(), new ExtractorRegistry([]), new QueryFactory(),
                new FakePreviewService(), new FakeFileLauncher(), settings, new FakeFileTypeOptionsStore(), new FakeFolderPicker(), history, status);
            search.SearchPath = _root;
            search.QueryText = "";
            using var replacement = new ReplacementViewModel(service, search, settings, history, status, confirmPartial: confirm);
            action(pump, search, replacement, service, file);
        }
        finally { service.CompletePreview(); SynchronizationContext.SetSynchronizationContext(previous); }
    });

    private static void Complete(PumpingSynchronizationContext pump, Task task)
    {
        pump.PumpUntil(() => task.IsCompleted, TimeSpan.FromSeconds(10));
        task.GetAwaiter().GetResult();
    }

    private sealed class TestSearcher(string scenario, Task? wait = null) : ISearcher
    {
        public int Calls { get; private set; }
        public async IAsyncEnumerable<Hit> SearchAsync(SearchRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Calls++;
            if (wait is not null) await wait.WaitAsync(cancellationToken);
            yield return new Hit(Path.Combine(request.Roots[0], "needle.txt"), 1, request.RawQuery!, [],
                Route: scenario == "indexed" ? HitRoute.Indexed : HitRoute.Live);
            if (scenario == "stop") await Task.Delay(Timeout.Infinite, cancellationToken);
            if (scenario == "failure") throw new IOException("Search failed");
            if (scenario == "partial") request.Status?.Invoke("Partial: incomplete archive");
            if (scenario == "skipped") request.Progress?.Invoke(new SearchProgress(2, 1, 1, 1, 0));
            if (scenario == "read-error") request.Progress?.Invoke(new SearchProgress(2, 1, 1, 0, 1));
        }
    }

    private sealed class EmptySearcher : ISearcher
    {
        public async IAsyncEnumerable<Hit> SearchAsync(SearchRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        { await Task.CompletedTask; yield break; }
    }

    private sealed class RecordingReplacementService(bool deferPreview = false, bool canUndo = false) : IReplacementService
    {
        private readonly TaskCompletionSource<ReplacementPlan> _preview = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<ReplacementRequest> PreviewRequests { get; } = [];
        public CancellationToken PreviewToken { get; private set; }
        public int ApplyCalls { get; private set; }
        public int UndoCalls { get; private set; }

        public Task<ReplacementPlan> PreviewAsync(ReplacementRequest request, CancellationToken cancellationToken)
        {
            PreviewRequests.Add(request); PreviewToken = cancellationToken;
            return deferPreview ? _preview.Task : Task.FromResult(Plan(request));
        }

        public void CompletePreview()
        {
            if (PreviewRequests.Count > 0) _preview.TrySetResult(Plan(PreviewRequests[0]));
        }

        private static ReplacementPlan Plan(ReplacementRequest request) => new(request,
        [
            new("item", Path.Combine(request.Roots[0], "needle.txt"), false, "fingerprint", "identity", 1,
                [new ReplacementChange("line 1", "needle", "thread")]),
        ]);

        public IReadOnlyList<ReplacementSource> Applied { get; private set; } = [];
        public Task<ReplacementBatchResult> ApplySearchResultsAsync(ReplacementRequest request, IReadOnlyList<ReplacementSource> checkedResults, CancellationToken cancellationToken)
        {
            ApplyCalls++;
            Applied = checkedResults;
            return Task.FromResult(new ReplacementBatchResult(null, checkedResults.Select(source => new ReplacementOutcome(source.Path, true, "Applied")).ToList()));
        }

        public Task<ReplacementBatchResult> ApplyAsync(ReplacementPlan plan, IReadOnlySet<string> checkedItemIds, CancellationToken cancellationToken)
        { ApplyCalls++; return Task.FromResult(new ReplacementBatchResult(null, [])); }
        public Task<ReplacementBatchResult> UndoAsync(CancellationToken cancellationToken)
        { UndoCalls++; return Task.FromResult(new ReplacementBatchResult(null, [])); }
        public Task<bool> CanUndoAsync(CancellationToken cancellationToken) => Task.FromResult(canUndo);
        public Task<ReplacementRecoveryGroup?> GetLastRecoveryGroupAsync(CancellationToken cancellationToken) => Task.FromResult<ReplacementRecoveryGroup?>(null);
        public Task<ReplacementBatchResult> UndoGroupAsync(string groupId, CancellationToken cancellationToken) => UndoAsync(cancellationToken);
    }
}
