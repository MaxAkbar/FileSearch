using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileSearch.Core;
using FileSearch.Core.Engine;
using FileSearch.Core.Indexing;
using FileSearch.Gui.Services;
using FileSearch.Gui.Settings;

namespace FileSearch.Gui.ViewModels;

/// <summary>
/// Indexed-location management and background-indexing status. Owns the
/// IndexedLocations slice of the persisted settings. Depends on
/// <see cref="SearchViewModel"/> (one direction only) for the current folder
/// and the search-derived indexing options.
/// </summary>
public sealed partial class IndexViewModel : ObservableObject, IDisposable
{
    private const string DefaultNewIndexExcludedExtensions = ".dll; .exe";

    private readonly IFileIndex _fileIndex;
    private readonly IIndexingService _indexingService;
    private readonly ISettingsService _settingsService;
    private readonly ApplicationSettingsViewModel _applicationSettings;
    private readonly IFileLauncher _fileLauncher;
    private readonly IFileSavePicker? _fileSavePicker;
    private readonly IUiDispatcher _dispatcher;
    private readonly SearchViewModel _search;
    private readonly QuickSearchViewModel? _quickSearch;
    private bool HasActiveSearch => _search.IsSearching || _quickSearch?.IsSearching == true;
    private readonly StatusBarViewModel _status;
    private readonly IBackgroundIndexerProcessService? _backgroundIndexer;
    private readonly IIndexHealthService _indexHealthService;
    private readonly ISemanticIndexStatusService? _semanticIndexStatusService;

    private string? _pendingStatsRoot;
    private bool _isIndexingOperationActive;
    private bool _disposed;
    private bool _startingIndexing;
    private Task _localStartup = Task.CompletedTask;
    private bool _refreshDatabaseAfterSearch;
    private bool _refreshHealthAfterSearch;
    private int _databaseReads;
    private bool _resumeIndexingAfterCompaction;
    private readonly CancellationTokenSource _indexingLifetime = new();
    private CancellationTokenSource? _workerStatusCts;
    private bool _usingBackgroundIndexer;
    private IndexingStatus _lastIndexingStatus;
    private DateTime _lastHealthRefreshUtc = DateTime.MinValue;
    private bool _isHealthRefreshRunning;

    public IndexViewModel(
        IFileIndex fileIndex,
        IIndexingService indexingService,
        ISettingsService settingsService,
        ApplicationSettingsViewModel applicationSettings,
        IFileLauncher fileLauncher,
        IUiDispatcher dispatcher,
        SearchViewModel search,
        StatusBarViewModel status,
        IBackgroundIndexerProcessService? backgroundIndexer = null,
        IFileSavePicker? fileSavePicker = null,
        IIndexHealthService? indexHealthService = null,
        ISemanticIndexStatusService? semanticIndexStatusService = null,
        QuickSearchViewModel? quickSearch = null)
    {
        _fileIndex = fileIndex;
        _indexingService = indexingService;
        _settingsService = settingsService;
        _applicationSettings = applicationSettings;
        _fileLauncher = fileLauncher;
        _fileSavePicker = fileSavePicker;
        _dispatcher = dispatcher;
        _search = search;
        _quickSearch = quickSearch;
        _status = status;
        _backgroundIndexer = backgroundIndexer;
        _indexHealthService = indexHealthService ?? new IndexHealthService(fileIndex);
        _semanticIndexStatusService = semanticIndexStatusService;
        _lastIndexingStatus = _indexingService.CurrentStatus;
        _indexingService.SetResourceProfile(_applicationSettings.IndexerResourceProfile);
        _indexingService.SetRuntimeOptions(BuildRuntimeOptions());
        _newIndexRecursive = _search.IncludeSubfolders;
        _newIndexEnableDocumentExtraction = _search.EnableDocumentExtraction;
        _newIndexEnableImageOcr = _search.EnableImageOcr;
        _newIndexSkipUnknownFileTypes = _search.SkipUnknownFileTypes;
        IndexedLocationList = new PagedSidebarList<IndexedLocationSettings>(
            IndexedLocations,
            MatchesIndexedLocation,
            "indexed locations",
            _applicationSettings.SidebarPageSize);

        foreach (var list in LoadFilterLists(_settingsService.Current.IndexInclusionLists))
            IndexInclusionLists.Add(list);

        foreach (var list in LoadFilterLists(_settingsService.Current.IndexExclusionLists))
            IndexExclusionLists.Add(list);

        foreach (var location in LoadIndexedLocations(_settingsService.Current))
            IndexedLocations.Add(location);

        IndexedLocations.CollectionChanged += (_, _) => NotifyIndexCommandStateChanged();
        _applicationSettings.PropertyChanged += OnApplicationSettingsPropertyChanged;
        _search.PropertyChanged += OnSearchPropertyChanged;
        if (_quickSearch is not null) _quickSearch.PropertyChanged += OnSearchPropertyChanged;
        _indexingService.StatusChanged += OnIndexingStatusChanged;
    }

    public ObservableCollection<IndexedLocationSettings> IndexedLocations { get; } = new();

    public PagedSidebarList<IndexedLocationSettings> IndexedLocationList { get; }

    public ObservableCollection<IndexRootHealthInfo> IndexHealthRows { get; } = new();

    public ObservableCollection<IndexValidationDriftInfo> SelectedIndexValidationDrift { get; } = new();

    [ObservableProperty] private bool _isIndexing;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCurrentFolderToIndexCommand), nameof(BuildOrRefreshIndexCommand),
        nameof(RebuildSelectedIndexCommand), nameof(RebuildSelectedHealthRootCommand),
        nameof(RebuildSelectedSemanticIndexCommand), nameof(ValidateSelectedIndexCommand),
        nameof(ClearIndexForCurrentFolderCommand), nameof(RemoveSelectedIndexCommand),
        nameof(PauseBackgroundIndexingCommand), nameof(ResumeBackgroundIndexingCommand),
        nameof(CompactIndexDatabaseCommand))]
    private bool _waitingForIndexerShutdown;
    [ObservableProperty] private bool _isIndexingPaused;
    [ObservableProperty] private int _indexQueueLength;
    [ObservableProperty] private string _activeIndexingRoot = string.Empty;
    [ObservableProperty] private IndexedLocationSettings? _selectedIndexedLocation;
    [ObservableProperty] private IndexRootHealthInfo? _selectedIndexHealthRoot;
    [ObservableProperty] private bool _isValidatingSelectedIndex;
    [ObservableProperty] private string _selectedIndexValidationProgressText = string.Empty;
    [ObservableProperty] private string _selectedIndexValidationDriftSummaryText = "No validation drift details";
    [ObservableProperty] private bool _indexDatabaseExists;
    [ObservableProperty] private bool _indexDatabaseIsCompatible;
    [ObservableProperty] private bool _isCompactingIndexDatabase;
    [ObservableProperty] private bool _isIndexDatabaseCompactionQueued;
    [ObservableProperty] private string _indexDatabasePath = string.Empty;
    [ObservableProperty] private string _indexDatabaseStatusText = "Database info unavailable";
    [ObservableProperty] private string _indexDatabaseSizeText = "No database file yet";
    [ObservableProperty] private string _indexDatabaseContentText = "No indexed content";
    [ObservableProperty] private string _indexDatabaseQueueText = "No pending index changes";
    [ObservableProperty] private string _indexDatabaseVolumeHealthText = "No volume checkpoints";
    [ObservableProperty] private string _indexDatabaseDiagnosticsText = "No extraction diagnostics";
    [ObservableProperty] private string _indexDatabaseLastIndexedText = "Never indexed";
    [ObservableProperty] private string _indexHealthSummaryText = "Health unavailable";
    [ObservableProperty] private string _selectedSemanticIndexStatusText = "Select an indexed location to view Smart Search status";
    [ObservableProperty] private bool _isRefreshingSemanticIndexStatus;
    [ObservableProperty] private bool _isRebuildingSemanticIndex;
    [ObservableProperty] private long _indexDatabaseFailedFileCount;
    [ObservableProperty] private bool _newIndexRecursive = true;
    [ObservableProperty] private bool _newIndexIncludeHidden;
    [ObservableProperty] private bool _newIndexEnableDocumentExtraction = true;
    [ObservableProperty] private bool _newIndexEnableImageOcr;
    [ObservableProperty] private bool _newIndexSkipUnknownFileTypes;
    [ObservableProperty] private IndexFilterListSettings? _selectedIndexInclusionList;
    [ObservableProperty] private string _newIndexInclusionListName = string.Empty;
    [ObservableProperty] private string _newIndexIncludedExtensions = string.Empty;
    [ObservableProperty] private string _newIndexIncludedFolders = string.Empty;
    [ObservableProperty] private IndexFilterListSettings? _selectedIndexExclusionList;
    [ObservableProperty] private string _newIndexExclusionListName = string.Empty;
    [ObservableProperty] private string _newIndexExcludedExtensions = DefaultNewIndexExcludedExtensions;
    [ObservableProperty] private string _newIndexExcludedFolders = string.Empty;

    public ObservableCollection<IndexFilterListSettings> IndexInclusionLists { get; } = new();

    public ObservableCollection<IndexFilterListSettings> IndexExclusionLists { get; } = new();

    public string IndexActivityText =>
        IsIndexingPaused
            ? "Indexing paused"
            : !string.IsNullOrWhiteSpace(ActiveIndexingRoot)
                ? $"Indexing {GetDisplayName(ActiveIndexingRoot)}"
            : IndexQueueLength > 0
                ? $"Indexing {IndexQueueLength:n0} queued"
                : "Index ready";

    public bool IsCurrentFolderIndexed => GetIndexedLocation(_search.SearchPath) is not null;

    public string CurrentFolderIndexActionText =>
        IsCurrentFolderIndexed ? "Current folder already indexed" : "Add current folder with options";

    /// <summary>Empty-state action in the sidebar's Indexed locations card.</summary>
    public string AddCurrentFolderToIndexText =>
        string.IsNullOrWhiteSpace(_search.SearchPath)
            ? "Add a folder to the index"
            : $"Add {_search.SearchPath.Trim()} to index";

    /// <summary>Status-bar readout for the search folder ("C:	emp is not indexed").</summary>
    public string CurrentFolderIndexStatusText =>
        string.IsNullOrWhiteSpace(_search.SearchPath)
            ? "No folder selected"
            : IsCurrentFolderIndexed
                ? $"Registered for indexing: {_search.SearchPath.Trim()}"
                : $"No indexed location for {_search.SearchPath.Trim()}";

    public string IndexedLocationCountText =>
        IndexedLocations.Count == 1
            ? "1 indexed location"
            : $"{IndexedLocations.Count:n0} indexed locations";

    public string CompactIndexDatabaseActionText =>
        IsIndexDatabaseCompactionQueued
            ? "Compact queued"
            : IsIndexing || HasActiveSearch
                ? "Compact when idle"
                : "Compact database";

    public string RebuildSemanticIndexActionText =>
        IsRebuildingSemanticIndex ? "Smart Search queued" : "Rebuild Smart Search";

    // ----- commands -----

    [RelayCommand(CanExecute = nameof(CanBuildOrRefreshIndex))]
    private async Task BuildOrRefreshIndexAsync()
    {
        await AddCurrentFolderToIndexAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanAddCurrentFolderToIndex))]
    private async Task AddCurrentFolderToIndexAsync()
    {
        if (string.IsNullOrWhiteSpace(_search.SearchPath) || !Directory.Exists(_search.SearchPath))
        {
            _status.Text = "Choose an existing folder before adding an index.";
            return;
        }

        if (IsCurrentFolderIndexed)
        {
            _status.Text = "Current folder is already indexed.";
            return;
        }

        await AddFolderToIndexAsync(_search.SearchPath).ConfigureAwait(true);
    }

    public async Task AddFolderToIndexAsync(string folder)
    {
        if (WaitingForIndexerShutdown)
        {
            _status.Text = "Can't add folders until the background indexer stops.";
            return;
        }

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            _status.Text = "Choose an existing folder before adding an index.";
            return;
        }

        if (GetIndexedLocation(folder) is { } existing)
        {
            SelectedIndexedLocation = existing;
            _status.Text = "Selected folder is already indexed.";
            return;
        }

        var location = CreateIndexedLocationSettings(folder);
        AddOrReplaceIndexedLocation(location);
        SelectedIndexedLocation = location;

        if (!await AddOrUpdateIndexLocationAsync(location).ConfigureAwait(true))
        {
            RemoveIndexedLocation(location.Root);
            _status.Text = "Couldn't queue the index update.";
            return;
        }

        _search.UseIndex = true;
        SaveLocations();
        _status.Text = "Index updating in background.";
    }

    private bool CanAddCurrentFolderToIndex() =>
        !WaitingForIndexerShutdown &&
        !string.IsNullOrWhiteSpace(_search.SearchPath) && Directory.Exists(_search.SearchPath) && !IsCurrentFolderIndexed;

    private bool CanBuildOrRefreshIndex() => CanAddCurrentFolderToIndex();

    [RelayCommand(CanExecute = nameof(CanSaveNewIndexInclusionList))]
    private void SaveNewIndexInclusionList()
    {
        var list = new IndexFilterListSettings
        {
            Name = NewIndexInclusionListName.Trim(),
            Extensions = NormalizeExtensionList(NewIndexIncludedExtensions),
            Folders = NormalizeFolderList(NewIndexIncludedFolders),
        };

        AddOrReplaceFilterList(IndexInclusionLists, list);
        SelectedIndexInclusionList = list;
        SaveFilterLists();
        _status.Text = $"Saved include list: {list.Name}.";
    }

    private bool CanSaveNewIndexInclusionList() =>
        !string.IsNullOrWhiteSpace(NewIndexInclusionListName) &&
        (!string.IsNullOrWhiteSpace(NewIndexIncludedExtensions) ||
         !string.IsNullOrWhiteSpace(NewIndexIncludedFolders));

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedIndexInclusionList))]
    private void RemoveSelectedIndexInclusionList()
    {
        var selected = SelectedIndexInclusionList;
        if (selected is null)
            return;

        IndexInclusionLists.Remove(selected);
        SelectedIndexInclusionList = IndexInclusionLists.FirstOrDefault();
        SaveFilterLists();
        _status.Text = "Include list removed.";
    }

    private bool CanRemoveSelectedIndexInclusionList() => SelectedIndexInclusionList is not null;

    [RelayCommand(CanExecute = nameof(CanSaveNewIndexExclusionList))]
    private void SaveNewIndexExclusionList()
    {
        var list = new IndexFilterListSettings
        {
            Name = NewIndexExclusionListName.Trim(),
            Extensions = NormalizeExtensionList(NewIndexExcludedExtensions),
            Folders = NormalizeFolderList(NewIndexExcludedFolders),
        };

        AddOrReplaceFilterList(IndexExclusionLists, list);
        SelectedIndexExclusionList = list;
        SaveFilterLists();
        _status.Text = $"Saved exclude list: {list.Name}.";
    }

    private bool CanSaveNewIndexExclusionList() =>
        !string.IsNullOrWhiteSpace(NewIndexExclusionListName) &&
        (!string.IsNullOrWhiteSpace(NewIndexExcludedExtensions) ||
         !string.IsNullOrWhiteSpace(NewIndexExcludedFolders));

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedIndexExclusionList))]
    private void RemoveSelectedIndexExclusionList()
    {
        var selected = SelectedIndexExclusionList;
        if (selected is null)
            return;

        IndexExclusionLists.Remove(selected);
        SelectedIndexExclusionList = IndexExclusionLists.FirstOrDefault();
        SaveFilterLists();
        _status.Text = "Exclude list removed.";
    }

    private bool CanRemoveSelectedIndexExclusionList() => SelectedIndexExclusionList is not null;

    [RelayCommand(CanExecute = nameof(CanRebuildSelectedIndex))]
    private async Task RebuildSelectedIndexAsync()
    {
        var location = SelectedIndexedLocation;
        if (location is null)
            return;

        await QueueSelectedRebuildAsync(location).ConfigureAwait(true);
    }

    private async Task QueueSelectedRebuildAsync(IndexedLocationSettings location)
    {
        if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
        {
            if (!await _backgroundIndexer.RefreshRootAsync(ToIndexedLocation(location), CancellationToken.None).ConfigureAwait(true))
            {
                _status.Text = "Couldn't queue the index rebuild.";
                return;
            }
        }
        else
        {
            await _indexingService.EnqueueRootRebuildAsync(
                location.Root,
                ToIndexedLocation(location).WalkerOptions,
                IndexQueuePriority.High,
                CancellationToken.None).ConfigureAwait(true);
        }

        _status.Text = "Index rebuild queued.";
    }

    private bool CanRebuildSelectedIndex() => !WaitingForIndexerShutdown && SelectedIndexedLocation is not null;

    [RelayCommand(CanExecute = nameof(CanRebuildSelectedHealthRoot))]
    private async Task RebuildSelectedHealthRootAsync()
    {
        var root = SelectedIndexHealthRoot?.Root;
        if (string.IsNullOrWhiteSpace(root))
            return;

        var location = GetIndexedLocation(root);
        if (location is null)
        {
            _status.Text = "Select an indexed location before rebuilding.";
            return;
        }

        SelectedIndexedLocation = location;
        await QueueSelectedRebuildAsync(location).ConfigureAwait(true);
    }

    private bool CanRebuildSelectedHealthRoot() => !WaitingForIndexerShutdown && SelectedIndexHealthRoot is not null;

    [RelayCommand(CanExecute = nameof(CanRefreshSelectedSemanticIndexStatus))]
    private async Task RefreshSelectedSemanticIndexStatusAsync()
    {
        await RefreshSelectedSemanticIndexStatusCoreAsync(updateStatusBar: true).ConfigureAwait(true);
    }

    private bool CanRefreshSelectedSemanticIndexStatus() =>
        SelectedIndexedLocation is not null &&
        !IsRefreshingSemanticIndexStatus;

    [RelayCommand(CanExecute = nameof(CanRebuildSelectedSemanticIndex))]
    private async Task RebuildSelectedSemanticIndexAsync()
    {
        var location = SelectedIndexedLocation;
        if (location is null)
            return;

        IsRebuildingSemanticIndex = true;
        try
        {
            var indexedLocation = ToIndexedLocation(location);
            if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
            {
                if (!await _backgroundIndexer.RefreshSemanticRootAsync(indexedLocation, CancellationToken.None).ConfigureAwait(true))
                {
                    _status.Text = "Couldn't queue the Smart Search rebuild.";
                    return;
                }
            }
            else
            {
                await _indexingService.EnqueueSemanticRootRefreshAsync(
                    location.Root,
                    indexedLocation.WalkerOptions,
                    IndexQueuePriority.High,
                    CancellationToken.None).ConfigureAwait(true);
            }

            SelectedSemanticIndexStatusText = "Smart Search rebuild queued.";
            _status.Text = "Smart Search rebuild queued.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't queue Smart Search rebuild: {ex.Message}";
        }
        finally
        {
            IsRebuildingSemanticIndex = false;
        }
    }

    private bool CanRebuildSelectedSemanticIndex() =>
        !WaitingForIndexerShutdown &&
        SelectedIndexedLocation is not null &&
        !IsRebuildingSemanticIndex;

    [RelayCommand(CanExecute = nameof(CanValidateSelectedIndex))]
    private async Task ValidateSelectedIndexAsync()
    {
        var location = SelectedIndexedLocation;
        if (location is null)
            return;

        IsValidatingSelectedIndex = true;
        SelectedIndexValidationProgressText = "Starting validation...";
        _status.Text = $"Validating index for {location.DisplayName}...";

        try
        {
            IndexValidationResult? validation;
            var indexedLocation = ToIndexedLocation(location);
            if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
            {
                if (!await _backgroundIndexer.EnsureRunningAsync(CancellationToken.None).ConfigureAwait(true))
                {
                    _status.Text = "Couldn't start the background indexer for validation.";
                    return;
                }

                validation = await _backgroundIndexer.ValidateRootAsync(indexedLocation, CancellationToken.None)
                    .ConfigureAwait(true);
                if (validation is null)
                {
                    _status.Text = "Couldn't validate index with the background indexer.";
                    return;
                }
            }
            else
            {
                validation = await _fileIndex.ValidateRootAsync(
                        new IndexRequest(
                            location.Root,
                            indexedLocation.WalkerOptions,
                            ValidationProgress: progress => _dispatcher.Post(() =>
                            {
                                SelectedIndexValidationProgressText = progress.Summary;
                                _status.Text = progress.Summary;
                            })),
                        CancellationToken.None)
                    .ConfigureAwait(true);
            }

            _status.Text = validation.HasDrift
                ? $"{validation.Message} Rebuild now to refresh the index."
                : validation.Message;
            SelectedIndexValidationProgressText = validation.Message;
            await RefreshIndexDatabaseInfoAsync().ConfigureAwait(true);
            await RefreshSelectedValidationDriftAsync(location.Root).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't validate index: {ex.Message}";
        }
        finally
        {
            IsValidatingSelectedIndex = false;
        }
    }

    private bool CanValidateSelectedIndex() =>
        !WaitingForIndexerShutdown &&
        SelectedIndexedLocation is not null &&
        !IsValidatingSelectedIndex &&
        !IsIndexing;

    [RelayCommand(CanExecute = nameof(CanClearIndexForCurrentFolder))]
    private async Task ClearIndexForCurrentFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(_search.SearchPath))
            return;

        try
        {
            if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
            {
                if (!await _backgroundIndexer.RemoveLocationAsync(_search.SearchPath, CancellationToken.None).ConfigureAwait(true))
                {
                    _status.Text = "Couldn't clear index for current folder.";
                    return;
                }
            }
            else
            {
                await _fileIndex.ClearAsync(_search.SearchPath, CancellationToken.None).ConfigureAwait(true);
            }

            RemoveIndexedLocation(_search.SearchPath);
            _status.Text = "Index cleared for current folder.";
            SaveLocations();
            await RefreshIndexDatabaseInfoAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't clear index: {ex.Message}";
        }
    }

    private bool CanClearIndexForCurrentFolder() => !WaitingForIndexerShutdown && !string.IsNullOrWhiteSpace(_search.SearchPath);

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedIndex))]
    private Task RemoveSelectedIndexAsync()
    {
        var location = SelectedIndexedLocation;
        if (location is null)
            return Task.CompletedTask;

        var root = location.Root;
        IndexedLocations.Remove(location);
        SelectedIndexedLocation = IndexedLocations.FirstOrDefault();
        SaveLocations();
        _status.Text = "Indexed location removed.";
        _ = RemoveIndexStorageAsync(root);
        return Task.CompletedTask;
    }

    private bool CanRemoveSelectedIndex() => !WaitingForIndexerShutdown && SelectedIndexedLocation is not null;

    private async Task RemoveIndexStorageAsync(string root)
    {
        try
        {
            if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
            {
                if (!await _backgroundIndexer.RemoveLocationAsync(root, CancellationToken.None).ConfigureAwait(true))
                {
                    _status.Text = "Couldn't clear removed index data.";
                    return;
                }
            }
            else
            {
                await _indexingService.RemoveLocationAsync(root, CancellationToken.None).ConfigureAwait(true);
            }

            await RefreshIndexDatabaseInfoAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't clear removed index data: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanPauseBackgroundIndexing))]
    private async Task PauseBackgroundIndexing()
    {
        if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
            await _backgroundIndexer.PauseAsync(CancellationToken.None).ConfigureAwait(true);
        else
            _indexingService.Pause();

        IsIndexingPaused = true;
    }

    private bool CanPauseBackgroundIndexing() => !WaitingForIndexerShutdown && !IsIndexingPaused;

    [RelayCommand(CanExecute = nameof(CanResumeBackgroundIndexing))]
    private async Task ResumeBackgroundIndexing()
    {
        if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
            await _backgroundIndexer.ResumeAsync(CancellationToken.None).ConfigureAwait(true);
        else
            _indexingService.Resume();

        IsIndexingPaused = false;
    }

    private bool CanResumeBackgroundIndexing() => !WaitingForIndexerShutdown && IsIndexingPaused;

    [RelayCommand]
    private void OpenIndexLocation()
    {
        var path = _fileIndex.DatabasePath;
        var folder = Path.GetDirectoryName(path);
        _fileLauncher.RevealInExplorer(File.Exists(path) ? path : folder ?? path);
    }

    [RelayCommand(CanExecute = nameof(CanCompactIndexDatabase))]
    private async Task CompactIndexDatabaseAsync()
    {
        if (_isIndexingOperationActive || IndexQueueLength > 0 || HasActiveSearch)
        {
            await QueueIndexDatabaseCompactionAsync().ConfigureAwait(true);
            RunQueuedIndexDatabaseCompactionIfReady();
            return;
        }

        await RunCompactIndexDatabaseAsync().ConfigureAwait(true);
    }

    private bool CanCompactIndexDatabase() =>
        !WaitingForIndexerShutdown &&
        IndexDatabaseExists &&
        IndexDatabaseIsCompatible &&
        !IsCompactingIndexDatabase &&
        !IsIndexDatabaseCompactionQueued;

    [RelayCommand(CanExecute = nameof(CanExportIndexFailures))]
    private async Task ExportIndexFailuresAsync()
    {
        var failures = await _fileIndex.GetFailedFilesAsync(CancellationToken.None).ConfigureAwait(true);
        if (failures.Count == 0)
        {
            _status.Text = "No failed index extractions to export.";
            await RefreshIndexDatabaseInfoAsync().ConfigureAwait(true);
            return;
        }

        if (_fileSavePicker is null)
        {
            _status.Text = "No save-file picker is available.";
            return;
        }

        var path = _fileSavePicker.PickSaveFile(
            "Export failed index extractions",
            "CSV files (*.csv)|*.csv|JSON files (*.json)|*.json",
            "filesearch-index-failures.csv");
        if (string.IsNullOrWhiteSpace(path))
            return;

        var format = Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)
            ? IndexFailureExportFormat.Json
            : IndexFailureExportFormat.Csv;

        await _fileIndex.ExportFailedFilesAsync(path, format, CancellationToken.None).ConfigureAwait(true);
        _status.Text = $"Exported {failures.Count:n0} index failure report rows.";
    }

    private bool CanExportIndexFailures() => IndexDatabaseFailedFileCount > 0;

    public async Task StartBackgroundIndexingAsync()
    {
        var token = _indexingLifetime.Token;
        _startingIndexing = true;
        try
        {
            await StartIndexingAsync(token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The window closed during startup.
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't start indexing: {ex.Message}";
        }
        finally
        {
            _startingIndexing = false;
        }
    }

    private async Task StartIndexingAsync(CancellationToken cancellationToken)
    {
        if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
        {
            if (await _backgroundIndexer.EnsureRunningAsync(cancellationToken).ConfigureAwait(true))
            {
                _usingBackgroundIndexer = true;
                await _backgroundIndexer.SetResourceProfileAsync(
                    _applicationSettings.IndexerResourceProfile,
                    cancellationToken).ConfigureAwait(true);
                await _backgroundIndexer.SetRuntimeOptionsAsync(
                    BuildRuntimeOptions(),
                    cancellationToken).ConfigureAwait(true);
                await ApplyWorkerStatusAsync(cancellationToken).ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();
                StartWorkerStatusPolling();
                await RefreshIndexDatabaseInfoAsync().ConfigureAwait(true);
                return;
            }

            _status.Text = "Couldn't start the background indexer; using in-window indexing.";
        }
        else if (_backgroundIndexer is not null)
        {
            // Only local indexing depends on this handoff. Keep the window usable
            // while a previous worker finishes stopping.
            var shutdown = _backgroundIndexer.ShutdownIfRunningAsync(cancellationToken);
            WaitingForIndexerShutdown = !shutdown.IsCompletedSuccessfully;
            if (!await shutdown.ConfigureAwait(true))
            {
                WaitingForIndexerShutdown = true;
                _status.Text = "Couldn't confirm the background indexer stopped. Exit and restart FileSearch to retry local indexing.";
                return;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        WaitingForIndexerShutdown = false;
        _usingBackgroundIndexer = false;
        // Snapshot the bound settings here. Watcher setup and pending-change
        // reads can do synchronous work before StartAsync yields.
        var locations = IndexedLocations.Select(ToIndexedLocation).ToArray();
        _localStartup = Task.Run(() => _indexingService.StartAsync(locations, cancellationToken), cancellationToken);
        await _localStartup.ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        await RefreshIndexDatabaseInfoAsync().ConfigureAwait(true);
    }

    public async Task StopBackgroundIndexingAsync()
    {
        await _indexingLifetime.CancelAsync().ConfigureAwait(false);
        _workerStatusCts?.Cancel();
        _workerStatusCts?.Dispose();
        _workerStatusCts = null;

        if (_usingBackgroundIndexer)
            return;

        // Startup reports its own errors. Wait for watcher setup to finish
        // before stopping it, without using the dispatcher blocked by OnExit.
        await _localStartup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _indexingService.StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _indexingLifetime.Cancel();
        _indexingLifetime.Dispose();
        _workerStatusCts?.Cancel();
        _workerStatusCts?.Dispose();
        _indexingService.StatusChanged -= OnIndexingStatusChanged;
        _search.PropertyChanged -= OnSearchPropertyChanged;
        if (_quickSearch is not null) _quickSearch.PropertyChanged -= OnSearchPropertyChanged;
        _applicationSettings.PropertyChanged -= OnApplicationSettingsPropertyChanged;
    }

    /// <summary>Persists this view model's slice of the settings.</summary>
    public void SaveLocations()
    {
        _settingsService.Update(settings =>
        {
            settings.IndexedLocations = IndexedLocations
                .Where(location => !string.IsNullOrWhiteSpace(location.Root))
                .Select(location => new IndexedLocationSettings
                {
                    Root = IndexPath.NormalizeRoot(location.Root),
                    Recursive = location.Recursive,
                    IncludeHidden = location.IncludeHidden,
                    EnableDocumentExtraction = location.EnableDocumentExtraction,
                    EnableImageOcr = location.EnableImageOcr,
                    SkipUnknownFileTypes = location.SkipUnknownFileTypes,
                    IncludedExtensions = NormalizeExtensionList(location.IncludedExtensions),
                    IncludedFolders = NormalizeFolderList(location.IncludedFolders),
                    ExcludedExtensions = NormalizeExtensionList(location.ExcludedExtensions),
                    ExcludedFolders = NormalizeFolderList(location.ExcludedFolders),
                    WatchEnabled = location.WatchEnabled,
                    LastIndexedUtcTicks = location.LastIndexedUtcTicks,
                    FileCount = location.FileCount,
                    LineCount = location.LineCount,
                })
                .ToList();
            settings.LastIndexedRoot = string.Empty;
        });
    }

    private void SaveFilterLists()
    {
        _settingsService.Update(settings =>
        {
            settings.IndexInclusionLists = IndexInclusionLists.Select(NormalizeFilterList).ToList();
            settings.IndexExclusionLists = IndexExclusionLists.Select(NormalizeFilterList).ToList();
        });
    }

    // ----- helpers -----

    private void OnSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SearchViewModel.SearchPath))
            NotifyIndexCommandStateChanged();

        // Both search windows raise IsSearching. Resume deferred maintenance
        // only once the last foreground search has finished.
        if (e.PropertyName == nameof(SearchViewModel.IsSearching))
        {
            OnPropertyChanged(nameof(CompactIndexDatabaseActionText));
            RunQueuedIndexDatabaseCompactionIfReady();
            if (!HasActiveSearch)
            {
                if (_refreshDatabaseAfterSearch)
                    _ = RefreshIndexDatabaseInfoAsync();
                else if (_refreshHealthAfterSearch)
                    _ = RefreshIndexHealthAsync(force: true);
            }
        }
    }

    private void OnApplicationSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ApplicationSettingsViewModel.SidebarPageSize))
        {
            IndexedLocationList.PageSize = _applicationSettings.SidebarPageSize;
        }
        else if (e.PropertyName == nameof(ApplicationSettingsViewModel.IndexerResourceProfile))
        {
            if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
            {
                _ = _backgroundIndexer.SetResourceProfileAsync(
                    _applicationSettings.IndexerResourceProfile,
                    CancellationToken.None);
            }
            else
            {
                _indexingService.SetResourceProfile(_applicationSettings.IndexerResourceProfile);
            }
        }
        else if (e.PropertyName is
                 nameof(ApplicationSettingsViewModel.PauseIndexingOnBattery) or
                 nameof(ApplicationSettingsViewModel.IndexOnlyWhenIdle) or
                 nameof(ApplicationSettingsViewModel.IndexerCpuLimitPercent) or
                 nameof(ApplicationSettingsViewModel.IndexerDiskPauseMilliseconds))
        {
            _ = ApplyRuntimeOptionsAsync();
        }
        else if (e.PropertyName is
                 nameof(ApplicationSettingsViewModel.SemanticModelPack) or
                 nameof(ApplicationSettingsViewModel.SemanticModelPacksDirectory))
        {
            _ = RefreshSelectedSemanticIndexStatusCoreAsync(updateStatusBar: false);
        }
    }

    private bool UseBackgroundIndexerMode =>
        _backgroundIndexer is not null &&
        _applicationSettings.StartBackgroundIndexerAtSignIn;

    private bool UseActiveBackgroundIndexer =>
        _usingBackgroundIndexer && _backgroundIndexer is not null;

    private IndexerRuntimeOptions BuildRuntimeOptions() =>
        new(
            _applicationSettings.PauseIndexingOnBattery,
            _applicationSettings.IndexOnlyWhenIdle,
            _applicationSettings.IndexerCpuLimitPercent,
            _applicationSettings.IndexerDiskPauseMilliseconds);

    private async Task ApplyRuntimeOptionsAsync()
    {
        var options = BuildRuntimeOptions();
        if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
        {
            await _backgroundIndexer.SetRuntimeOptionsAsync(options, CancellationToken.None).ConfigureAwait(true);
            return;
        }

        _indexingService.SetRuntimeOptions(options);
    }

    private async Task<bool> AddOrUpdateIndexLocationAsync(IndexedLocationSettings location)
    {
        if (UseBackgroundIndexerMode && _backgroundIndexer is not null)
        {
            return await _backgroundIndexer.AddOrUpdateLocationAsync(
                    ToIndexedLocation(location),
                    CancellationToken.None)
                .ConfigureAwait(true);
        }

        await _indexingService.AddOrUpdateLocationAsync(
                ToIndexedLocation(location),
                queueInitialRefresh: true,
                CancellationToken.None)
            .ConfigureAwait(true);
        return true;
    }

    private void StartWorkerStatusPolling()
    {
        _workerStatusCts?.Cancel();
        _workerStatusCts?.Dispose();
        _workerStatusCts = new CancellationTokenSource();
        _ = PollWorkerStatusAsync(_workerStatusCts.Token);
    }

    private async Task PollWorkerStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await ApplyWorkerStatusAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ApplyWorkerStatusAsync(CancellationToken cancellationToken)
    {
        if (_backgroundIndexer is null)
            return;

        var status = await _backgroundIndexer.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (status is null)
            return;

        _dispatcher.Post(() => ApplyIndexingStatus(status));
    }

    private static IEnumerable<IndexFilterListSettings> LoadFilterLists(IEnumerable<IndexFilterListSettings> lists)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in lists)
        {
            var normalized = NormalizeFilterList(list);
            if (string.IsNullOrWhiteSpace(normalized.Name) || !seen.Add(normalized.Name))
                continue;

            yield return normalized;
        }
    }

    private static IndexFilterListSettings NormalizeFilterList(IndexFilterListSettings list) =>
        new()
        {
            Name = list.Name.Trim(),
            Extensions = NormalizeExtensionList(list.Extensions),
            Folders = NormalizeFolderList(list.Folders),
        };

    private static IEnumerable<IndexedLocationSettings> LoadIndexedLocations(AppSettings settings)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var location in settings.IndexedLocations)
        {
            if (string.IsNullOrWhiteSpace(location.Root))
                continue;

            var normalizedRoot = IndexPath.NormalizeRoot(location.Root);
            if (!seen.Add(normalizedRoot))
                continue;

            location.Root = normalizedRoot;
            location.IncludedExtensions = NormalizeExtensionList(location.IncludedExtensions);
            location.IncludedFolders = NormalizeFolderList(location.IncludedFolders);
            location.ExcludedExtensions = NormalizeExtensionList(location.ExcludedExtensions);
            location.ExcludedFolders = NormalizeFolderList(location.ExcludedFolders);
            yield return location;
        }

        if (!string.IsNullOrWhiteSpace(settings.LastIndexedRoot))
        {
            var legacyRoot = IndexPath.NormalizeRoot(settings.LastIndexedRoot);
            if (seen.Add(legacyRoot))
            {
                yield return new IndexedLocationSettings
                {
                    Root = legacyRoot,
                    Recursive = true,
                    WatchEnabled = true,
                };
            }
        }
    }

    private IndexedLocationSettings CreateIndexedLocationSettings(string root) =>
        new()
        {
            Root = IndexPath.NormalizeRoot(root),
            Recursive = NewIndexRecursive,
            IncludeHidden = NewIndexIncludeHidden,
            EnableDocumentExtraction = NewIndexEnableDocumentExtraction,
            EnableImageOcr = NewIndexEnableImageOcr,
            SkipUnknownFileTypes = NewIndexSkipUnknownFileTypes,
            IncludedExtensions = NormalizeExtensionList(NewIndexIncludedExtensions),
            IncludedFolders = NormalizeFolderList(NewIndexIncludedFolders),
            ExcludedExtensions = NormalizeExtensionList(NewIndexExcludedExtensions),
            ExcludedFolders = NormalizeFolderList(NewIndexExcludedFolders),
            WatchEnabled = true,
        };

    private void AddOrReplaceIndexedLocation(IndexedLocationSettings location)
    {
        for (var i = 0; i < IndexedLocations.Count; i++)
        {
            if (string.Equals(IndexedLocations[i].Root, location.Root, StringComparison.OrdinalIgnoreCase))
            {
                IndexedLocations[i] = location;
                return;
            }
        }

        IndexedLocations.Add(location);
    }

    private static void AddOrReplaceFilterList(
        ObservableCollection<IndexFilterListSettings> lists,
        IndexFilterListSettings list)
    {
        for (var i = 0; i < lists.Count; i++)
        {
            if (string.Equals(lists[i].Name, list.Name, StringComparison.OrdinalIgnoreCase))
            {
                lists[i] = list;
                return;
            }
        }

        lists.Add(list);
    }

    private IndexedLocationSettings? GetIndexedLocation(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return null;

        string normalizedRoot;
        try
        {
            normalizedRoot = IndexPath.NormalizeRoot(root);
        }
        catch
        {
            return null;
        }

        return IndexedLocations.FirstOrDefault(location =>
            string.Equals(location.Root, normalizedRoot, StringComparison.OrdinalIgnoreCase));
    }

    private void RemoveIndexedLocation(string root)
    {
        var normalizedRoot = IndexPath.NormalizeRoot(root);
        for (var i = IndexedLocations.Count - 1; i >= 0; i--)
            if (string.Equals(IndexedLocations[i].Root, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                IndexedLocations.RemoveAt(i);
    }

    private IndexedLocation ToIndexedLocation(IndexedLocationSettings settings) =>
        new(
            IndexPath.NormalizeRoot(settings.Root),
            _search.BuildIndexWalkerOptions(settings),
            settings.WatchEnabled);

    private void OnIndexingStatusChanged(object? sender, IndexingStatus status)
    {
        _dispatcher.Post(() => ApplyIndexingStatus(status));
    }

    private void ApplyIndexingStatus(IndexingStatus status)
    {
        if (_disposed)
            return;

        _lastIndexingStatus = status;
        _isIndexingOperationActive = status.IsProcessing;
        IsIndexing = status.IsProcessing || status.QueueLength > 0;
        IsIndexingPaused = status.IsPaused;
        IndexQueueLength = status.QueueLength;
        ActiveIndexingRoot = status.ActiveRoot ?? string.Empty;
        ApplyIndexingRuntimeStatus(status);
        ApplyActiveIndexProgressStats(status);
        ApplySelectedSemanticIndexRuntimeStatus(status);
        // Startup and completed roots already refresh health with the full
        // database summary. A second scan here competes with the first search.
        if (!_startingIndexing && (status.IsProcessing || _pendingStatsRoot is null))
            RequestIndexHealthRefresh();

        if (!_search.IsSearching)
            _status.Text = status.Message;

        // Refresh stats only for a root that just finished processing —
        // re-counting every root on every idle status was a full scan of
        // the lines table per root.
        if (status.IsProcessing && !string.IsNullOrWhiteSpace(status.ActiveRoot))
        {
            _pendingStatsRoot = status.ActiveRoot;
        }
        else if (!status.IsProcessing && _pendingStatsRoot is { } completedRoot)
        {
            _pendingStatsRoot = null;
            _ = RefreshIndexedLocationStatsAsync(completedRoot);
            _ = RefreshIndexDatabaseInfoAsync();
            if (SelectedIndexedLocation is not null &&
                string.Equals(SelectedIndexedLocation.Root, completedRoot, StringComparison.OrdinalIgnoreCase))
            {
                _ = RefreshSelectedSemanticIndexStatusCoreAsync(updateStatusBar: false);
            }
        }

        RunQueuedIndexDatabaseCompactionIfReady();
    }

    private void ApplyActiveIndexProgressStats(IndexingStatus status)
    {
        if (!status.IsProcessing ||
            status.ActiveKind != IndexChangeKind.RefreshRoot ||
            string.IsNullOrWhiteSpace(status.ActiveRoot) ||
            status.ActiveProgress is not { } progress)
        {
            return;
        }

        var location = IndexedLocations.FirstOrDefault(x =>
            string.Equals(x.Root, status.ActiveRoot, StringComparison.OrdinalIgnoreCase));
        if (location is null)
            return;

        // Provisional UI counters keep rebuild progress visible while the
        // database is being repopulated. Final persisted totals still come
        // from the database when the refresh completes.
        location.FileCount = Math.Max(location.FileCount, progress.FilesEnumerated);
        location.LineCount = Math.Max(location.LineCount, progress.LinesIndexed);

        IndexDatabaseContentText = FormatDatabaseContent(
            IndexedLocations.Count,
            IndexedLocations.Sum(x => x.FileCount),
            IndexedLocations.Sum(x => x.LineCount),
            suffix: $" (scanning {progress.FilesEnumerated:n0})");
    }

    private void ApplySelectedSemanticIndexRuntimeStatus(IndexingStatus status)
    {
        var selected = SelectedIndexedLocation;
        if (selected is null)
            return;

        var isSelectedRoot = !string.IsNullOrWhiteSpace(status.ActiveRoot) &&
            string.Equals(selected.Root, status.ActiveRoot, StringComparison.OrdinalIgnoreCase);
        if (status.IsProcessing &&
            isSelectedRoot &&
            status.ActiveKind == IndexChangeKind.RefreshSemanticRoot)
        {
            SelectedSemanticIndexStatusText = "Building Smart Search vectors.";
            return;
        }

        var details = status.RootStatusDetails;
        if (details is null ||
            !details.TryGetValue(selected.Root, out var detail) ||
            !detail.StartsWith("Smart Search", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        SelectedSemanticIndexStatusText = detail;
    }

    private async Task RefreshIndexedLocationStatsAsync(string root)
    {
        // Live searches can queue a folder that isn't in the settings panel.
        if (!IndexedLocations.Any(x => string.Equals(x.Root, root, StringComparison.OrdinalIgnoreCase)))
            return;

        var token = _indexingLifetime.Token;
        IndexStats stats;
        try
        {
            stats = await Task.Run(() => _fileIndex.GetStatsAsync(root, token), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            return;
        }

        var location = IndexedLocations.FirstOrDefault(x =>
            string.Equals(x.Root, stats.Root, StringComparison.OrdinalIgnoreCase));
        if (location is null)
            return;

        location.FileCount = stats.FileCount;
        location.LineCount = stats.LineCount;
        location.LastIndexedUtcTicks = stats.IndexedUtc?.Ticks ?? 0;
        SaveLocations();
    }

    private async Task RefreshSelectedSemanticIndexStatusCoreAsync(bool updateStatusBar)
    {
        var location = SelectedIndexedLocation;
        if (location is null)
        {
            SelectedSemanticIndexStatusText = "Select an indexed location to view Smart Search status.";
            return;
        }

        if (_semanticIndexStatusService is null)
        {
            SelectedSemanticIndexStatusText = "Smart Search status is unavailable in this process.";
            return;
        }

        IsRefreshingSemanticIndexStatus = true;
        try
        {
            var root = location.Root;
            var token = _indexingLifetime.Token;
            var status = await Task.Run(() => _semanticIndexStatusService.GetRootStatusAsync(root, token), token)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested || SelectedIndexedLocation != location)
                return;
            SelectedSemanticIndexStatusText = FormatSemanticIndexStatus(status);
            if (updateStatusBar)
                _status.Text = status.Message;
        }
        catch (Exception ex)
        {
            SelectedSemanticIndexStatusText = $"Smart Search status unavailable: {ex.Message}";
            if (updateStatusBar)
                _status.Text = SelectedSemanticIndexStatusText;
        }
        finally
        {
            IsRefreshingSemanticIndexStatus = false;
        }
    }

    private async Task RefreshIndexDatabaseInfoAsync()
    {
        if (_disposed)
            return;
        if (HasActiveSearch)
        {
            _refreshDatabaseAfterSearch = true;
            return;
        }

        _refreshDatabaseAfterSearch = false;
        _refreshHealthAfterSearch = false;
        var token = _indexingLifetime.Token;
        IndexDatabaseInfo info;
        string diagnostics;
        _databaseReads++;
        try
        {
            // Cached reads can scan entire tables without an asynchronous
            // suspension. Only publish the finished values on the dispatcher.
            (info, diagnostics) = await Task.Run(async () =>
            {
                var details = await _fileIndex.GetDatabaseInfoAsync(token).ConfigureAwait(false);
                var text = await FormatExtractionDiagnosticsAsync(token).ConfigureAwait(false);
                return (details, text);
            }, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;
        }
        catch
        {
            if (token.IsCancellationRequested)
                return;
            IndexDatabaseStatusText = "Database info unavailable";
            IndexDatabaseDiagnosticsText = "Diagnostics unavailable";
            // The health check reads the same tables. Don't immediately
            // repeat a failed scan or report missing data as a healthy index.
            IndexHealthSummaryText = "Health unavailable";
            _lastHealthRefreshUtc = DateTime.UtcNow;
            CompactIndexDatabaseCommand.NotifyCanExecuteChanged();
            return;
        }
        finally
        {
            _databaseReads--;
        }

        IndexDatabasePath = info.DatabasePath;
        IndexDatabaseExists = info.Exists;
        IndexDatabaseIsCompatible = info.IsCompatible;
        IndexDatabaseStatusText = FormatDatabaseStatus(info);
        IndexDatabaseSizeText = FormatDatabaseSize(info);
        IndexDatabaseContentText = FormatDatabaseContent(info);
        IndexDatabaseQueueText = FormatPendingChanges(info.PendingChangeCount);
        IndexDatabaseVolumeHealthText = FormatVolumeHealth(info);
        ApplyRootStrategies(info.RootStrategies);
        IndexDatabaseFailedFileCount = info.FailedFileCount;
        IndexDatabaseDiagnosticsText = diagnostics;
        IndexDatabaseLastIndexedText = info.LastIndexedUtc is { } indexedUtc
            ? $"Last indexed {indexedUtc.ToLocalTime():g}"
            : "Never indexed";
        await RefreshIndexHealthAsync(force: true).ConfigureAwait(true);
        CompactIndexDatabaseCommand.NotifyCanExecuteChanged();
        ExportIndexFailuresCommand.NotifyCanExecuteChanged();
    }

    private void RequestIndexHealthRefresh()
    {
        var now = DateTime.UtcNow;
        if (now - _lastHealthRefreshUtc < TimeSpan.FromSeconds(2))
            return;

        _ = RefreshIndexHealthAsync(force: false);
    }

    private async Task RefreshIndexHealthAsync(bool force)
    {
        if (_disposed || _isHealthRefreshRunning || _databaseReads > 0)
            return;

        if (!force && DateTime.UtcNow - _lastHealthRefreshUtc < TimeSpan.FromSeconds(2))
            return;

        if (HasActiveSearch)
        {
            _refreshHealthAfterSearch = true;
            return;
        }

        _refreshHealthAfterSearch = false;
        _isHealthRefreshRunning = true;
        var token = _indexingLifetime.Token;
        try
        {
            var locations = IndexedLocations.Select(ToIndexedLocation).ToArray();
            var status = _lastIndexingStatus;
            var snapshot = await Task.Run(() => _indexHealthService.GetHealthAsync(locations, status, token), token)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;
            ApplyIndexHealthSnapshot(snapshot);
            _lastHealthRefreshUtc = DateTime.UtcNow;
        }
        catch
        {
            if (!token.IsCancellationRequested)
                IndexHealthSummaryText = "Health unavailable";
        }
        finally
        {
            _isHealthRefreshRunning = false;
        }
    }

    private void ApplyIndexHealthSnapshot(IndexHealthSnapshot snapshot)
    {
        var selectedRoot = SelectedIndexHealthRoot?.Root ?? SelectedIndexedLocation?.Root;
        IndexHealthRows.Clear();
        foreach (var row in snapshot.Roots)
            IndexHealthRows.Add(row);

        IndexHealthSummaryText = FormatIndexHealthSummary(snapshot);
        SelectHealthRoot(selectedRoot);
    }

    private void SelectHealthRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            SelectedIndexHealthRoot ??= IndexHealthRows.FirstOrDefault();
            return;
        }

        var normalizedRoot = IndexPath.NormalizeRoot(root);
        SelectedIndexHealthRoot = IndexHealthRows.FirstOrDefault(row =>
            string.Equals(row.Root, normalizedRoot, StringComparison.OrdinalIgnoreCase)) ?? SelectedIndexHealthRoot;
    }

    private async Task RefreshSelectedValidationDriftAsync(string? root)
    {
        SelectedIndexValidationDrift.Clear();

        if (string.IsNullOrWhiteSpace(root))
        {
            SelectedIndexValidationDriftSummaryText = "No validation drift details";
            return;
        }

        var normalizedRoot = IndexPath.NormalizeRoot(root);
        IReadOnlyList<IndexValidationDriftInfo> drift;
        try
        {
            var token = _indexingLifetime.Token;
            drift = await Task.Run(() => _fileIndex.GetValidationDriftAsync(normalizedRoot, token), token)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested)
                return;
        }
        catch
        {
            SelectedIndexValidationDriftSummaryText = "Validation drift details unavailable";
            return;
        }

        if (!string.Equals(SelectedIndexHealthRoot?.Root, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var item in drift)
            SelectedIndexValidationDrift.Add(item);

        SelectedIndexValidationDriftSummaryText = drift.Count switch
        {
            0 => "No validation drift details",
            1 => "1 validation drift item",
            _ => $"{drift.Count:n0} validation drift items",
        };
    }

    private async Task QueueIndexDatabaseCompactionAsync()
    {
        IsIndexDatabaseCompactionQueued = true;
        _resumeIndexingAfterCompaction |= !IsIndexingPaused;

        if (!IsIndexingPaused)
        {
            IsIndexingPaused = true;
            await PauseIndexingForCompactionAsync().ConfigureAwait(true);
        }

        _status.Text = "Index database compaction queued. Indexing will pause, compact, then resume.";
    }

    private void RunQueuedIndexDatabaseCompactionIfReady()
    {
        if (!IsIndexDatabaseCompactionQueued ||
            IsCompactingIndexDatabase ||
            _isIndexingOperationActive ||
            HasActiveSearch)
        {
            return;
        }

        _ = RunCompactIndexDatabaseAsync();
    }

    private async Task RunCompactIndexDatabaseAsync()
    {
        var resumeIndexing = _resumeIndexingAfterCompaction;
        IsIndexDatabaseCompactionQueued = false;
        _resumeIndexingAfterCompaction = false;
        IsCompactingIndexDatabase = true;
        _status.Text = "Compacting index database...";

        try
        {
            var compacted = UseActiveBackgroundIndexer
                ? await _backgroundIndexer!.CompactDatabaseAsync(CancellationToken.None).ConfigureAwait(true)
                : await CompactLocalIndexDatabaseAsync().ConfigureAwait(true);

            if (compacted)
            {
                await RefreshIndexDatabaseInfoAsync().ConfigureAwait(true);
                _status.Text = "Index database compacted.";
            }
            else
            {
                _status.Text = "Couldn't compact index database.";
            }
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't compact index database: {ex.Message}";
        }
        finally
        {
            IsCompactingIndexDatabase = false;

            if (resumeIndexing)
            {
                await ResumeIndexingAfterCompactionAsync().ConfigureAwait(true);
                IsIndexingPaused = false;
            }
        }
    }

    private async Task PauseIndexingForCompactionAsync()
    {
        if (UseActiveBackgroundIndexer)
            await _backgroundIndexer!.PauseAsync(CancellationToken.None).ConfigureAwait(false);
        else
            _indexingService.Pause();
    }

    private async Task ResumeIndexingAfterCompactionAsync()
    {
        if (UseActiveBackgroundIndexer)
            await _backgroundIndexer!.ResumeAsync(CancellationToken.None).ConfigureAwait(false);
        else
            _indexingService.Resume();
    }

    private async Task<bool> CompactLocalIndexDatabaseAsync()
    {
        await _fileIndex.CompactAsync(CancellationToken.None).ConfigureAwait(true);
        return true;
    }

    partial void OnIsIndexingChanged(bool value)
    {
        BuildOrRefreshIndexCommand.NotifyCanExecuteChanged();
        ClearIndexForCurrentFolderCommand.NotifyCanExecuteChanged();
        ValidateSelectedIndexCommand.NotifyCanExecuteChanged();
        CompactIndexDatabaseCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CompactIndexDatabaseActionText));
    }

    partial void OnIndexQueueLengthChanged(int value)
    {
        OnPropertyChanged(nameof(IndexActivityText));
        OnPropertyChanged(nameof(CompactIndexDatabaseActionText));
    }

    partial void OnIsIndexingPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(IndexActivityText));
        PauseBackgroundIndexingCommand.NotifyCanExecuteChanged();
        ResumeBackgroundIndexingCommand.NotifyCanExecuteChanged();
    }

    partial void OnActiveIndexingRootChanged(string value) =>
        OnPropertyChanged(nameof(IndexActivityText));

    partial void OnSelectedIndexedLocationChanged(IndexedLocationSettings? value)
    {
        RebuildSelectedIndexCommand.NotifyCanExecuteChanged();
        RemoveSelectedIndexCommand.NotifyCanExecuteChanged();
        ValidateSelectedIndexCommand.NotifyCanExecuteChanged();
        RefreshSelectedSemanticIndexStatusCommand.NotifyCanExecuteChanged();
        RebuildSelectedSemanticIndexCommand.NotifyCanExecuteChanged();
        SelectHealthRoot(value?.Root);
        _ = RefreshSelectedSemanticIndexStatusCoreAsync(updateStatusBar: false);
    }

    partial void OnSelectedIndexHealthRootChanged(IndexRootHealthInfo? value)
    {
        RebuildSelectedHealthRootCommand.NotifyCanExecuteChanged();
        _ = RefreshSelectedValidationDriftAsync(value?.Root);
    }

    partial void OnSelectedIndexInclusionListChanged(IndexFilterListSettings? value)
    {
        if (value is not null)
        {
            NewIndexInclusionListName = value.Name;
            NewIndexIncludedExtensions = value.Extensions;
            NewIndexIncludedFolders = value.Folders;
        }

        RemoveSelectedIndexInclusionListCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedIndexExclusionListChanged(IndexFilterListSettings? value)
    {
        if (value is not null)
        {
            NewIndexExclusionListName = value.Name;
            NewIndexExcludedExtensions = value.Extensions;
            NewIndexExcludedFolders = value.Folders;
        }

        RemoveSelectedIndexExclusionListCommand.NotifyCanExecuteChanged();
    }

    partial void OnNewIndexInclusionListNameChanged(string value) =>
        SaveNewIndexInclusionListCommand.NotifyCanExecuteChanged();

    partial void OnNewIndexIncludedExtensionsChanged(string value) =>
        SaveNewIndexInclusionListCommand.NotifyCanExecuteChanged();

    partial void OnNewIndexIncludedFoldersChanged(string value) =>
        SaveNewIndexInclusionListCommand.NotifyCanExecuteChanged();

    partial void OnNewIndexExclusionListNameChanged(string value) =>
        SaveNewIndexExclusionListCommand.NotifyCanExecuteChanged();

    partial void OnNewIndexExcludedExtensionsChanged(string value) =>
        SaveNewIndexExclusionListCommand.NotifyCanExecuteChanged();

    partial void OnNewIndexExcludedFoldersChanged(string value) =>
        SaveNewIndexExclusionListCommand.NotifyCanExecuteChanged();

    partial void OnIndexDatabaseExistsChanged(bool value) =>
        CompactIndexDatabaseCommand.NotifyCanExecuteChanged();

    partial void OnIndexDatabaseIsCompatibleChanged(bool value) =>
        CompactIndexDatabaseCommand.NotifyCanExecuteChanged();

    partial void OnIsCompactingIndexDatabaseChanged(bool value) =>
        CompactIndexDatabaseCommand.NotifyCanExecuteChanged();

    partial void OnIsValidatingSelectedIndexChanged(bool value) =>
        ValidateSelectedIndexCommand.NotifyCanExecuteChanged();

    partial void OnIsRefreshingSemanticIndexStatusChanged(bool value) =>
        RefreshSelectedSemanticIndexStatusCommand.NotifyCanExecuteChanged();

    partial void OnIsRebuildingSemanticIndexChanged(bool value)
    {
        RebuildSelectedSemanticIndexCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(RebuildSemanticIndexActionText));
    }

    partial void OnIsIndexDatabaseCompactionQueuedChanged(bool value)
    {
        CompactIndexDatabaseCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CompactIndexDatabaseActionText));
    }

    partial void OnIndexDatabaseFailedFileCountChanged(long value) =>
        ExportIndexFailuresCommand.NotifyCanExecuteChanged();

    private void NotifyIndexCommandStateChanged()
    {
        OnPropertyChanged(nameof(IsCurrentFolderIndexed));
        OnPropertyChanged(nameof(CurrentFolderIndexActionText));
        OnPropertyChanged(nameof(CurrentFolderIndexStatusText));
        OnPropertyChanged(nameof(AddCurrentFolderToIndexText));
        OnPropertyChanged(nameof(IndexedLocationCountText));
        AddCurrentFolderToIndexCommand.NotifyCanExecuteChanged();
        BuildOrRefreshIndexCommand.NotifyCanExecuteChanged();
        ClearIndexForCurrentFolderCommand.NotifyCanExecuteChanged();
        RebuildSelectedHealthRootCommand.NotifyCanExecuteChanged();
        RefreshSelectedSemanticIndexStatusCommand.NotifyCanExecuteChanged();
        RebuildSelectedSemanticIndexCommand.NotifyCanExecuteChanged();
    }

    private void ApplyIndexingRuntimeStatus(IndexingStatus status)
    {
        var queued = status.QueuedRootCounts ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var rootDetails = status.RootStatusDetails ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var location in IndexedLocations)
        {
            var isActive = !string.IsNullOrWhiteSpace(status.ActiveRoot) &&
                string.Equals(location.Root, status.ActiveRoot, StringComparison.OrdinalIgnoreCase);
            var queuedCount = queued.TryGetValue(location.Root, out var count) ? count : 0;
            var rootDetail = rootDetails.TryGetValue(location.Root, out var detail) ? detail : string.Empty;

            location.IsIndexing = status.IsProcessing && isActive;
            location.RuntimeStatusDetail = location.IsIndexing
                ? FormatRuntimeStatus(status)
                : rootDetail;
            location.QueuedWorkCount = queuedCount;
            location.IsQueued = queuedCount > 0;
            location.IsIndexingPaused = status.IsPaused && (location.IsIndexing || location.IsQueued);
        }
    }

    private static string FormatRuntimeStatus(IndexingStatus status)
    {
        if (status.ActiveProgress is { } progress)
        {
            var changed = progress.FilesIndexed + progress.FilesRemoved;
            var failed = progress.FilesFailed > 0 ? $", {progress.FilesFailed:n0} failed" : string.Empty;
            return $"Scanning {progress.FilesEnumerated:n0}; {changed:n0} changed, {progress.FilesSkippedUnchanged:n0} unchanged{failed}";
        }

        return status.ActiveKind switch
        {
            IndexChangeKind.RefreshRoot => status.Message,
            IndexChangeKind.RefreshSemanticRoot => "Building Smart Search vectors",
            IndexChangeKind.UpsertFile => status.Message,
            IndexChangeKind.DeleteFile => status.Message,
            _ => "Indexing now",
        };
    }

    private static string FormatSemanticIndexStatus(SemanticIndexRootStatus status)
    {
        if (!status.IsModelAvailable)
            return status.Message;

        var model = string.IsNullOrWhiteSpace(status.ModelDisplayName)
            ? status.ModelId
            : status.ModelDisplayName;
        if (status.ContentUnitCount <= 0)
            return $"{status.Message} Model: {model}.";

        return $"{status.Message} Model: {model}. {status.VectorCount:n0} vectors cover {status.CoveredContentUnitCount:n0}/{status.ContentUnitCount:n0} content units across {status.IndexedFileCount:n0} files.";
    }

    private static string FormatDatabaseStatus(IndexDatabaseInfo info)
    {
        if (!info.Exists)
            return "Database not created yet";

        return info.IsCompatible
            ? $"Ready, schema {info.SchemaVersion}"
            : $"Schema mismatch, expected {info.SchemaVersion}";
    }

    private static string FormatDatabaseSize(IndexDatabaseInfo info)
    {
        if (!info.Exists && info.TotalBytes == 0)
            return "No database file yet";

        return $"{FormatBytes(info.TotalBytes)} total (db {FormatBytes(info.DatabaseBytes)}, wal {FormatBytes(info.WalBytes)}, shm {FormatBytes(info.ShmBytes)})";
    }

    private static string FormatDatabaseContent(IndexDatabaseInfo info)
    {
        return FormatDatabaseContent(
            info.LocationCount,
            info.TotalFileCount,
            info.TotalLineCount,
            failedFileCount: info.FailedFileCount);
    }

    private static string FormatDatabaseContent(
        int locationCount,
        long totalFileCount,
        long totalLineCount,
        long failedFileCount = 0,
        string suffix = "")
    {
        var locations = locationCount == 1
            ? "1 location"
            : $"{locationCount:n0} locations";
        var failures = failedFileCount > 0 ? $", {failedFileCount:n0} failed" : string.Empty;
        return $"{locations}, {totalFileCount:n0} files, {totalLineCount:n0} lines{failures}{suffix}";
    }

    private static string FormatPendingChanges(int count) =>
        count switch
        {
            0 => "No pending index changes",
            1 => "1 pending index change",
            _ => $"{count:n0} pending index changes",
        };

    private static string FormatVolumeHealth(IndexDatabaseInfo info)
    {
        var volumes = info.VolumeHealth ?? Array.Empty<IndexVolumeHealthInfo>();
        if (volumes.Count == 0)
            return "No volume checkpoints";

        return string.Join(
            Environment.NewLine,
            volumes.Select(volume =>
            {
                var health = string.IsNullOrWhiteSpace(volume.Health) ? "unknown" : volume.Health;
                var drive = string.IsNullOrWhiteSpace(volume.DriveKind) || volume.DriveKind.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                    ? string.Empty
                    : $"{volume.DriveKind} ";
                var capability = volume.IsRemote
                    ? "remote"
                    : volume.UsnSupported ? $"{drive}{volume.FileSystemName} USN" : $"{drive}{volume.FileSystemName} no USN";
                var checkpoint = volume.JournalId is null || volume.LastCommittedUsn <= 0
                    ? "no checkpoint"
                    : $"USN {volume.LastCommittedUsn:n0}";
                var error = string.IsNullOrWhiteSpace(volume.LastError) ? string.Empty : $"; {volume.LastError}";
                return $"{health}: {capability}, {checkpoint}{error}";
            }));
    }

    private void ApplyRootStrategies(IReadOnlyList<IndexRootStrategyInfo>? strategies)
    {
        var byRoot = (strategies ?? Array.Empty<IndexRootStrategyInfo>())
            .ToDictionary(strategy => IndexPath.NormalizeRoot(strategy.RootPath), StringComparer.OrdinalIgnoreCase);
        foreach (var location in IndexedLocations)
        {
            var root = IndexPath.NormalizeRoot(location.Root);
            location.StrategySummary = byRoot.TryGetValue(root, out var strategy)
                ? FormatRootStrategy(strategy)
                : "Strategy pending";
        }
    }

    private static string FormatRootStrategy(IndexRootStrategyInfo strategy)
    {
        var detail = strategy.UsnCatchUpEnabled
            ? "startup journal catch-up"
            : "startup snapshot scan";
        var watcher = strategy.WatcherRecommended
            ? "watcher enabled when selected"
            : "watcher best effort";
        var warning = string.IsNullOrWhiteSpace(strategy.Warning)
            ? string.Empty
            : $"; {strategy.Warning}";
        return $"{strategy.StrategyLabel}; {detail}; {watcher}{warning}";
    }

    private async Task<string> FormatExtractionDiagnosticsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<IndexFailureInfo> diagnostics;
        try
        {
            diagnostics = await _fileIndex.GetFailedFilesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return "Diagnostics unavailable";
        }

        return FormatExtractionDiagnostics(diagnostics);
    }

    private static string FormatExtractionDiagnostics(IReadOnlyList<IndexFailureInfo> diagnostics)
    {
        var issueCodes = diagnostics
            .Where(static failure => string.Equals(failure.FailureKind, "extraction_issue", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(failure.IssueCode))
            .Select(static failure => failure.IssueCode!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static code => code, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (issueCodes.Length == 0)
            return "No extraction diagnostics";

        var ifilterCodes = issueCodes
            .Where(static code => code.StartsWith("ifilter_", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (ifilterCodes.Length > 0)
        {
            var nonFallbackCodes = ifilterCodes
                .Where(static code => !string.Equals(code, "ifilter_fallback_used", StringComparison.OrdinalIgnoreCase))
                .Take(4)
                .ToArray();
            var extra = ifilterCodes.Length > nonFallbackCodes.Length + 1 ? ", ..." : string.Empty;
            var codes = nonFallbackCodes.Length == 0
                ? string.Empty
                : $"; codes: {string.Join(", ", nonFallbackCodes)}{extra}";
            return ifilterCodes.Contains("ifilter_fallback_used", StringComparer.OrdinalIgnoreCase)
                ? $"IFilter fallback used{codes}"
                : $"IFilter diagnostics: {string.Join(", ", ifilterCodes.Take(4))}{(ifilterCodes.Length > 4 ? ", ..." : string.Empty)}";
        }

        return issueCodes.Length == 1
            ? $"Extraction diagnostic: {issueCodes[0]}"
            : $"Extraction diagnostics: {string.Join(", ", issueCodes.Take(4))}{(issueCodes.Length > 4 ? ", ..." : string.Empty)}";
    }

    private static string FormatIndexHealthSummary(IndexHealthSnapshot snapshot)
    {
        if (snapshot.Roots.Count == 0)
            return "No indexed roots";

        var attention = snapshot.Roots.Count(root =>
            root.Status is not IndexHealthStatus.Healthy and not IndexHealthStatus.Watching);
        var roots = snapshot.Roots.Count == 1 ? "1 root" : $"{snapshot.Roots.Count:n0} roots";
        var queue = snapshot.QueueDepth == 0
            ? "no queued work"
            : snapshot.QueueDepth == 1 ? "1 queued item" : $"{snapshot.QueueDepth:n0} queued items";

        return attention == 0
            ? $"{roots}, {queue}, no health warnings"
            : $"{roots}, {queue}, {attention:n0} need attention";
    }

    private static string NormalizeExtensionList(string raw) =>
        string.Join("; ", ExtensionList.Parse(raw));

    private static string NormalizeFolderList(string raw) =>
        string.Join("; ", IndexFilterListSettings.ParseFolders(raw));

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes:n0} {units[unit]}"
            : $"{value:n1} {units[unit]}";
    }

    private static string GetDisplayName(string root)
    {
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? root : name;
    }

    private static bool MatchesIndexedLocation(IndexedLocationSettings location, string needle) =>
        Contains(location.DisplayName, needle) ||
        Contains(location.Root, needle) ||
        Contains(location.Summary, needle) ||
        Contains(location.TypeSummary, needle) ||
        Contains(location.RuntimeStatusSummary, needle);

    private static bool Contains(string? value, string needle) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
