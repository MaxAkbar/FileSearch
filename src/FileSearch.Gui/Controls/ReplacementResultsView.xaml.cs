namespace FileSearch.Gui.Controls;

public partial class ReplacementResultsView : System.Windows.Controls.UserControl
{
    public ReplacementResultsView()
    {
        InitializeComponent();
        ReplacementGrid.SelectionChanged += (_, _) =>
        {
            ComparisonScroll.ScrollToTop();
            if (ReplacementGrid.SelectedItem is { } item)
                ReplacementGrid.ScrollIntoView(item);
        };
    }
}
