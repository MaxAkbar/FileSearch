using System;
using System.Collections.Generic;
using FileSearch.Core.Queries;
using FileSearch.Core.Walker;

namespace FileSearch.Core.Engine;

public enum SearchTarget
{
    Content,
    FileNames,
    FolderNames,
    FileAndFolderNames,
}

public sealed record SearchRequest(
    Query Expression,
    IReadOnlyList<string> Roots,
    WalkerOptions WalkerOptions,
    Action<SearchProgress>? Progress = null,
    bool UseIndex = false,
    Action<string>? Status = null,
    string? RawQuery = null,
    QueryMode? Mode = null,
    SearchTarget SearchTarget = SearchTarget.Content,
    SemanticSearchOptions? SemanticOptions = null,
    bool MatchFilePaths = false)
{
    /// <summary>Allow a content search to also return files matched only by name or path.</summary>
    public bool IncludeFileMetadataMatches { get; init; } = true;
}
