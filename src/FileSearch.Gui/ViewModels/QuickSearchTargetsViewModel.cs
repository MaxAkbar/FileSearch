using CommunityToolkit.Mvvm.ComponentModel;
using FileSearch.Core.Engine;
using FileSearch.Gui.Settings;

namespace FileSearch.Gui.ViewModels;

/// <summary>The Quick Search popup and Settings edit the same saved choices.</summary>
public sealed class QuickSearchTargetsViewModel(ISettingsService settings) : ObservableObject
{
    public event Action? SelectionChanged;

    public bool MetadataOnly { get; private set; }

    // A contents-only preference needs a temporary fallback in the machine scope.
    // Switching back without editing the choices restores the saved preference.
    private bool UseDefaultNames => !Contents && !settings.Current.QuickSearchIncludeFileNames &&
        !settings.Current.QuickSearchIncludeFolderNames;

    public bool Contents
    {
        get => !MetadataOnly && settings.Current.QuickSearchIncludeContent;
        set
        {
            if (CanChangeContents && value != Contents) Save(value, FileNames, FolderNames);
        }
    }

    public bool FileNames
    {
        get => settings.Current.QuickSearchIncludeFileNames || UseDefaultNames;
        set
        {
            if (CanChangeFileNames && value != FileNames) Save(Contents, value, FolderNames);
        }
    }

    public bool FolderNames
    {
        get => settings.Current.QuickSearchIncludeFolderNames || UseDefaultNames;
        set
        {
            if (CanChangeFolderNames && value != FolderNames) Save(Contents, FileNames, value);
        }
    }

    public bool CanChangeContents => !MetadataOnly && (FileNames || FolderNames);
    public bool CanChangeFileNames => Contents || FolderNames;
    public bool CanChangeFolderNames => Contents || FileNames;

    public string Caption => Presentation.Caption;
    public string Placeholder => Presentation.Placeholder;

    private (string Caption, string Placeholder) Presentation => (Contents, FileNames, FolderNames) switch
    {
        (true, true, true) => ("All", "Search contents, file names and folder names"),
        (true, false, false) => ("Contents only", "Search text inside files"),
        (false, true, true) => ("Names only", "Search file and folder names"),
        (false, true, false) => ("File names", "Search file names"),
        (false, false, true) => ("Folder names", "Search folder names"),
        (true, true, false) => ("Text + files", "Search contents and file names"),
        _ => ("Text + folders", "Search contents and folder names")
    };

    public IReadOnlyList<SearchTarget> Selected
    {
        get
        {
            var targets = new List<SearchTarget>(3);
            if (Contents) targets.Add(SearchTarget.Content);
            if (FileNames) targets.Add(SearchTarget.FileNames);
            if (FolderNames) targets.Add(SearchTarget.FolderNames);
            return targets;
        }
    }

    public void Refresh(bool metadataOnly = false)
    {
        MetadataOnly = metadataOnly;
        OnPropertyChanged(string.Empty);
    }

    private void Save(bool contents, bool fileNames, bool folderNames)
    {
        settings.Update(current =>
        {
            if (!MetadataOnly) current.QuickSearchIncludeContent = contents;
            current.QuickSearchIncludeFileNames = fileNames;
            current.QuickSearchIncludeFolderNames = folderNames;
        });
        OnPropertyChanged(string.Empty);
        SelectionChanged?.Invoke();
    }
}
