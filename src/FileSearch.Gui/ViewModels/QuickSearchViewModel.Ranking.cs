using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Threading.Channels;
using FileSearch.Core.Engine;
using FileSearch.Core.Queries;
using FileSearch.Core.Walker;
using FileSearch.Gui.Services;

namespace FileSearch.Gui.ViewModels;

public sealed partial class QuickSearchViewModel
{
    // Keep the first screen available while the bounded live scan ranks its
    // final 80. The drive index and content search each add at most 80 more.
    private const int InitialLiveResults = 16;
    private const int MaxCandidateFiles = MaxResultFiles * 3 + InitialLiveResults;
    private readonly HashSet<SearchHitIdentity> _contentHitsSeen = [];
    private readonly HashSet<string> _contentFilesSeen = new(StringComparer.OrdinalIgnoreCase);
    private QuickSearchNameRanking? _nameRanking;
    private bool _contentLimitReached;
    private bool _updatingRankedResults;
    private bool _selectingAutomatically;
    private bool _selectionBindingNeedsRestore;

    private static int CompareCandidates(FileResultViewModel left, FileResultViewModel right)
    {
        int order = right.QuickNameScore.CompareTo(left.QuickNameScore);
        if (order != 0) return order;
        // Backend scores use different scales; they never override lexical name
        // relevance. They only order content-only results with no name relevance.
        if (left.QuickNameScore == 0)
        {
            order = FiniteScore(right.BestScore).CompareTo(FiniteScore(left.BestScore));
            if (order != 0) return order;
        }
        order = right.IsPinned.CompareTo(left.IsPinned);
        if (order != 0) return order;
        return StringComparer.OrdinalIgnoreCase.Compare(left.ResultKey, right.ResultKey);
    }

    private static double FiniteScore(double score) => double.IsFinite(score) ? score : 0;

    private bool AdmitCandidate(FileResultViewModel candidate)
    {
        if (_filesByPath.Count < MaxCandidateFiles) return true;
        var worst = _filesByPath.Values
            .Where(file => !_hasExplicitSelection || !ReferenceEquals(file, SelectedResult))
            .MaxBy(file => file, Comparer<FileResultViewModel>.Create(CompareCandidates));
        if (worst is null || CompareCandidates(candidate, worst) >= 0) return false;
        _filesByPath.Remove(worst.ResultKey);
        foreach (var hit in worst.Hits) _seenHits.Remove(SearchHitIdentity.Create(hit));
        _hitLimitReached = true;
        return true;
    }

    private void ProjectRankedResults()
    {
        int previousCount = Results.Count;
        var selected = SelectedResult;
        var ordered = _filesByPath.Values.Order(Comparer<FileResultViewModel>.Create(CompareCandidates)).Take(MaxResultFiles).ToList();
        if (_hasExplicitSelection && selected is not null && _filesByPath.ContainsKey(selected.ResultKey) && !ordered.Contains(selected))
        {
            if (ordered.Count == MaxResultFiles) ordered.RemoveAt(ordered.Count - 1);
            ordered.Add(selected);
        }
        if (_filesByPath.Count > MaxResultFiles) _hitLimitReached = true;

        _updatingRankedResults = true;
        try
        {
            for (int index = Results.Count - 1; index >= 0; index--)
                if (!ordered.Contains(Results[index])) Results.RemoveAt(index);
            for (int index = 0; index < ordered.Count; index++)
            {
                int current = Results.IndexOf(ordered[index]);
                if (current < 0) Results.Insert(index, ordered[index]);
                else if (current != index) Results.Move(current, index);
            }
        }
        finally { _updatingRankedResults = false; }
        if (Results.Count != previousCount)
        {
            if (previousCount == 0 || Results.Count == 0) OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(ResultCountText));
        }

        if (!_hasExplicitSelection || selected is null)
            SelectAutomatically(ordered.FirstOrDefault());
        if (_selectionBindingNeedsRestore)
        {
            _selectionBindingNeedsRestore = false;
            OnPropertyChanged(nameof(SelectedResult));
        }
    }

    private void SelectAutomatically(FileResultViewModel? file)
    {
        _selectingAutomatically = true;
        try { SelectedResult = file; }
        finally { _selectingAutomatically = false; }
    }

    private sealed record MetadataCandidate(string Path, bool IsDirectory, double Score);

    private static int CompareMetadataCandidates(MetadataCandidate left, MetadataCandidate right)
    {
        int order = right.Score.CompareTo(left.Score);
        return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
    }

    private static async Task<bool> EnqueueRankedFilesystemMetadataMatchesAsync(
        IReadOnlyList<string> roots, string text, bool includeFiles, bool includeFolders, ChannelWriter<QueuedHit> pendingHits,
        int scanBudgetMilliseconds, CancellationToken token)
    {
        var query = new QuickSearchNameQuery(text) { RequireNameTerm = !includeFiles || !includeFolders };
        var ranking = QuickSearchNameRanking.Compile(text);
        var candidates = new List<MetadataCandidate>(MaxResultFiles + 1);
        var candidatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var published = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var comparer = Comparer<MetadataCandidate>.Create(CompareMetadataCandidates);
        long matches = 0;
        bool expired = false;
        var started = Stopwatch.GetTimestamp();
        var directories = new Stack<string>(roots.Reverse());
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
        while (directories.TryPop(out string? directory))
        {
            token.ThrowIfCancellationRequested();
            if (IsMetadataScanBudgetSpent(started, scanBudgetMilliseconds)) { expired = true; break; }
            try
            {
                // Use the attributes returned by the directory listing. A second
                // listing and a stat for each child are expensive on large trees.
                var entries = new FileSystemEnumerable<(string? Path, bool IsDirectory)>(directory,
                    (ref FileSystemEntry entry) => (entry.IsDirectory || includeFiles ? entry.ToFullPath() : null, entry.IsDirectory), options)
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory ||
                        (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0 &&
                        !WalkerOptions.DefaultExcludeDirectories.Contains(entry.FileName.ToString())
                };
                foreach (var (path, isDirectory) in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (IsMetadataScanBudgetSpent(started, scanBudgetMilliseconds)) { expired = true; goto Complete; }
                    if (path is null) continue; // Folder-only search still checks the budget in large directories.
                    if (isDirectory)
                    {
                        directories.Push(path);
                        if (!includeFolders) continue;
                    }
                    if (!query.IsMatch(path) || candidatePaths.Contains(path)) continue;
                    var candidate = new MetadataCandidate(path, isDirectory, ranking.Score(path, isDirectory));
                    matches++;
                    if (published.Count < InitialLiveResults && published.Add(path))
                        await pendingHits.WriteAsync(ToQueued(candidate), token).ConfigureAwait(false);
                    int position = candidates.BinarySearch(candidate, comparer);
                    if (position < 0) position = ~position;
                    if (position >= MaxResultFiles) continue;
                    candidates.Insert(position, candidate);
                    candidatePaths.Add(path);
                    if (candidates.Count > MaxResultFiles)
                    {
                        candidatePaths.Remove(candidates[MaxResultFiles].Path);
                        candidates.RemoveAt(MaxResultFiles);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // An inaccessible or removed directory should not stop the remaining roots.
            }
        }
    Complete:
        foreach (var candidate in candidates)
            if (!published.Contains(candidate.Path))
                await pendingHits.WriteAsync(ToQueued(candidate), token).ConfigureAwait(false);
        return expired || matches > MaxResultFiles;

        static QueuedHit ToQueued(MetadataCandidate candidate) => new(new Hit(candidate.Path, 0,
            candidate.IsDirectory ? "Folder name match" : "Filename/path match", [], HitKind.Metadata,
            Score: candidate.Score), candidate.IsDirectory);
    }
}
