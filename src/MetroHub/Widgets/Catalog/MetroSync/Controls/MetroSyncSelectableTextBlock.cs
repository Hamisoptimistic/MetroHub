using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using MetroHub.Core.Services;

namespace MetroHub.Widgets.Catalog.MetroSync.Controls;

/// <summary>
/// A lightweight, read-only selectable text control designed for chat bubbles.
/// Inherits from TextBoxBase to ensure native mouse selection, Ctrl+C copying,
/// and automatic recognition as an interactive control by the MetroHub canvas.
/// Detects URLs, displays them with accent coloring, and underlines them on hover.
/// </summary>
public sealed partial class MetroSyncSelectableTextBlock : RichTextBox
{
    private static readonly char[] PunctuationTrimChars = ['.', ',', ';', '!', '?', '"', '\''];
    private const double CaretSlack = 12.0;
    private static readonly ControlTemplate MinimalTemplate = CreateMinimalTemplate();

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text),
        typeof(string),
        typeof(MetroSyncSelectableTextBlock),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure, OnTextChanged));

    public static readonly DependencyProperty LinkCommandProperty = DependencyProperty.Register(
        nameof(LinkCommand),
        typeof(ICommand),
        typeof(MetroSyncSelectableTextBlock),
        new PropertyMetadata(null));

    public static readonly DependencyProperty LinkCommandParameterProperty = DependencyProperty.Register(
        nameof(LinkCommandParameter),
        typeof(object),
        typeof(MetroSyncSelectableTextBlock),
        new PropertyMetadata(null));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public ICommand? LinkCommand
    {
        get => (ICommand?)GetValue(LinkCommandProperty);
        set => SetValue(LinkCommandProperty, value);
    }

    public object? LinkCommandParameter
    {
        get => GetValue(LinkCommandParameterProperty);
        set => SetValue(LinkCommandParameterProperty, value);
    }

    public bool IsSingleLine { get; private set; } = true;
    public double LastLineWidth { get; private set; }

    protected override Size MeasureOverride(Size constraint)
    {
        if (string.IsNullOrEmpty(Text))
        {
            IsSingleLine = true;
            LastLineWidth = 0;
            return new Size(0, 0);
        }

        double maxTextWidth = double.IsInfinity(constraint.Width) || constraint.Width <= 0
            ? 340.0
            : constraint.Width;

        // Reserve minimal caret overhang so FlowDocument does not wrap or clip the final glyph
        double textConstraintWidth = Math.Max(0, maxTextWidth - CaretSlack);

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        double dpi = 1.0;
        try { dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch (Exception ex) { Safe.Ignore(ex, "MetroSyncSelectableTextBlock.GetDpi"); }

        var formattedText = CreateFormattedText(Text, textConstraintWidth, typeface, FontSize, dpi, Foreground ?? Brushes.White);

        double lineHeight = formattedText.LineHeight > 0
            ? formattedText.LineHeight
            : FontSize * 1.35;

        IsSingleLine = formattedText.Height <= lineHeight * 1.5;

        if (IsSingleLine)
        {
            LastLineWidth = formattedText.Width + CaretSlack;
        }
        else
        {
            LastLineWidth = CalculateLastLineWidth(Text, textConstraintWidth, typeface, FontSize, dpi, formattedText.Height, lineHeight * 1.5) + CaretSlack;
        }

        double naturalWidth = Math.Min(maxTextWidth, Math.Ceiling(formattedText.Width) + CaretSlack);

        if (Document != null)
        {
            Document.PageWidth = naturalWidth;
        }

        base.MeasureOverride(new Size(naturalWidth, constraint.Height));

        double finalWidth = naturalWidth;
        double finalHeight = Math.Max(base.DesiredSize.Height, Math.Ceiling(formattedText.Height));

        return new Size(finalWidth, finalHeight);
    }

    private static FormattedText CreateFormattedText(
        string text,
        double maxTextWidth,
        Typeface typeface,
        double fontSize,
        double dpi,
        Brush? foreground = null) =>
        new(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            foreground ?? Brushes.White,
            new NumberSubstitution(),
            TextFormattingMode.Ideal,
            dpi)
        {
            MaxTextWidth = maxTextWidth
        };

    private static double CalculateLastLineWidth(
        string text,
        double maxTextWidth,
        Typeface typeface,
        double fontSize,
        double dpi,
        double totalHeight,
        double singleLineThreshold)
    {
        if (text.Length == 0 || text[^1] is '\n' or '\r')
        {
            return 0;
        }

        // Binary search for the first prefix length whose height reaches totalHeight.
        int lo = 1;
        int hi = text.Length;
        int overflowIdx = text.Length;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (CreateFormattedText(text[..mid], maxTextWidth, typeface, fontSize, dpi).Height >= totalHeight)
            {
                overflowIdx = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        // Walk backward to the nearest whitespace or URL/punctuation break where the word wrapped.
        int searchFrom = overflowIdx - 1;
        while (searchFrom > 0)
        {
            int breakIdx = text.LastIndexOfAny([' ', '\n', '\r', '\t', '-', '/', '_', '?', '&', '=', '.', ':', ',', ';', '+', '%', '#', '\\'], searchFrom - 1);
            if (breakIdx < 0)
            {
                break;
            }

            int start = breakIdx + 1;
            if (CreateFormattedText(text[..start], maxTextWidth, typeface, fontSize, dpi).Height < totalHeight)
            {
                string candidate = text[start..].TrimStart();
                var candidateFt = CreateFormattedText(candidate, maxTextWidth, typeface, fontSize, dpi);
                if (candidateFt.Height <= singleLineThreshold)
                {
                    return candidateFt.Width;
                }

                // A single unbroken run after the break character wrapped mid-word.
                break;
            }

            searchFrom = breakIdx;
        }

        int wrapStart = Math.Max(0, overflowIdx - 1);
        if (wrapStart > 0 && char.IsLowSurrogate(text[wrapStart]))
        {
            wrapStart--;
        }

        return CreateFormattedText(text[wrapStart..], maxTextWidth, typeface, fontSize, dpi).Width;
    }

    private static ControlTemplate CreateMinimalTemplate()
    {
        var presenter = new FrameworkElementFactory(typeof(ScrollContentPresenter));
        presenter.SetValue(MarginProperty, new Thickness(0));

        var svTemplate = new ControlTemplate(typeof(ScrollViewer))
        {
            VisualTree = presenter
        };
        svTemplate.Seal();

        var scrollViewer = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        scrollViewer.SetValue(Control.MarginProperty, new Thickness(0));
        scrollViewer.SetValue(Control.PaddingProperty, new Thickness(0));
        scrollViewer.SetValue(Control.TemplateProperty, svTemplate);
        scrollViewer.SetValue(FocusableProperty, false);
        scrollViewer.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scrollViewer.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);

        var template = new ControlTemplate(typeof(MetroSyncSelectableTextBlock))
        {
            VisualTree = scrollViewer
        };
        template.Seal();
        return template;
    }

    public MetroSyncSelectableTextBlock()
    {
        Template = MinimalTemplate;
        IsReadOnly = true;
        IsDocumentEnabled = true;
        Focusable = true;
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        Margin = new Thickness(0);
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        FocusVisualStyle = null;
        Cursor = Cursors.IBeam;
        Tag = "InteractiveControl";
        IsUndoEnabled = false;
        ContextMenu = null; // Allows right-click to bubble to the enclosing chat bubble's ContextMenu
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

        Document = CreateDocument();

        Loaded += OnLoaded;
    }

    private FlowDocument CreateDocument()
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            Background = Brushes.Transparent,
            TextAlignment = TextAlignment.Left
        };
        doc.SetBinding(TextElement.FontFamilyProperty, new Binding(nameof(FontFamily)) { Source = this });
        doc.SetBinding(TextElement.FontSizeProperty, new Binding(nameof(FontSize)) { Source = this });
        doc.SetBinding(TextElement.ForegroundProperty, new Binding(nameof(Foreground)) { Source = this });
        return doc;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RebuildDocument();
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MetroSyncSelectableTextBlock control)
        {
            control.RebuildDocument();
        }
    }

    private void RebuildDocument()
    {
        var rawText = Text;
        var doc = CreateDocument();

        if (string.IsNullOrEmpty(rawText))
        {
            Document = doc;
            return;
        }

        var paragraph = new Paragraph
        {
            Margin = new Thickness(0),
            LineHeight = double.NaN
        };

        var matches = UrlRegex().Matches(rawText);
        if (matches.Count == 0)
        {
            paragraph.Inlines.Add(new Run(rawText));
            doc.Blocks.Add(paragraph);
            Document = doc;
            return;
        }

        int lastIndex = 0;
        foreach (Match match in matches)
        {
            if (match.Index > lastIndex)
            {
                var prefix = rawText[lastIndex..match.Index];
                paragraph.Inlines.Add(new Run(prefix));
            }

            var rawCandidate = match.Value;
            var cleanUrl = CleanUrl(rawCandidate);
            var trailingJunk = rawCandidate[cleanUrl.Length..];

            var linkRun = new Run(cleanUrl);
            var hyperlink = new Hyperlink(linkRun)
            {
                Cursor = Cursors.Hand,
                ToolTip = cleanUrl
            };

            if (Uri.TryCreate(cleanUrl, UriKind.Absolute, out var uri))
            {
                hyperlink.NavigateUri = uri;
            }

            var linkStyle = new Style(typeof(Hyperlink));
            linkStyle.Setters.Add(new Setter(Hyperlink.TextDecorationsProperty, null));
            var linkBrush = TryFindResource("SystemAccentColorPrimaryBrush") as Brush
                            ?? TryFindResource("TextPrimaryBrush") as Brush;
            if (linkBrush != null)
            {
                linkStyle.Setters.Add(new Setter(Hyperlink.ForegroundProperty, linkBrush));
            }

            var hoverTrigger = new Trigger { Property = Hyperlink.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Hyperlink.TextDecorationsProperty, TextDecorations.Underline));
            linkStyle.Triggers.Add(hoverTrigger);
            hyperlink.Style = linkStyle;

            hyperlink.Click += OnHyperlinkClick;
            paragraph.Inlines.Add(hyperlink);

            if (!string.IsNullOrEmpty(trailingJunk))
            {
                paragraph.Inlines.Add(new Run(trailingJunk));
            }

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < rawText.Length)
        {
            paragraph.Inlines.Add(new Run(rawText[lastIndex..]));
        }

        doc.Blocks.Add(paragraph);
        Document = doc;
    }

    private void OnHyperlinkClick(object sender, RoutedEventArgs e)
    {
        if (sender is Hyperlink hyperlink)
        {
            e.Handled = true;
            var url = hyperlink.ToolTip as string ?? hyperlink.NavigateUri?.AbsoluteUri;
            if (string.IsNullOrWhiteSpace(url)) return;

            if (LinkCommand != null)
            {
                if (LinkCommand.CanExecute(url))
                {
                    LinkCommand.Execute(url);
                }
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                // Ignored
                Safe.Ignore(ex, "MetroSyncSelectableTextBlock.OpenHyperlink");
            }
        }
    }

    private static string CleanUrl(string candidate)
    {
        while (candidate.Length > 0)
        {
            char lastChar = candidate[^1];
            if (Array.IndexOf(PunctuationTrimChars, lastChar) >= 0 || lastChar == '>' || lastChar == '<')
            {
                candidate = candidate[..^1];
                continue;
            }

            if (lastChar == ')' && CountOccurrences(candidate, ')') > CountOccurrences(candidate, '('))
            {
                candidate = candidate[..^1];
                continue;
            }

            if (lastChar == ']' && CountOccurrences(candidate, ']') > CountOccurrences(candidate, '['))
            {
                candidate = candidate[..^1];
                continue;
            }

            break;
        }

        return candidate;
    }

    private static int CountOccurrences(string text, char c)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == c) count++;
        }
        return count;
    }
}
