using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FileSearch.Core.Engine;
using FileSearch.Core.Extractors;
using FileSearch.Core.Queries;
using FileSearch.Gui;
using FileSearch.Gui.Settings;
using FileSearch.Gui.Tests;
using FileSearch.Gui.ViewModels;

// Exercise the live name walk and a repeatable burst of hits on one file.
// Keep the same window and preview pane open between queries, as when typing.
internal static class QuickStreamingBaseline
{
    public static async Task RunAsync(string output)
    {
        string root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "quick-stream-fixtures");
        Directory.CreateDirectory(root);
        for (int i = 0; i < 80; i++)
            File.WriteAllText(Path.Combine(root, $"needle-{i:00}.txt"), "needle");
        for (int i = 0; i < 1800; i++)
            Directory.CreateDirectory(Path.Combine(root, $"branch-{i:0000}"));
        string path = Path.Combine(root, "matches.txt");
        File.WriteAllLines(path, Enumerable.Repeat("needle", 500));
        var settings = new FakeSettingsService();
        settings.Current.QuickSearchLastScope = settings.Current.QuickSearchDefaultScope = QuickSearchScopeKind.CurrentFolder;
        settings.Current.QuickSearchFolderPath = root;
        var status = new StatusBarViewModel();
        var history = new HistoryViewModel(settings, new ApplicationSettingsViewModel(settings, status), status);
        var source = new BurstSearcher(path);
        var preview = new FakePreviewService();
        var launcher = new FakeFileLauncher();
        using var main = new SearchViewModel(source, new ExtractorRegistry([]), new QueryFactory(), preview,
            launcher, settings, new FakeFileTypeOptionsStore(), new FakeFolderPicker(), history, status);
        using var quick = new QuickSearchViewModel(source, new QueryFactory(), preview, launcher, settings, main, new FakeFolderPicker());
        var window = new QuickSearchWindow { DataContext = quick, Width = 900, Height = 650, ShowActivated = false,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000 };
        var rows = new List<object>();
        try
        {
            window.Show();
            quick.PrepareForShow();
            var list = (ListBox)window.FindName("ResultsList");
            foreach (bool names in new[] { true, false })
            {
                quick.QuickSearchTargets.Contents = !names;
                quick.QuickSearchTargets.FileNames = names;
                quick.QuickSearchTargets.FolderNames = false;
                for (int repeat = 0; repeat < 6; repeat++)
                {
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    double? firstMs = null, pageMs = null;
                    var clock = Stopwatch.StartNew();
                    quick.SearchText = "needle";
                    do
                    {
                        await Task.Delay(5);
                        window.UpdateLayout();
                        if (list.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem { IsVisible: true })
                            firstMs ??= clock.Elapsed.TotalMilliseconds;
                        if (names && list.ItemContainerGenerator.ContainerFromIndex(5) is ListBoxItem { IsVisible: true })
                            pageMs ??= clock.Elapsed.TotalMilliseconds;
                        if (clock.Elapsed.TotalSeconds > 10) throw new TimeoutException(quick.StatusText);
                    } while (quick.IsSearching || quick.Results.Count == 0);
                    double elapsedMs = clock.Elapsed.TotalMilliseconds;
                    int hits = quick.Results.Sum(row => row.HitCount);
                    if (firstMs is null || (names ? pageMs is null || hits != 80 : hits != 500 || quick.Matches.Count != 500))
                        throw new InvalidOperationException($"Incomplete Quick Search results: {quick.StatusText}");
                    string mode = names ? "folder" : "content";
                    rows.Add(new { mode, repeat, firstMs, pageMs, elapsedMs, hits });
                    Console.WriteLine($"{mode} {repeat}: first={firstMs:F1}ms six={pageMs:F1}ms finished={elapsedMs:F1}ms");
                    quick.SearchText = "";
                }
            }
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { window.Close(); }
    }

    private sealed class BurstSearcher(string path) : ISearcher
    {
        public async IAsyncEnumerable<Hit> SearchAsync(SearchRequest request, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            for (int i = 1; i <= 500; i++)
            {
                token.ThrowIfCancellationRequested();
                yield return new Hit(path, i, "needle", [new(0, 6)]);
            }
        }
    }
}
