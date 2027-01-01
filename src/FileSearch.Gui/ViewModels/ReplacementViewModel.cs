using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileSearch.Core.Engine;
using FileSearch.Core.Indexing;
using FileSearch.Core.Queries;
using FileSearch.Core.Replacement;
using FileSearch.Gui.Services;
using FileSearch.Gui.Settings;

namespace FileSearch.Gui.ViewModels;

public sealed partial class ReplacementItemViewModel : ObservableObject
{
    public ReplacementItemViewModel(ReplacementItem item) { Item = item; _isChecked = item.CanApply; _status = item.SkipReason ?? "Ready"; }
    internal ReplacementItemViewModel(FileResultViewModel file, string? skipReason)
        : this(new ReplacementItem("", file.FullPath, file.IsDirectory, "", "", 0, [], SkipReason: skipReason))
    {
        Source = file;
        if (skipReason is null)
        {
            IsPending = true;
            _isChecked = true;
            _status = file.MatchCountText;
        }
    }

    internal FileResultViewModel? Source { get; }
    internal bool IsPending { get; private set; }
    public ReplacementItem Item { get; private set; }

    internal void SetComparison(ReplacementItem? comparison)
    {
        var source = Source!;
        IsPending = comparison is null;
        Item = comparison ?? new ReplacementItem("", Path, source.IsDirectory, "", "", 0, []);
        Destination = comparison?.NewPath;
        Status = comparison is null ? source.MatchCountText : comparison.SkipReason ?? "Ready";
        OnPropertyChanged(nameof(Item));
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(IsChecked));
        OnPropertyChanged(nameof(ChangeCount));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Preview));
    }

    public string Path => Item.Path;
    public string FileName => System.IO.Path.GetFileName(Path);
    public int ChangeCount => Item.ChangeCount;
    public bool CanApply => IsPending || Item.CanApply;
    private bool _isChecked;
    public bool IsChecked
    {
        get => CanApply && _isChecked;
        set { if (CanApply) SetProperty(ref _isChecked, value); }
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText))] private string _status;
    public string StatusText => ChangeCount == 0 ? Status
        : $"{ChangeCount:N0} {(ChangeCount == 1 ? "change" : "changes")} · {Status}";
    [ObservableProperty] private string? _destination;
    public string Preview => string.Join("\n\n", Item.Changes.Select(change => $"{change.Location}\nBEFORE\n{change.Before}\n\nAFTER\n{change.After}"));
}

public sealed partial class ReplacementViewModel : ObservableObject, IDisposable
{
    private readonly IReplacementService _service;
    private readonly SearchViewModel _search;
    private readonly ISettingsService _settings;
    private readonly HistoryViewModel _history;
    private readonly StatusBarViewModel _status;
    private readonly IIndexingService? _indexing;
    private readonly IBackgroundIndexerProcessService? _background;
    private CancellationTokenSource? _cancellation;
    private readonly Func<string, bool> _confirmPartial;
    private CancellationTokenSource? _comparison;
    private readonly HashSet<ReplacementItemViewModel> _reviewed = [];
    private bool _hasResults;
    private bool _disposed;
    private bool _externalBusy;
    private bool _opening;
    private bool _changingAll;
    private ReplacementItemViewModel? _selectedChange;
    private List<ReplacementItemViewModel> _skippedItems = [];
    private const string PreviewPrompt = "Search to find items";
    private const string FolderScopeRequired = "Choose Selected folder scope and Browse to choose a folder before previewing or applying replacements.";

    public ReplacementViewModel(IReplacementService service, SearchViewModel search, ISettingsService settings,
        HistoryViewModel history, StatusBarViewModel status, IIndexingService? indexing = null, IBackgroundIndexerProcessService? background = null,
        Func<string, bool>? confirmPartial = null)
    {
        _service = service; _search = search; _settings = settings; _history = history; _status = status; _indexing = indexing; _background = background;
        _confirmPartial = confirmPartial ?? (message => System.Windows.MessageBox.Show(message, "Incomplete search",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes);
        _search.PropertyChanged += SearchChanged;
        _ = RefreshUndoAvailabilityAsync();
    }

    public IReadOnlyList<ReplacementItemViewModel> Items { get; private set; } = [];
    public Task ComparisonTask { get; private set; } = Task.CompletedTask;
    public bool ShowingSkipped { get; private set; }
    public IReadOnlyCollection<ReplacementItemViewModel> DisplayedItems => ShowingSkipped ? _skippedItems : Items;
    public bool CanSwitchLists => Items.Count > 0 && _skippedItems.Count > 0;
    public string SwitchListText => ShowingSkipped ? "Back to changes" : $"View skipped ({_skippedItems.Count:N0})";
    public string ReviewHeading => ShowingSkipped && !IsBusy
        ? $"{_skippedItems.Count:N0} {(_skippedItems.Count == 1 ? "item" : "items")} skipped" : Summary;
    public IReadOnlyList<ReplacementTarget> Targets { get; } = Enum.GetValues<ReplacementTarget>();
    public IReadOnlyList<ReplacementNameTarget> NameTargets { get; } = Enum.GetValues<ReplacementNameTarget>();
    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private bool _isShowingMatches;
    [ObservableProperty] private string _findText = "";
    [ObservableProperty] private string _replaceWith = "";
    [ObservableProperty] private bool _useRegex;
    [ObservableProperty] private bool _matchCase;
    [ObservableProperty] private ReplacementTarget _target;
    [ObservableProperty] private ReplacementNameTarget _nameTarget = ReplacementNameTarget.Both;
    [ObservableProperty] private bool _includeExtensions;
    [ObservableProperty] private bool _includeFormulas;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canUndo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReviewHeading))] private string _summary = PreviewPrompt;
    [ObservableProperty] private ReplacementItemViewModel? _selectedItem;
    public bool IsNames => Target == ReplacementTarget.Names;
    public bool IsContents => !IsNames;
    public bool CanEdit => !IsBusy && !_externalBusy;
    internal bool CanStartExternalOperation => !IsBusy && !_search.IsSearching;
    internal void SetExternalBusy(bool busy)
    {
        _externalBusy = busy; _search.IsReplacementBusy = busy || IsBusy;
        OnPropertyChanged(nameof(CanEdit));
        NotifyPreviewState();
        PreviewCommand.NotifyCanExecuteChanged(); ApplyCommand.NotifyCanExecuteChanged();
        UndoCommand.NotifyCanExecuteChanged(); ToggleCommand.NotifyCanExecuteChanged(); ClearFindCommand.NotifyCanExecuteChanged();
    }
    private bool HasSearch => _search.RunState is SearchRunState.Finished or SearchRunState.Stopped or SearchRunState.Partial;
    private bool MatchesSearch => HasSearch && _search.IsFolderLocationScope && FindText.Length > 0 &&
        FindText == FindTextFromSearch() && MatchCase == _search.MatchCase && UseRegex == (_search.SearchMode == QueryMode.Regex);
    public bool HasPartialResults => _hasResults && _search.RunState is SearchRunState.Stopped or SearchRunState.Partial;
    public string PartialWarning => (_search.RunState == SearchRunState.Stopped ? "Search stopped." : "Search is incomplete.") +
        " Only checked items in this list will be changed. Other files will not be searched.";
    public string ScopeText => !_search.IsFolderLocationScope ? FolderScopeRequired
        : string.IsNullOrWhiteSpace(_search.SearchPath) ? "Choose a folder"
        : string.IsNullOrEmpty(FindText) ? "Enter the text to find in the top search box, then choose Search."
        : _search.IsSearching ? "Searching…"
        : !MatchesSearch ? "Choose Search to find matches for these settings."
        : $"Visible results in {_search.FolderContextText}, {(UseRegex ? "regular expression" : "exact text")}{(MatchCase ? ", case sensitive" : "")}";
    public string ScopeDetails => _search.IsFolderLocationScope
        ? "Select a result to compare it. Apply replaces all matching occurrences in each checked item. Run Search again to include new files."
        : FolderScopeRequired;
    public int CheckedCount => Items.Count(item => item.IsChecked && item.CanApply);
    public string CheckedChangesText => CheckedCount == 1 ? "1 item checked" : $"{CheckedCount:N0} items checked";
    public bool CanChooseItems => !ShowingSkipped && CanEdit && _hasResults && Items.Count > 0;
    public bool NoMatches => _hasResults && DisplayedItems.Count == 0;
    public bool AllChecked
    {
        get => CanChooseItems && Items.Any(item => item.CanApply) && Items.All(item => !item.CanApply || item.IsChecked);
        set
        {
            if (!CanChooseItems) return;
            _changingAll = true;
            try
            {
                foreach (var item in Items.Where(item => item.CanApply))
                    item.IsChecked = value;
            }
            finally { _changingAll = false; }
            UpdateSelection();
        }
    }

    [RelayCommand]
    private void SwitchList()
    {
        if (!CanSwitchLists || !CanEdit) return;
        if (!ShowingSkipped) _selectedChange = SelectedItem;
        ShowList(!ShowingSkipped);
    }

    private void ShowList(bool skipped)
    {
        ShowingSkipped = skipped;
        OnPropertyChanged(nameof(ShowingSkipped));
        OnPropertyChanged(nameof(DisplayedItems));
        OnPropertyChanged(nameof(CanSwitchLists));
        OnPropertyChanged(nameof(SwitchListText));
        SelectedItem = skipped ? _skippedItems[0] : _selectedChange;
        NotifyPreviewState();
        ApplyCommand.NotifyCanExecuteChanged();
    }

    private QueryMode FindMode => UseRegex ? QueryMode.Regex : QueryMode.PlainText;
    private List<SearchTarget> FindTargets => IsContents ? [SearchTarget.Content] : NameTarget switch
    {
        ReplacementNameTarget.Files => [SearchTarget.FileNames],
        ReplacementNameTarget.Folders => [SearchTarget.FolderNames],
        _ => [SearchTarget.FileNames, SearchTarget.FolderNames],
    };

    private bool CanFind() => CanEdit && !_search.IsSearching && !string.IsNullOrWhiteSpace(FindText)
        && (!_search.IsFolderLocationScope || !string.IsNullOrWhiteSpace(_search.SearchPath));

    [RelayCommand(CanExecute = nameof(CanFind))]
    private async Task FindAsync()
    {
        if (!CanFind()) return;

        // Only an explicit Search makes the visible find settings the current search.
        // A replacement preview still leaves the original search untouched.
        Invalidate();
        IsShowingMatches = true;
        _search.QueryText = FindText;
        _search.SearchMode = FindMode;
        _search.UseQuickSearchMatching = false;
        _search.MatchCase = MatchCase;
        _search.SetSearchTargets(FindTargets);
        await _search.SearchCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void SaveFindSearch()
    {
        var saved = _search.CreateSavedSearch();
        saved.QueryText = FindText;
        saved.SearchMode = FindMode;
        saved.UseQuickSearchMatching = false;
        saved.MatchCase = MatchCase;
        saved.SearchTargets = FindTargets;
        _search.SaveSearch(saved);
    }

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private void Toggle() => IsOpen = !IsOpen;
    private bool CanToggle() => CanEdit && !_search.IsSearching;

    partial void OnIsOpenChanged(bool value)
    {
        IsShowingMatches = false;
        Invalidate();
        if (!value) return;
        _opening = true;
        try
        {
            if (string.IsNullOrEmpty(FindText)) FindText = FindTextFromSearch();
            if (HasSearch)
            {
                UseRegex = _search.SearchMode == QueryMode.Regex;
                MatchCase = _search.MatchCase;
                var targets = _search.CurrentSearchTargets;
                Target = targets.Contains(SearchTarget.Content) ? ReplacementTarget.Contents : ReplacementTarget.Names;
                NameTarget = targets switch
                {
                    [SearchTarget.FileNames] => ReplacementNameTarget.Files,
                    [SearchTarget.FolderNames] => ReplacementNameTarget.Folders,
                    _ => ReplacementNameTarget.Both
                };
            }
        }
        finally { _opening = false; }
        if (MatchesSearch) LoadVisibleResults();
        NotifyScopeChanged();
    }

    private string FindTextFromSearch()
    {
        if (_search.SearchMode is QueryMode.PlainText or QueryMode.Regex)
            return _search.QueryText;
        if (_search.SearchMode != QueryMode.Unified)
            return "";

        // Reuse the parsed query. A single quoted phrase supplies its unquoted text.
        var text = _search.QueryText.Trim();
        var chips = _search.QueryChips;
        if (chips is [{ Field: "Content" } term] && term.RawText == text)
            return term.Value;

        // Adjacent words can be previewed as one exact phrase. Don't drop filters
        // or explicit operators and accidentally replace outside the intended scope.
        return chips.Count > 1 && chips.All(chip => chip.Field == "Content") &&
            text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).SequenceEqual(chips.Select(chip => chip.Value))
            ? text : "";
    }

    partial void OnFindTextChanged(string value) => InvalidateScope();
    partial void OnReplaceWithChanged(string value) => ResetComparisons();
    partial void OnUseRegexChanged(bool value) => InvalidateScope();
    partial void OnMatchCaseChanged(bool value) => InvalidateScope();
    partial void OnTargetChanged(ReplacementTarget value) { OnPropertyChanged(nameof(IsNames)); OnPropertyChanged(nameof(IsContents)); InvalidateScope(); }
    partial void OnNameTargetChanged(ReplacementNameTarget value) => InvalidateScope();
    partial void OnIncludeExtensionsChanged(bool value) => ResetComparisons();
    partial void OnIncludeFormulasChanged(bool value) => ResetComparisons();
    partial void OnCanUndoChanged(bool value) => UndoCommand.NotifyCanExecuteChanged();
    partial void OnIsBusyChanged(bool value)
    {
        _search.IsReplacementBusy = value || _externalBusy;
        OnPropertyChanged(nameof(CanStartExternalOperation));
        OnPropertyChanged(nameof(CanEdit));
        NotifyPreviewState();
        PreviewCommand.NotifyCanExecuteChanged(); ApplyCommand.NotifyCanExecuteChanged(); UndoCommand.NotifyCanExecuteChanged(); ToggleCommand.NotifyCanExecuteChanged(); CancelCommand.NotifyCanExecuteChanged(); ClearFindCommand.NotifyCanExecuteChanged();
    }

    private void SearchChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!IsOpen && args.PropertyName is nameof(SearchViewModel.QueryText) or nameof(SearchViewModel.SearchMode))
        {
            // Keep an edited find value when toggling back to the same search only.
            FindText = "";
            return;
        }
        if (args.PropertyName == nameof(SearchViewModel.RunState))
        {
            if (!IsBusy && (_hasResults || _search.IsSearching)) Invalidate();
            NotifyScopeChanged();
            return;
        }
        if (args.PropertyName == nameof(SearchViewModel.FilesVisible) && _hasResults && !IsBusy)
        {
            // A delayed refinement may hide rows just after Replace opened.
            var visible = _search.VisibleResultFiles().Select(file => file.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (visible.Count != Items.Count + _skippedItems.Count || Items.Concat(_skippedItems).Any(row => !visible.Contains(row.Path)))
                Invalidate();
            return;
        }
        if (args.PropertyName == nameof(SearchViewModel.SelectedLocationScope))
        {
            InvalidateScope();
            return;
        }
        if (args.PropertyName == nameof(SearchViewModel.IsSearching))
        {
            ToggleCommand.NotifyCanExecuteChanged();
            FindCommand.NotifyCanExecuteChanged();
            PreviewCommand.NotifyCanExecuteChanged();
            ApplyCommand.NotifyCanExecuteChanged();
            UndoCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanStartExternalOperation));
        }
        if (args.PropertyName is nameof(SearchViewModel.SearchPath) or nameof(SearchViewModel.FileNamePattern) or nameof(SearchViewModel.ExcludeFileNamePattern) or
            nameof(SearchViewModel.IncludeSubfolders) or nameof(SearchViewModel.EnableDocumentExtraction) or nameof(SearchViewModel.SkipUnknownFileTypes) or
            nameof(SearchViewModel.AdditionalPlainTextExtensions) or nameof(SearchViewModel.MinSizeKB) or nameof(SearchViewModel.MaxSizeKB) or
            nameof(SearchViewModel.ModifiedAfterEnabled) or nameof(SearchViewModel.ModifiedBeforeEnabled) or nameof(SearchViewModel.ModifiedAfter) or nameof(SearchViewModel.ModifiedBefore))
        { InvalidateScope(); }
    }

    private void NotifyScopeChanged()
    {
        PreviewCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasPartialResults));
        OnPropertyChanged(nameof(PartialWarning));
        OnPropertyChanged(nameof(ScopeText));
        OnPropertyChanged(nameof(ScopeDetails));
    }

    private void InvalidateScope()
    {
        if (_opening || IsBusy) return;
        NotifyScopeChanged();
        Invalidate();
    }

    private void NotifyPreviewState()
    {
        FindCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ReviewHeading));
        OnPropertyChanged(nameof(CanChooseItems));
        OnPropertyChanged(nameof(NoMatches));
        OnPropertyChanged(nameof(HasPartialResults));
        OnPropertyChanged(nameof(AllChecked));
    }

    private void ClearRows()
    {
        CancelComparison();
        _hasResults = false;
        foreach (var item in Items) item.PropertyChanged -= ItemChanged;
        Items = [];
        _skippedItems = [];
        _reviewed.Clear();
        _selectedChange = null;
        ShowList(false);
    }

    private void Invalidate()
    {
        ClearRows();
        Summary = !_search.IsFolderLocationScope ? FolderScopeRequired
            : MatchesSearch ? "Choose Preview changes" : PreviewPrompt;
        PreviewCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CheckedCount));
        OnPropertyChanged(nameof(CheckedChangesText));
    }

    private void ResetComparisons()
    {
        if (!_hasResults || _reviewed.Count == 0 && _comparison is null) return;
        CancelComparison();
        _changingAll = true;
        try { foreach (var row in _reviewed) row.SetComparison(null); }
        finally { _changingAll = false; }
        _reviewed.Clear();
        if (SelectedItem is not null && !ShowingSkipped) Summary = "Choose Preview changes to update the comparison";
        UpdateSelection();
    }

    private ReplacementRequest CreateRequest(IReadOnlyList<string> paths) =>
        new([_search.SearchPath], _search.BuildReplacementWalkerOptions(Target), FindText, ReplaceWith, Target,
            UseRegex, MatchCase, NameTarget, IncludeExtensions, IncludeFormulas, _settings.Current.IndexedLocations.Select(location => location.Root).ToArray(),
            _search.AdditionalPlainTextExtensions.Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(extension => extension.StartsWith('.') ? extension : "." + extension).ToHashSet(StringComparer.OrdinalIgnoreCase),
            SourcePaths: paths)
        { RecheckSourceMetadata = true };

    private bool CanPreview() => CanEdit && MatchesSearch;

    [RelayCommand(CanExecute = nameof(CanPreview))]
    private Task PreviewAsync()
    {
        if (!CanPreview()) return Task.CompletedTask;
        IsShowingMatches = false;
        if (!_hasResults) LoadVisibleResults();
        else if (SelectedItem is { Source: not null } row && !ShowingSkipped)
        {
            // Explicitly recheck only this row, preserving all checkboxes.
            CancelComparison();
            ComparisonTask = CompareAsync(row);
        }
        else if (Items.Count > 0 && !ShowingSkipped)
            Summary = "Select an item to preview its changes";
        return ComparisonTask;
    }

    private string ResultCountText => Items.Count switch
    {
        0 => "Nothing to replace",
        1 => "1 search result",
        _ => $"{Items.Count:N0} search results"
    };

    private void LoadVisibleResults()
    {
        ClearRows();
        var request = CreateRequest([]);
        var rows = new List<ReplacementItemViewModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in _search.VisibleResultFiles())
        {
            if (!seen.Add(file.FullPath)) continue;
            string? reason = file.IsStoreMessage ? "Mail store messages cannot be replaced."
                : IsContents && (file.IsDirectory || !ReplacementService.SupportsContent(file.FullPath, request)) ? ReplacementService.UnsupportedContent
                : IsNames && (file.IsDirectory && NameTarget == ReplacementNameTarget.Files ||
                              !file.IsDirectory && NameTarget == ReplacementNameTarget.Folders) ? "Outside the selected rename target."
                : null;
            var row = new ReplacementItemViewModel(file, reason);
            if (reason is not null) _skippedItems.Add(row);
            else
            {
                row.PropertyChanged += ItemChanged;
                rows.Add(row);
            }
        }
        Items = rows;
        _hasResults = true;
        Summary = ResultCountText;
        ShowList(rows.Count == 0 && _skippedItems.Count > 0);
        UpdateSelection();
        _status.Text = HasPartialResults ? PartialWarning : Items.Count == 0 ? ReviewHeading :
            "Select an item to compare. Apply checked replaces all matches in each checked item.";
    }

    partial void OnSelectedItemChanging(ReplacementItemViewModel? value)
    {
        CancelComparison();
    }

    partial void OnSelectedItemChanged(ReplacementItemViewModel? value)
    {
        if (_hasResults && !ShowingSkipped && value is { IsPending: true } && !IsBusy)
            ComparisonTask = CompareAsync(value);
    }

    private void CancelComparison()
    {
        var pending = _comparison;
        if (pending is null) return;
        _comparison = null;
        ComparisonTask = Task.CompletedTask;
        pending.Cancel();
        if (SelectedItem is { Source: { } source } row) row.Status = row.IsPending ? source.MatchCountText : row.Item.SkipReason ?? "Ready";
        ApplyCommand.NotifyCanExecuteChanged();
    }

    private async Task CompareAsync(ReplacementItemViewModel row)
    {
        using var cancellation = new CancellationTokenSource();
        _comparison = cancellation;
        Summary = ResultCountText;
        ApplyCommand.NotifyCanExecuteChanged();
        row.Status = "Loading comparison…";
        try
        {
            var plan = await _service.PreviewAsync(CreateRequest([row.Path]), cancellation.Token);
            if (_comparison != cancellation) return;
            var item = plan.Items.SingleOrDefault();
            if (item is not null && (!string.Equals(item.Path, row.Path, StringComparison.OrdinalIgnoreCase) ||
                item.IsDirectory != row.Source!.IsDirectory))
                throw new IOException("The item has changed. Run Search again.");
            row.SetComparison(item ?? new("", row.Path, row.Source!.IsDirectory, "", "", 0, [], SkipReason: "No matching changes."));
            _reviewed.Add(row);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (_comparison != cancellation) return;
            row.SetComparison(new("", row.Path, row.Source!.IsDirectory, "", "", 0, [], SkipReason: "Comparison failed. " + exception.Message));
            _reviewed.Add(row);
        }
        finally
        {
            if (_comparison == cancellation)
            {
                _comparison = null;
                UpdateSelection();
            }
        }
    }

    private void ItemChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_changingAll && args.PropertyName == nameof(ReplacementItemViewModel.IsChecked)) UpdateSelection();
    }
    private void UpdateSelection()
    {
        foreach (var row in _reviewed)
        {
            var path = row.Item.NewPath;
            if (path is null) continue;
            foreach (var parent in _reviewed.Where(item => item.IsChecked && item.CanApply && item.Item.IsDirectory && item.Item.NewPath is not null && item != row).OrderByDescending(item => item.Path.Length))
                path = Remap(path, parent.Path, parent.Item.NewPath!, true);
            row.Destination = path;
        }
        OnPropertyChanged(nameof(AllChecked));
        OnPropertyChanged(nameof(CheckedCount));
        OnPropertyChanged(nameof(CheckedChangesText));
        ApplyCommand.NotifyCanExecuteChanged();
    }
    private bool CanApply() => CanChooseItems && MatchesSearch && _comparison is null && Items.Any(item => item.IsChecked && item.CanApply);
    [RelayCommand(CanExecute = nameof(CanApply))]
    private Task ApplyAsync() => RunBatchAsync(false);
    private bool CanRunUndo() => CanEdit && !_search.IsSearching && CanUndo;
    [RelayCommand(CanExecute = nameof(CanRunUndo))]
    private Task UndoAsync() => RunBatchAsync(true);

    private async Task RunBatchAsync(bool undo)
    {
        if (!undo && !CanApply())
        {
            if (!_search.IsFolderLocationScope) _status.Text = Summary = FolderScopeRequired;
            return;
        }
        if (!undo && HasPartialResults && !_confirmPartial($"{PartialWarning}\n\nApply changes to {CheckedCount:N0} checked {(CheckedCount == 1 ? "item" : "items")}?"))
            return;

        CancelComparison();
        IsBusy = true;
        _cancellation?.Dispose();
        _cancellation = new();
        Summary = undo ? "Undoing the last batch…" : "Applying checked changes…";
        try
        {
            ReplacementBatchResult result;
            if (undo) result = await _service.UndoAsync(_cancellation.Token);
            else
            {
                var sources = Items.Where(row => row.IsChecked && row.CanApply)
                    .Select(row => new ReplacementSource(row.Path, row.Source!.IsDirectory, row.IsPending ? null : row.Item,
                        row.Source.SizeBytes, row.Source.ModifiedUtc)).ToArray();
                result = await _service.ApplySearchResultsAsync(CreateRequest(sources.Select(source => source.Path).ToArray()),
                    sources, _cancellation.Token);
            }
            _hasResults = false;
            // Unchecked items and items left over after cancellation have no outcome.
            if (!undo)
                foreach (var row in Items.Where(item => item.CanApply))
                    row.Status = "Not applied";
            UpdateSavedPaths(result);
            Summary = $"{(undo ? "Undo" : "Apply")}: {result.SucceededCount:N0} succeeded · {result.Outcomes.Count - result.SucceededCount:N0} skipped or failed{(result.Cancelled ? " · cancelled" : "")}";
            if (undo) InvalidateRowsAfterUndo(result);
            // The normal index watcher handles file notifications. Do not request
            // a root refresh or rerun the search for an interactive edit.
            _search.DiscardReplacedResults(result);
        }
        catch (OperationCanceledException) { Summary = "Operation cancelled."; }
        catch (Exception exception) { Summary = "Operation failed: " + exception.Message + ". Recovery data is retained."; }
        finally { IsBusy = false; _status.Text = Summary; await RefreshUndoAvailabilityAsync(); }
    }

    internal async Task HandleExternalBatchAsync(ReplacementBatchResult result)
    {
        Invalidate();
        UpdateSavedPaths(result);
        try { await RefreshIndexesAsync(result); }
        catch (Exception exception) { _status.Text = "Changes completed; index refresh failed: " + exception.Message; }
        try { await _search.RefreshAfterReplacementAsync(); }
        catch (Exception exception) { _status.Text = "Changes completed; results refresh failed: " + exception.Message; }
        await RefreshUndoAvailabilityAsync();
    }

    private void UpdateSavedPaths(ReplacementBatchResult result)
    {
        var rows = Items.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var outcome in result.Outcomes)
        {
            if (rows.TryGetValue(outcome.Path, out var row)) row.Status = outcome.Message;
            if (outcome.Succeeded && outcome.NewPath is not null)
            {
                _history.RemapReplacementPaths(outcome.Path, outcome.NewPath, outcome.IsDirectory);
                _search.RemapReplacementPaths(outcome.Path, outcome.NewPath, outcome.IsDirectory);
                _settings.Update(settings =>
                {
                    settings.QuickSearchPinnedPaths = settings.QuickSearchPinnedPaths.Select(path => Remap(path, outcome.Path, outcome.NewPath, outcome.IsDirectory)).ToList();
                    settings.QuickSearchFolderPath = Remap(settings.QuickSearchFolderPath, outcome.Path, outcome.NewPath, outcome.IsDirectory);
                });
            }
        }
    }

    private void InvalidateRowsAfterUndo(ReplacementBatchResult result)
    {
        ClearRows();
        Items = result.Outcomes.Select(outcome => new ReplacementItemViewModel(new(Guid.NewGuid().ToString("N"), outcome.Path,
            outcome.IsDirectory, "", "", 0, [new("Undo", outcome.Path, outcome.NewPath ?? outcome.Message)],
            outcome.NewPath, outcome.Message))).ToArray();
        OnPropertyChanged(nameof(DisplayedItems));
        SelectedItem = Items.Count == 0 ? null : Items[0];
    }

    private async Task RefreshIndexesAsync(ReplacementBatchResult result)
    {
        foreach (var location in _settings.Current.IndexedLocations)
        {
            if (!result.Outcomes.Any(outcome => outcome.Succeeded && (Within(outcome.Path, location.Root) || outcome.NewPath is not null && Within(outcome.NewPath, location.Root)))) continue;
            var options = _search.BuildIndexWalkerOptions(location);
            var indexed = new IndexedLocation(location.Root, options, location.WatchEnabled);
            if (_background is null || !await _background.QueueRootRefreshAsync(indexed, IndexQueuePriority.High, CancellationToken.None))
                if (_indexing is not null) await _indexing.EnqueueRootRefreshAsync(location.Root, options, IndexQueuePriority.High, CancellationToken.None);
        }
    }

    private async Task RefreshUndoAvailabilityAsync()
    {
        try { var available = await _service.CanUndoAsync(CancellationToken.None); if (!_disposed) CanUndo = available; }
        catch (Exception exception) { if (!_disposed) _status.Text = "Could not read replacement recovery data: " + exception.Message; }
    }

    [RelayCommand(CanExecute = nameof(IsBusy))] private void Cancel() { _cancellation?.Cancel(); if (_search.CancelCommand.CanExecute(null)) _search.CancelCommand.Execute(null); }
    [RelayCommand(CanExecute = nameof(CanEdit))] private void ClearFind() => FindText = "";
    internal static bool Within(string path, string root) => !string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(root) &&
        (path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    internal static string Remap(string path, string oldPath, string newPath, bool directory) =>
        path.Equals(oldPath, StringComparison.OrdinalIgnoreCase) ? newPath : directory && Within(path, oldPath) ? newPath.TrimEnd('\\', '/') + path[oldPath.TrimEnd('\\', '/').Length..] : path;
    public void Dispose() { if (_disposed) return; _disposed = true; CancelComparison(); _search.PropertyChanged -= SearchChanged; _cancellation?.Cancel(); _cancellation?.Dispose(); }
}
