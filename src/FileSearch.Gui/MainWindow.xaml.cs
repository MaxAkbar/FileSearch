using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using FileSearch.Gui.Controls;
using FileSearch.Gui.Settings;
using FileSearch.Gui.ViewModels;

namespace FileSearch.Gui;

public partial class MainWindow : Window
{
    private System.Windows.Point _resultsDragStartPoint;
    private FrameworkElement _activeSidebarSection;

    public MainWindow()
    {
        InitializeComponent();
        _activeSidebarSection = FoldersSection;
        DataContextChanged += OnDataContextChanged;
        PreviewKeyDown += OnMainWindowPreviewKeyDown;
        // Align the card's right edge to the button, allowing for its 12px shadow.
        SearchOptionsPopup.CustomPopupPlacementCallback = (popup, target, _) =>
            [new CustomPopupPlacement(new System.Windows.Point(target.Width - popup.Width + 12, target.Height - 8), PopupPrimaryAxis.Horizontal)];
        ShellRoot.SizeChanged += (_, _) => UpdateSidebarBounds();
        SidebarSplitter.IsVisibleChanged += (_, _) => UpdateSidebarBounds();
        ResultsArea.SizeChanged += OnResultsAreaSizeChanged;
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is App app)
            app.RequestExit();
        else
            Close();
    }

    private void OnAboutClick(object sender, RoutedEventArgs e)
    {
        var aboutWindow = new AboutWindow
        {
            Owner = this,
        };

        aboutWindow.ShowDialog();
    }

    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        var helpPath = Path.Combine(AppContext.BaseDirectory, "Help", "index.html");
        if (!File.Exists(helpPath))
        {
            System.Windows.MessageBox.Show(
                this,
                $"The FileSearch help files could not be found.\n\nExpected location:\n{helpPath}",
                "FileSearch Help",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        try
        {
            var helpWindow = new HelpWindow(helpPath)
            {
                Owner = this,
            };

            helpWindow.ShowDialog();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                this,
                $"The FileSearch help files could not be opened.\n\n{ex.Message}",
                "FileSearch Help",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        viewModel.Settings.RefreshQuickIndexedLocationsCommand.Execute(null);
        var window = new SettingsWindow
        {
            Owner = this,
            DataContext = viewModel.Settings,
        };

        window.ShowDialog();
    }

    private void OnCopyMenuButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private void OnResultActionsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not DependencyObject source ||
            ItemsControl.ContainerFromElement(ResultsList, source) is not ListBoxItem { ContextMenu: { } menu } row) return;
        menu.PlacementTarget = row;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OnPreviewMatchSelected(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel model && e.AddedItems.Count == 1 &&
            e.AddedItems[0] is PreviewLineViewModel { IsHit: true } line)
            model.Search.CurrentPreviewLine = line;
    }

    private void OnExportMenuButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnAddScopeClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        var scopeWindow = new ScopeWindow(viewModel.Search.FileNamePattern)
        {
            Owner = this,
        };

        if (scopeWindow.ShowDialog() == true)
            viewModel.History.SaveCustomScope(scopeWindow.ScopeName, scopeWindow.FileNamePattern);
    }

    private void OnRegexTesterClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        var window = new RegexTesterWindow
        {
            Owner = this,
            DataContext = new RegexTesterViewModel(
                viewModel.Search.QueryText,
                viewModel.Search.MatchCase,
                viewModel.Search.PreviewContent),
        };

        window.ShowDialog();
    }

    private void OnManageIndexesClick(object sender, RoutedEventArgs e)
    {
        var window = new IndexedLocationsWindow
        {
            Owner = this,
            DataContext = DataContext,
        };

        window.ShowDialog();
    }

    private void OnWorkflowsClick(object sender, RoutedEventArgs e)
    {
        var window = new WorkflowsWindow
        {
            Owner = this,
            DataContext = DataContext,
        };

        window.ShowDialog();
    }

    // Rows inside a search-bar/toolbar dropdown act like menu items: any
    // button click closes the dropdown (its toggle travels in Tag).
    private void OnDropdownItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToggleButton toggle })
            toggle.IsChecked = false;
    }

    private void OnIndexedScopeClick(object sender, RoutedEventArgs e) => FolderMenuButton.IsChecked = true;

    private void OnFolderMenuOpened(object sender, EventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.Search.RefreshLocationSelections();
        MainLocationScope.Focus();
    }

    private void OnSearchOptionsOpened(object sender, EventArgs e)
    {
        var buttonBottom = SearchOptionsButton.TranslatePoint(new System.Windows.Point(0, SearchOptionsButton.ActualHeight), ShellRoot).Y;
        SearchOptions.MaxHeight = Math.Max(0, ShellRoot.ActualHeight - buttonBottom);
        SearchOptions.OptionsScroll.ScrollToTop();
        SearchOptions.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnSearchOptionsKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (DataContext is not MainViewModel model) return;
        if (e.Key == Key.Escape)
        {
            model.Search.HideSearchOptionsCommand.Execute(null);
            SearchOptionsButton.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Control)
        {
            // Commit edits that update on focus loss before building the request.
            SearchOptions.StartSearch.Focus();
            ExecuteCommand(model.ActiveStartCommand);
            e.Handled = true;
        }
    }

    private void OnFolderMenuKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape && !(e.Key == Key.Enter && MainLocationScope.IsKeyboardFocusWithin))
            return;
        FolderMenuButton.IsChecked = false;
        FolderMenuButton.Focus();
        e.Handled = true;
    }

    private void OnSearchFieldSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        FolderColumn.SetResourceReference(ColumnDefinition.WidthProperty, "AppDensity.FolderColumnWidth");
        QueryColumn.ClearValue(ColumnDefinition.WidthProperty);
        e.Handled = true;
    }

    private void OnRailSectionToggled(object sender, RoutedEventArgs e)
    {
        // A visibility change (including the title-bar toggle) also updates the
        // button via its binding. Only act on toggles initiated on the rail.
        if (DataContext is not MainViewModel viewModel ||
            e.OriginalSource is not ToggleButton { CommandParameter: FrameworkElement section } button ||
            button.IsChecked == section.IsVisible)
            return;

        if (button.IsChecked == false)
        {
            viewModel.Settings.IsSidebarCollapsed = true;
            return;
        }

        if (_activeSidebarSection != section)
        {
            _activeSidebarSection.Visibility = Visibility.Collapsed;
            _activeSidebarSection = section;
            section.Visibility = Visibility.Visible;
        }
        viewModel.ExpandSidebarCommand.Execute(null);
    }

    private void OnSidebarPageChanged(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Parent: DockPanel pane })
            pane.Children.OfType<ScrollViewer>().FirstOrDefault()?.ScrollToTop();
    }

    private void UpdateSidebarBounds()
    {
        // Limit only the layout bounds so WPF retains the chosen width across
        // a collapse or a temporary reduction in the window size.
        const double minimumSearchArea = 810;
        var available = ShellRoot.ActualWidth - RailColumn.Width.Value - SidebarSplitter.Width - minimumSearchArea;
        SidebarColumn.MinWidth = SidebarSplitter.IsVisible ? 220 : 0;
        SidebarColumn.MaxWidth = SidebarSplitter.IsVisible ? Math.Clamp(available, 220, 440) : 0;
    }

    private void ResetSidebarWidth() =>
        SidebarColumn.SetResourceReference(ColumnDefinition.WidthProperty, "AppDensity.SidebarColumnWidth");

    internal void ResetPaneWidths()
    {
        ResetSidebarWidth();
        if (DataContext is MainViewModel model) model.Search.PreviewPaneWidth = 0;
    }

    private void OnSidebarSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ResetSidebarWidth();
        e.Handled = true;
    }

    // Preview code view: double-click opens the file at that line.
    private void OnPreviewLineDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not MainViewModel { Search.SelectedFile: { } file } ||
            e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(PreviewLinesList, source) is not ListBoxItem { DataContext: PreviewLineViewModel line } ||
            line.IsGap)
        {
            return;
        }

        _ = file.OpenAtLineAsync(line.LineNumber);
        e.Handled = true;
    }

    // Ctrl+C in the code view copies the selected lines' text.
    private void OnPreviewLinesCopy(object sender, ExecutedRoutedEventArgs e)
    {
        var lines = PreviewLinesList.SelectedItems
            .OfType<PreviewLineViewModel>()
            .Where(line => !line.IsGap)
            .OrderBy(line => PreviewLinesList.Items.IndexOf(line))
            .Select(line => line.Text)
            .ToList();
        if (lines.Count == 0)
            return;

        System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, lines));
        e.Handled = true;
    }

    // Keep the navigator's current match in view, with a little context above it.
    private void ScrollPreviewToCurrentLine(SearchViewModel search)
    {
        if (search.CurrentPreviewLine is not { } line)
            return;

        // Keep keyboard navigation and the clicked passage in sync. Preserve
        // extended selections when copying multiple lines.
        if (PreviewLinesList.SelectedItems.Count == 1 && PreviewLinesList.Items.Contains(line))
            PreviewLinesList.SelectedItem = line;
        var index = PreviewLinesList.Items.IndexOf(line);
        if (index < 0)
            return;

        PreviewLinesList.Dispatcher.BeginInvoke(() =>
        {
            if (FindDescendant<ScrollViewer>(PreviewLinesList) is { CanContentScroll: true } scroller)
                scroller.ScrollToVerticalOffset(Math.Max(0, index - 3));
            else
                PreviewLinesList.ScrollIntoView(line);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            if (FindDescendant<T>(child) is { } nested)
                return nested;
        }

        return null;
    }

    private void OnResultCardDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: FileResultViewModel file })
        {
            file.OpenCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnMainWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // Let the options form and its date pickers handle keys before window shortcuts.
        if (SearchOptionsPopup.IsOpen && SearchOptions.IsKeyboardFocusWithin)
            return;
        if (DatabasePreviewControl.TryRouteFindKey(e.OriginalSource, e.Key, Keyboard.Modifiers, out bool localHandled))
        { e.Handled = localHandled; return; }
        if (FileDocumentPreview.TryRoutePreviewFindKey(e.OriginalSource, e.Key, Keyboard.Modifiers, out bool previewHandled))
        { e.Handled = previewHandled; return; }
        if (DataContext is not MainViewModel viewModel)
            return;

        if (viewModel.Replacement?.IsOpen == true && e.Key == Key.Return &&
            Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Control)
        {
            // Enter during review must not apply a batch or reset the checked items.
            if (IsWithin<ReplacementResultsView>(e.OriginalSource))
            {
                e.Handled = true;
                return;
            }
            if (e.OriginalSource is DependencyObject source && ReplacementBar.IsAncestorOf(source))
            {
                ExecuteCommand(viewModel.Replacement.PreviewCommand);
                e.Handled = true;
                return;
            }
            if (e.OriginalSource == QueryBox && Keyboard.Modifiers == ModifierKeys.None)
            {
                ExecuteCommand(viewModel.ActiveStartCommand);
                e.Handled = true;
                return;
            }
        }

        // "/" jumps to the search box unless the user is already typing in a text input.
        if (e.Key is Key.OemQuestion or Key.Divide &&
            Keyboard.Modifiers == ModifierKeys.None &&
            e.OriginalSource is not System.Windows.Controls.Primitives.TextBoxBase &&
            e.OriginalSource is not System.Windows.Controls.PasswordBox)
        {
            QueryBox.Focus();
            QueryBox.SelectAll();
            e.Handled = true;
            return;
        }

        foreach (var shortcut in viewModel.Settings.ShortcutBindings)
        {
            if (!MatchesShortcut(shortcut.Gesture, e))
                continue;

            if (ShouldIgnoreShortcut(shortcut.Action, shortcut.Gesture, e.OriginalSource))
                return;

            if (RequiresResultsFocus(shortcut.Action, shortcut.Gesture) && !ResultsList.IsKeyboardFocusWithin)
                return;

            if (!TryExecuteShortcut(shortcut.Action, viewModel))
                return;

            e.Handled = true;
            return;
        }
    }

    private bool TryExecuteShortcut(AppShortcutAction action, MainViewModel viewModel)
    {
        var search = viewModel.Search;
        var file = search.SelectedFile;

        switch (action)
        {
            case AppShortcutAction.FindAndReplace:
                if (viewModel.Replacement is null || !ExecuteCommand(viewModel.Replacement.ToggleCommand)) return false;
                QueryBox.Focus(); QueryBox.SelectAll();
                return true;
            case AppShortcutAction.FocusQuery:
                QueryBox.Focus();
                QueryBox.SelectAll();
                return true;

            case AppShortcutAction.FocusFolder:
                if (!search.IsFolderLocationScope)
                {
                    FolderMenuButton.IsChecked = true;
                    return true;
                }
                SearchPathBox.Focus();
                SearchPathBox.SelectAll();
                return true;

            case AppShortcutAction.StartSearch:
                return ExecuteCommand(viewModel.ActiveStartCommand);

            case AppShortcutAction.CancelSearch:
                return ExecuteCommand(viewModel.ActiveCancelCommand);

            case AppShortcutAction.FocusResults:
                search.SelectedFile ??= search.FilesView.Cast<FileResultViewModel>().FirstOrDefault();
                ResultsList.Focus();
                if (search.SelectedFile is not null)
                    ResultsList.ScrollIntoView(search.SelectedFile);
                return true;

            case AppShortcutAction.TogglePreviewPane:
                return ExecuteCommand(search.TogglePreviewPaneCommand);

            case AppShortcutAction.OpenSelectedResult:
                return file is not null && ExecuteCommand(file.OpenCommand);

            case AppShortcutAction.RevealSelectedResult:
                return file is not null && ExecuteCommand(file.RevealInExplorerCommand);

            case AppShortcutAction.CopySelectedResultPath:
                return file is not null && ExecuteCommand(file.CopyPathCommand);

            case AppShortcutAction.PinSelectedResult:
                return file is not null && ExecuteCommand(search.TogglePinResultCommand, file);

            case AppShortcutAction.FavoriteSelectedResult:
                return file is not null && ExecuteCommand(search.ToggleFavoriteResultCommand, file);

            case AppShortcutAction.RenameSelectedResult:
                return file is not null && ExecuteCommand(search.RenameResultCommand, file);

            case AppShortcutAction.DeleteSelectedResult:
                return file is not null && ExecuteCommand(search.DeleteResultCommand, file);

            case AppShortcutAction.SaveWorkspace:
                return ExecuteCommand(search.SaveWorkspaceCommand);

            case AppShortcutAction.ClearResultFacets:
                return ExecuteCommand(search.ClearResultFacetsCommand);

            default:
                return false;
        }
    }

    private static bool ExecuteCommand(ICommand command, object? parameter = null)
    {
        if (!command.CanExecute(parameter))
            return false;

        command.Execute(parameter);
        return true;
    }

    private static bool MatchesShortcut(AppShortcutGesture gesture, System.Windows.Input.KeyEventArgs e)
    {
        var key = NormalizeKey(e);
        var modifiers = Keyboard.Modifiers;

        return gesture switch
        {
            AppShortcutGesture.CtrlF => modifiers == ModifierKeys.Control && key == Key.F,
            AppShortcutGesture.CtrlH => modifiers == ModifierKeys.Control && key == Key.H,
            AppShortcutGesture.CtrlL => modifiers == ModifierKeys.Control && key == Key.L,
            AppShortcutGesture.CtrlEnter => modifiers == ModifierKeys.Control && key == Key.Return,
            AppShortcutGesture.Escape => modifiers == ModifierKeys.None && key == Key.Escape,
            AppShortcutGesture.CtrlR => modifiers == ModifierKeys.Control && key == Key.R,
            AppShortcutGesture.F8 => modifiers == ModifierKeys.None && key == Key.F8,
            AppShortcutGesture.Enter => modifiers == ModifierKeys.None && key == Key.Return,
            AppShortcutGesture.CtrlO => modifiers == ModifierKeys.Control && key == Key.O,
            AppShortcutGesture.CtrlE => modifiers == ModifierKeys.Control && key == Key.E,
            AppShortcutGesture.CtrlShiftC => modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.C,
            AppShortcutGesture.CtrlP => modifiers == ModifierKeys.Control && key == Key.P,
            AppShortcutGesture.CtrlShiftS => modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.S,
            AppShortcutGesture.F2 => modifiers == ModifierKeys.None && key == Key.F2,
            AppShortcutGesture.Delete => modifiers == ModifierKeys.None && key == Key.Delete,
            AppShortcutGesture.CtrlShiftW => modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.W,
            AppShortcutGesture.CtrlShiftBackspace => modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.Back,
            _ => false,
        };
    }

    private static Key NormalizeKey(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.System)
            return e.SystemKey;

        if (e.Key == Key.ImeProcessed)
            return e.ImeProcessedKey;

        return e.Key;
    }

    private static bool ShouldIgnoreShortcut(AppShortcutAction action, AppShortcutGesture gesture, object? source)
    {
        if (action == AppShortcutAction.CancelSearch || GestureHasModifiers(gesture))
            return false;

        return IsWithin<System.Windows.Controls.Primitives.TextBoxBase>(source)
            || IsWithin<PasswordBox>(source)
            || IsWithin<System.Windows.Controls.ComboBox>(source);
    }

    private static bool RequiresResultsFocus(AppShortcutAction action, AppShortcutGesture gesture) =>
        !GestureHasModifiers(gesture)
        && action is AppShortcutAction.OpenSelectedResult
            or AppShortcutAction.RenameSelectedResult
            or AppShortcutAction.DeleteSelectedResult;

    private static bool GestureHasModifiers(AppShortcutGesture gesture) =>
        gesture is AppShortcutGesture.CtrlF
            or AppShortcutGesture.CtrlH
            or AppShortcutGesture.CtrlL
            or AppShortcutGesture.CtrlEnter
            or AppShortcutGesture.CtrlR
            or AppShortcutGesture.CtrlO
            or AppShortcutGesture.CtrlE
            or AppShortcutGesture.CtrlShiftC
            or AppShortcutGesture.CtrlP
            or AppShortcutGesture.CtrlShiftS
            or AppShortcutGesture.CtrlShiftW
            or AppShortcutGesture.CtrlShiftBackspace;

    private static bool IsWithin<T>(object? source)
        where T : DependencyObject
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is T)
                return true;

            current = GetParent(current);
        }

        return false;
    }

    private static DependencyObject? GetParent(DependencyObject source)
    {
        try
        {
            var visualParent = VisualTreeHelper.GetParent(source);
            if (visualParent is not null)
                return visualParent;
        }
        catch (InvalidOperationException)
        {
        }
        catch (ArgumentException)
        {
        }

        if (source is FrameworkElement element)
            return element.Parent;

        if (source is FrameworkContentElement contentElement)
            return contentElement.Parent;

        return null;
    }

    private void OnResultsPreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _resultsDragStartPoint = e.GetPosition(ResultsList);
            return;
        }

        // The list's own scrollbars tunnel through this handler too; starting
        // an OLE drag would steal the mouse capture from the thumb and freeze
        // it mid-drag.
        if (IsWithin<System.Windows.Controls.Primitives.ScrollBar>(e.OriginalSource))
            return;

        var current = e.GetPosition(ResultsList);
        if (Math.Abs(current.X - _resultsDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _resultsDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        if (ResultsList.SelectedItem is not FileResultViewModel file || file.IsStoreMessage)
            return;

        var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { file.FullPath });
        System.Windows.DragDrop.DoDragDrop(ResultsList, data, System.Windows.DragDropEffects.Copy);
    }

    private void OnPreviewSplitterDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || !viewModel.Search.IsPreviewPaneVisible)
            return;

        var availableWidth = GetAvailablePreviewPaneWidth();
        var minimumWidth = Math.Min(SearchViewModel.MinimumPreviewPaneWidth, availableWidth);

        viewModel.Search.PreviewPaneWidth = Math.Clamp(
            PreviewColumn.ActualWidth - e.HorizontalChange,
            minimumWidth,
            availableWidth);

        e.Handled = true;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel oldViewModel)
            oldViewModel.Search.PropertyChanged -= OnSearchPropertyChanged;

        if (e.NewValue is MainViewModel newViewModel)
        {
            newViewModel.Search.PropertyChanged += OnSearchPropertyChanged;
            UpdatePreviewColumn(newViewModel.Search);
        }
    }

    private void OnSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not SearchViewModel search)
            return;

        if (e.PropertyName is nameof(SearchViewModel.IsPreviewPaneVisible) or nameof(SearchViewModel.PreviewPaneWidth))
            UpdatePreviewColumn(search);
        else if (e.PropertyName == nameof(SearchViewModel.CurrentPreviewLine))
            ScrollPreviewToCurrentLine(search);
        else if (e.PropertyName == nameof(SearchViewModel.RunState) &&
                 search.RunState is SearchRunState.Finished or SearchRunState.Partial or SearchRunState.Stopped &&
                 search.IsPreviewPaneVisible && !search.IsReplacementBusy && search.SelectedFile is null)
            search.SelectedFile = search.FilesView.Cast<FileResultViewModel>().FirstOrDefault();
    }

    private void OnMatchNavigationSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Wrap the entire navigator, keeping both tab headings on one line.
        if (sender is DockPanel { Children.Count: > 0 } panel)
            DockPanel.SetDock(panel.Children[0], e.NewSize.Width < 310 ? Dock.Bottom : Dock.Right);
    }

    private void OnPreviewActionsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        bool compact = width < 550;
        Grid.SetColumnSpan(PreviewIdentity, compact ? 2 : 1);
        Grid.SetRow(PreviewActions, compact ? 1 : 0);
        Grid.SetColumn(PreviewActions, compact ? 0 : 1);
        Grid.SetColumnSpan(PreviewActions, compact ? 2 : 1);

        // Keep both open actions labeled even at the minimum preview width.
        PreviewCopyLabel.Visibility = PreviewFolderLabel.Visibility = width < 410 ? Visibility.Collapsed : Visibility.Visible;
        PreviewCopyIcon.Visibility = PreviewFolderIcon.Visibility = width < 410 ? Visibility.Visible : Visibility.Collapsed;
        PreviewDefaultAppButton.Content = width < 350 ? "Default app" : "Open in default app";
    }

    private void OnPreviewSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel model) model.Search.PreviewPaneWidth = 0;
        e.Handled = true;
    }

    private void OnResultsAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            UpdatePreviewColumn(viewModel.Search);
    }

    private void UpdatePreviewColumn(SearchViewModel search)
    {
        if (!search.IsPreviewPaneVisible)
        {
            PreviewColumn.MinWidth = 0;
            PreviewColumn.MaxWidth = 0;
            PreviewColumn.Width = new GridLength(0);
            return;
        }

        var availableWidth = GetAvailablePreviewPaneWidth();
        var minimumWidth = Math.Min(SearchViewModel.MinimumPreviewPaneWidth, availableWidth);
        var preferred = search.PreviewPaneWidth > 0 ? search.PreviewPaneWidth : ResultsArea.ActualWidth * 1.12 / 2.12;
        var width = Math.Clamp(preferred, minimumWidth, availableWidth);

        PreviewColumn.MinWidth = minimumWidth;
        PreviewColumn.MaxWidth = availableWidth;
        PreviewColumn.Width = new GridLength(width);
    }

    private double GetAvailablePreviewPaneWidth()
    {
        if (ResultsArea.ActualWidth <= 0)
            return SearchViewModel.MaximumPreviewPaneWidth;

        var available = ResultsArea.ActualWidth
            - ContentColumn.MinWidth
            - PreviewSplitterColumn.ActualWidth;

        return Math.Clamp(available, 0, SearchViewModel.MaximumPreviewPaneWidth);
    }
}
