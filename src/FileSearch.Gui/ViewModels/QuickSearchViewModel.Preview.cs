using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileSearch.Core.Engine;
using FileSearch.Core.Queries;
using FileSearch.Gui.Settings;

namespace FileSearch.Gui.ViewModels;

public sealed record QuickSearchMatch(Hit Source, string Location, Hit DisplayHit);

public sealed partial class QuickSearchViewModel
{
    public ObservableCollection<QuickSearchMatch> Matches { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(MatchPosition)), NotifyPropertyChangedFor(nameof(PreferredHit))]
    private QuickSearchMatch? _currentMatch;
    [ObservableProperty] private bool _isContextVisible;
    [ObservableProperty] private FileResultViewModel? _documentResult;

    // Let the list paint first. A new keystroke cancels the pending file read,
    // and an explicit selection bypasses the wait.
    private async Task ShowAutomaticPreviewAsync(FileResultViewModel file, CancellationToken token)
    {
        try { await Task.Delay(100, token).ConfigureAwait(true); }
        catch (OperationCanceledException) { return; }
        if (!token.IsCancellationRequested && ReferenceEquals(SelectedResult, file) && IsPreviewVisible)
            DocumentResult = file;
    }

    // The document viewer already starts at the first content hit. Supplying
    // that same initial hit separately would trigger a second document load.
    public Hit? PreferredHit => CurrentMatch?.Source is { Kind: HitKind.Content } hit &&
        !ReferenceEquals(CurrentMatch, Matches.FirstOrDefault()) ? hit : null;
    public string MatchPosition => CurrentMatch is null ? "" : $"{Matches.IndexOf(CurrentMatch) + 1} of {Matches.Count}";
    private bool HasMultipleMatches => Matches.Count > 1;

    private void OnSelectedFileChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(FileResultViewModel.HitCount))
            AppendMatches();
    }

    // A filename may be selected before its indexed or live content hits arrive.
    // Append only the new rows so a user navigating matches keeps their place.
    private void AppendMatches()
    {
        if (SelectedResult is { } file)
        {
            while (Matches.Count < file.Hits.Count)
            {
                var hit = file.Hits[Matches.Count];
                Matches.Add(CreateMatch(file, hit));
            }
        }
        CurrentMatch ??= Matches.FirstOrDefault();
        OnPropertyChanged(nameof(MatchPosition));
        NextMatchCommand.NotifyCanExecuteChanged();
    }

    private QuickSearchMatch CreateMatch(FileResultViewModel file, Hit hit)
    {
        if (hit.Kind == HitKind.Metadata)
        {
            var spans = new List<MatchSpan>();
            var words = SearchText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            bool nameMatch = words.All(word => file.DisplayName.Contains(word, StringComparison.OrdinalIgnoreCase));
            string text = nameMatch ? file.DisplayName : file.FullPath;
            string location = !nameMatch ? "Path" : file.IsDirectory ? "Folder name" : "File name";
            foreach (var word in words)
                new TermQuery(word).CollectHighlights(text, spans);
            return new(hit, location, new Hit(hit.Path, 0, text, spans));
        }

        string label = SourceLocationFormatter.Format(hit.Anchor, hit.Locator);
        if (label.Length == 0) label = hit.LineNumber > 0 ? $"Line {hit.LineNumber:N0}" : "Content";
        return new(hit, label, new Hit(hit.Path, hit.LineNumber, hit.LineContent, hit.Highlights));
    }

    [RelayCommand(CanExecute = nameof(HasMultipleMatches))]
    private void NextMatch()
    {
        MarkSelectionExplicit();
        if (Matches.Count == 0) return;
        int next = CurrentMatch is null ? 0 : Matches.IndexOf(CurrentMatch) + 1;
        CurrentMatch = Matches[next % Matches.Count];
    }

    [RelayCommand]
    private void TogglePreview()
    {
        IsPreviewVisible = !IsPreviewVisible;
        if (IsPreviewVisible) MarkSelectionExplicit();
    }

    partial void OnIsPreviewVisibleChanged(bool value)
    {
        // Keep the source while hidden so reopening the same file preserves Find.
        if (value) DocumentResult = SelectedResult;
        else
        {
            _previewCts?.Cancel();
            IsContextVisible = false;
        }
    }

    // The file viewer loads the document itself. Only read surrounding text
    // separately when the user asks for the selectable context view.
    partial void OnIsContextVisibleChanged(bool value)
    {
        if (value && !_changingPreviewSelection && SelectedResult is { } file)
            _ = LoadPreviewAsync(file);
        else if (!value)
            _previewCts?.Cancel();
    }

    public string ShortcutHint => string.Join(" · ", new[]
    {
        ShortcutLabel(QuickSearchShortcutAction.OpenSelectedResult, "opens"),
        ShortcutLabel(QuickSearchShortcutAction.RevealSelectedResult, "shows in folder"),
        ShortcutLabel(QuickSearchShortcutAction.CopySelectedResultPath, "copies the path")
    }.Where(label => label.Length > 0));

    public string PreviewShortcutHint => ShortcutLabel(QuickSearchShortcutAction.PreviewSelectedResult, "preview") is { Length: > 0 } hint
        ? hint : "Preview";

    private string ShortcutLabel(QuickSearchShortcutAction action, string description)
    {
        var key = GetShortcut(action);
        var option = ApplicationSettingsViewModel.QuickSearchShortcutOptions.FirstOrDefault(o => o.Value == key);
        return option is null || key == AppShortcutGesture.Disabled ? "" : $"{option.DisplayName} {description}";
    }
}
