using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using FileSearch.Core.Engine;
using FileSearch.Core.Queries;
using FileSearch.Gui.ViewModels;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace FileSearch.Gui.Highlighting;

/// <summary>
/// Attached behavior that renders a <see cref="Hit"/>'s line content into a
/// <see cref="TextBlock"/>, wrapping each <see cref="MatchSpan"/> in a
/// highlighted <see cref="Run"/>. Set <c>HitHighlight.Hit="{Binding}"</c> on a
/// TextBlock whose data context is a <see cref="Hit"/>.
/// </summary>
public static class HitHighlight
{
    private static readonly DependencyProperty HasInlineContentProperty = DependencyProperty.RegisterAttached(
        "HasInlineContent", typeof(bool), typeof(HitHighlight), new PropertyMetadata(false));

    public static readonly DependencyProperty ActiveMatchProperty = DependencyProperty.RegisterAttached(
        "ActiveMatch", typeof(bool), typeof(HitHighlight), new PropertyMetadata(false, OnHitChanged));
    public static void SetActiveMatch(DependencyObject element, bool value) => element.SetValue(ActiveMatchProperty, value);
    public static bool GetActiveMatch(DependencyObject element) => (bool)element.GetValue(ActiveMatchProperty);

    public static readonly DependencyProperty PrefixLocationProperty = DependencyProperty.RegisterAttached(
        "PrefixLocation", typeof(bool), typeof(HitHighlight), new PropertyMetadata(false, OnHitChanged));
    public static void SetPrefixLocation(DependencyObject element, bool value) => element.SetValue(PrefixLocationProperty, value);
    public static bool GetPrefixLocation(DependencyObject element) => (bool)element.GetValue(PrefixLocationProperty);

    public static readonly DependencyProperty HitProperty =
        DependencyProperty.RegisterAttached(
            "Hit",
            typeof(Hit),
            typeof(HitHighlight),
            new PropertyMetadata(null, OnHitChanged));

    public static void SetHit(DependencyObject element, Hit? value) =>
        element.SetValue(HitProperty, value);

    public static Hit? GetHit(DependencyObject element) =>
        (Hit?)element.GetValue(HitProperty);

    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(HitHighlight), new PropertyMetadata(null, OnHitChanged));
    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);
    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    public static readonly DependencyProperty FilterTextProperty = DependencyProperty.RegisterAttached(
        "FilterText", typeof(string), typeof(HitHighlight), new FrameworkPropertyMetadata(string.Empty,
            FrameworkPropertyMetadataOptions.Inherits, OnFilterTextChanged));
    public static void SetFilterText(DependencyObject element, string? value) => element.SetValue(FilterTextProperty, value ?? string.Empty);
    public static string GetFilterText(DependencyObject element) => (string?)element.GetValue(FilterTextProperty) ?? string.Empty;

    private static void OnFilterTextChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        // Inheritance updates only realized visuals; do not create per-result highlight state.
        if (element is TextBlock && (GetHit(element) is not null || GetText(element) is not null)) OnHitChanged(element, args);
    }

    private static void OnHitChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock textBlock)
            return;

        var hit = GetHit(textBlock);
        string text = hit?.LineContent ?? GetText(textBlock) ?? string.Empty;
        string filter = GetFilterText(textBlock).Trim();
        if (hit is null && filter.Length == 0)
        {
            // Keep ordinary cells on TextBlock's simple text path. Touching Inlines
            // creates rich text state even when there is nothing to highlight.
            if ((bool)textBlock.GetValue(HasInlineContentProperty))
            {
                textBlock.Inlines.Clear();
                textBlock.SetValue(HasInlineContentProperty, false);
            }
            textBlock.Text = text;
            System.Windows.Automation.AutomationProperties.SetName(textBlock, text);
            return;
        }

        // The first rich-text conversion can force UpdateLayout on an already
        // measured block. Leave it queued when bindings update a recycled row.
        if (!(bool)textBlock.GetValue(HasInlineContentProperty)) textBlock.InvalidateMeasure();
        textBlock.Inlines.Clear();
        textBlock.SetValue(HasInlineContentProperty, true);
        var spans = new List<MatchSpan>(hit?.Highlights ?? Array.Empty<MatchSpan>());
        if (filter.Length > 0) new TermQuery(filter).CollectHighlights(text, spans);

        var location = hit is null ? string.Empty : SourceLocationFormatter.Format(hit.Anchor, hit.Locator);
        bool prefix = GetPrefixLocation(textBlock);
        if (prefix && hit is not null)
        {
            if (location.Length == 0 && hit.LineNumber > 0) location = $"Line {hit.LineNumber:N0}";
            if (location.Length > 0) AddLocationRun(textBlock, location + " ");
        }
        foreach (var run in BuildRuns(text, spans, GetActiveMatch(textBlock)))
            textBlock.Inlines.Add(run);

        System.Windows.Automation.AutomationProperties.SetName(textBlock, text + (string.IsNullOrWhiteSpace(location) ? "" : "  " + location));
        if (!prefix && !string.IsNullOrWhiteSpace(location))
            AddLocationRun(textBlock, "  " + location);
    }

    private static void AddLocationRun(TextBlock textBlock, string location)
    {
        var anchorBrush =
            Application.Current?.TryFindResource("Atlas.Ink3Brush") as Brush
            ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88));
        textBlock.Inlines.Add(new Run(location)
        {
            Foreground = anchorBrush,
            FontSize = Math.Max(10, textBlock.FontSize - 1),
        });
    }

    private static IEnumerable<Run> BuildRuns(string text, IReadOnlyList<MatchSpan> spans, bool current)
    {
        if (string.IsNullOrEmpty(text))
            yield break;

        var highlightBrush =
            Application.Current?.TryFindResource("Atlas.HitBrush") as Brush
            ?? new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xCE, 0x54));
        var highlightInk =
            Application.Current?.TryFindResource("Atlas.HitInkBrush") as Brush;

        if (current && !SystemParameters.HighContrast)
        {
            highlightBrush = new SolidColorBrush(Color.FromRgb(0xF8, 0xA2, 0x3E));
            highlightInk = System.Windows.Media.Brushes.Black;
        }

        var ordered = (spans ?? Array.Empty<MatchSpan>())
            .Where(s => s.Length > 0 && s.Start < text.Length)
            .OrderBy(s => s.Start)
            .ToList();

        if (ordered.Count == 0)
        {
            yield return new Run(text);
            yield break;
        }

        var pos = 0;
        foreach (var span in ordered)
        {
            var start = Math.Clamp(span.Start, 0, text.Length);
            var end = Math.Clamp(span.Start + span.Length, start, text.Length);

            // Skip spans that fall entirely inside an already-emitted region
            // (defensive against overlapping highlights from the engine).
            if (end <= pos)
                continue;
            if (start < pos)
                start = pos;

            if (start > pos)
                yield return new Run(text.Substring(pos, start - pos));

            var marked = new Run(text.Substring(start, end - start))
            {
                Background = highlightBrush,
                FontWeight = FontWeights.SemiBold,
            };
            if (highlightInk is not null)
                marked.Foreground = highlightInk;
            yield return marked;

            pos = end;
        }

        if (pos < text.Length)
            yield return new Run(text.Substring(pos));
    }
}
