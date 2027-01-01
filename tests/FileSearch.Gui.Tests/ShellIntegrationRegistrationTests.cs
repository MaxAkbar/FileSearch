using System.Xml.Linq;
using FileSearch.Gui.Services;

namespace FileSearch.Gui.Tests;

public sealed class ShellIntegrationRegistrationTests
{
    [Fact]
    public void BuildFolderItemCommand_QuotesExecutableAndFolderArgument()
    {
        const string executable = @"C:\Program Files\FileSearch\FileSearch.Gui.exe";

        var command = ShellIntegrationRegistration.BuildFolderItemCommand(executable);

        Assert.Equal(@"""C:\Program Files\FileSearch\FileSearch.Gui.exe"" ""%1""", command);
    }

    [Fact]
    public void BuildFolderBackgroundCommand_QuotesExecutableAndBackgroundArgument()
    {
        const string executable = @"C:\Program Files\FileSearch\FileSearch.Gui.exe";

        var command = ShellIntegrationRegistration.BuildFolderBackgroundCommand(executable);

        Assert.Equal(@"""C:\Program Files\FileSearch\FileSearch.Gui.exe"" ""%V""", command);
    }

    [Fact]
    public void BuildVerbRegistrations_TargetsFolderAndBackgroundKeys()
    {
        const string executable = @"C:\FileSearch\FileSearch.Gui.exe";

        var registrations = ShellIntegrationRegistration.BuildVerbRegistrations(executable);

        Assert.Collection(
            registrations,
            folder =>
            {
                Assert.Equal(@"Software\Classes\Directory\shell\FileSearch", folder.ShellKeyPath);
                Assert.Equal(@"""C:\FileSearch\FileSearch.Gui.exe"" ""%1""", folder.Command);
            },
            background =>
            {
                Assert.Equal(@"Software\Classes\Directory\Background\shell\FileSearch", background.ShellKeyPath);
                Assert.Equal(@"""C:\FileSearch\FileSearch.Gui.exe"" ""%V""", background.Command);
            });
    }

    [Fact]
    public void MenuText_IsStableExplorerLabel()
    {
        Assert.Equal("Search with FileSearch", ShellIntegrationRegistration.MenuText);
    }

    [Fact]
    public void FileSearchStartupUsesItsOwnEntryAndQuotesTheTrayCommand()
    {
        const string executable = @"C:\Program Files\FileSearch\FileSearch.Gui.exe";
        Assert.Equal(@"""C:\Program Files\FileSearch\FileSearch.Gui.exe"" --tray",
            StartupRegistration.BuildTrayStartupCommand(executable));
        Assert.NotEqual(StartupRegistration.ValueName, StartupRegistration.FileSearchValueName);
    }

    [Fact]
    public void PackagedFileSearchStartupIsOptInAndUsesTheTrayCommand()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "FileSearch.slnx")))
            root = root.Parent;
        Assert.NotNull(root);

        var manifest = XDocument.Load(Path.Combine(root.FullName, "packaging", "AppxManifest.template.xml"));
        XNamespace uap5 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/5";
        XNamespace uap10 = "http://schemas.microsoft.com/appx/manifest/uap/windows10/10";
        var extension = Assert.Single(manifest.Descendants(uap5 + "Extension"),
            e => (string?)e.Attribute("Category") == "windows.startupTask");
        Assert.Equal("FileSearch.Gui.exe", (string?)extension.Attribute("Executable"));
        Assert.Equal(StartupRegistration.TrayArgument, (string?)extension.Attribute(uap10 + "Parameters"));
        var task = Assert.Single(extension.Elements(uap5 + "StartupTask"));
        Assert.Equal(StartupRegistration.FileSearchTaskId, (string?)task.Attribute("TaskId"));
        Assert.Equal("false", (string?)task.Attribute("Enabled"));
    }

    [Fact]
    public void BuildBackgroundStartupCommand_QuotesExecutableAndBackgroundArgument()
    {
        const string executable = @"C:\Program Files\FileSearch\FileSearch.Indexer.exe";

        var command = StartupRegistration.BuildBackgroundStartupCommand(executable);

        Assert.Equal(@"""C:\Program Files\FileSearch\FileSearch.Indexer.exe"" --background", command);
    }

    [Fact]
    public void IsExpectedBackgroundStartupCommand_MatchesExpectedRunCommand()
    {
        const string executable = @"C:\Program Files\FileSearch\FileSearch.Indexer.exe";
        var command = StartupRegistration.BuildBackgroundStartupCommand(executable);

        Assert.True(StartupRegistration.IsExpectedBackgroundStartupCommand(command, executable));
        Assert.False(StartupRegistration.IsExpectedBackgroundStartupCommand(@"""C:\Other\FileSearch.Indexer.exe"" --background", executable));
    }

    [Fact]
    public void BackgroundIndexerPathResolver_UsesSiblingIndexerWhenPresent()
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "filesearch-indexer-resolver-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDirectory);
        var indexerPath = Path.Combine(baseDirectory, "FileSearch.Indexer.exe");
        File.WriteAllText(indexerPath, string.Empty);

        try
        {
            Assert.Equal(indexerPath, BackgroundIndexerProcessService.ResolveDefaultExecutablePath(baseDirectory));
        }
        finally
        {
            Directory.Delete(baseDirectory, recursive: true);
        }
    }

    [Fact]
    public void StartupRegistrationConstants_TargetCurrentUserRunValue()
    {
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", StartupRegistration.RunKeyPath);
        Assert.Equal("FileSearch", StartupRegistration.ValueName);
    }
}
