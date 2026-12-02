using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MetroHub.Core.Models;
using MetroHub.Core.Services;
using MetroHub.Presentation.Views;

namespace MetroHub.Presentation.Dialogs;

public sealed partial class NoteViewerDialog : MetroDialog
{
    private static readonly char[] UrlPunctuationTrimChars = ['.', ',', ';', '!', '?', '"', '\''];

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    private readonly TileModel? _tile;
    private readonly string? _filePath;
    private readonly DispatcherTimer _copyTimer;
    private string _noteText = string.Empty;

    protected override IInputElement? InitialFocusedElement => NoteContentBox;

    public NoteViewerDialog(TileModel tile)
    {
        InitializeComponent();
        // RichTextBox.OnApplyTemplate resets FlowDocument.PagePadding to (5,0,5,0), so force template first.
        NoteContentBox.ApplyTemplate();
        NoteDocument.PagePadding = new Thickness(0, 0, 0, 4);
        _tile = tile;
        _filePath = tile.TargetPath;

        Title = !string.IsNullOrWhiteSpace(tile.Title) ? tile.Title : "Note";

        // Configure URL / Web Extension state
        ConfigureSourceUrl(tile.Arguments);

        // Load note text from disk
        LoadNoteContent();

        // Clipboard copy feedback timer
        _copyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _copyTimer.Tick += (s, e) =>
        {
            _copyTimer.Stop();
            CopyButtonText.Text = "Copy";
            CopyButtonIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Copy24;
        };
    }


    protected override void OnClosed(EventArgs e)
    {
        _copyTimer.Stop();
        NoteContentBox.Document?.Blocks.Clear();
        base.OnClosed(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (NoteContentBox.Selection != null && !NoteContentBox.Selection.IsEmpty)
            {
                if (!NoteContentBox.IsKeyboardFocusWithin)
                {
                    Safe.Try(() => Clipboard.SetText(NoteContentBox.Selection.Text), "NoteViewerDialog.CopySelection");
                    e.Handled = true;
                }
                return;
            }

            OnCopyClick(CopyButton, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    private static bool _isShowing;

    public static void Show(Window? owner, TileModel tile)
    {
        if (_isShowing) return;
        _isShowing = true;
        try
        {
            using (MainWindow.EnterDialogScope())
            {
                var dlg = new NoteViewerDialog(tile)
                {
                    Owner = owner ?? Application.Current?.MainWindow
                };
                dlg.ShowDialog();
            }
        }
        finally
        {
            _isShowing = false;
        }
    }

    private void ConfigureSourceUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            (!rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
             !rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            SourceWebButton.Visibility = Visibility.Collapsed;
            return;
        }

        string normalizedUrl = WebFaviconService.NormalizeUrl(rawUrl);
        string siteName = ExtractWebsiteName(normalizedUrl);

        SourceWebButton.ToolTip = normalizedUrl;
        SourceWebButton.NavigateUri = normalizedUrl;
        SourceWebButtonText.Text = siteName;
        SourceWebButton.Visibility = Visibility.Visible;
    }

    private static string ExtractWebsiteName(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "Website";

        string inferred = WebFaviconService.InferTitleFromUrl(url);
        if (!string.IsNullOrWhiteSpace(inferred) &&
            !inferred.Equals("Web Link", StringComparison.OrdinalIgnoreCase) &&
            !inferred.Contains('.'))
        {
            return inferred;
        }

        string domain = WebFaviconService.ExtractDomain(url);
        if (string.IsNullOrWhiteSpace(domain)) return "Website";

        var parts = domain.Split('.');
        if (parts.Length >= 2)
        {
            string brand = parts[^2];
            if ((brand.Equals("co", StringComparison.OrdinalIgnoreCase) ||
                 brand.Equals("com", StringComparison.OrdinalIgnoreCase) ||
                 brand.Equals("org", StringComparison.OrdinalIgnoreCase) ||
                 brand.Equals("net", StringComparison.OrdinalIgnoreCase) ||
                 brand.Equals("gov", StringComparison.OrdinalIgnoreCase) ||
                 brand.Equals("edu", StringComparison.OrdinalIgnoreCase)) &&
                parts.Length >= 3)
            {
                brand = parts[^3];
            }

            if (!string.IsNullOrWhiteSpace(brand))
            {
                return char.ToUpperInvariant(brand[0]) + brand[1..].ToLowerInvariant();
            }
        }

        return "Website";
    }

    private void LoadNoteContent()
    {
        if (!string.IsNullOrWhiteSpace(_filePath) && File.Exists(_filePath))
        {
            try
            {
                string text = File.ReadAllText(_filePath);
                _noteText = text;
                RenderNoteDocument(text);
                CopyButton.IsEnabled = !string.IsNullOrEmpty(text);
                UpdateReadingMetadata(text);
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "NoteViewerDialog.LoadNoteContent");
                _noteText = string.Empty;
                RenderNoteDocument($"Error reading note: {ex.Message}");
                CopyButton.IsEnabled = false;
                UpdateReadingMetadata(string.Empty);
            }
        }
        else
        {
            _noteText = string.Empty;
            RenderNoteDocument("Note content unavailable.");
            CopyButton.IsEnabled = false;
            UpdateReadingMetadata(string.Empty);
        }
    }

    private void RenderNoteDocument(string text)
    {
        NoteDocument.Blocks.Clear();

        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var paragraph = new Paragraph
        {
            Margin = new Thickness(0),
            TextAlignment = TextAlignment.Left,
            LineHeight = 22,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        };

        var matches = UrlRegex().Matches(text);
        int lastIndex = 0;

        foreach (Match match in matches)
        {
            if (match.Index > lastIndex)
            {
                paragraph.Inlines.Add(new Run(text[lastIndex..match.Index]));
            }

            string rawCandidate = match.Value;
            string cleanUrl = TrimTrailingUrlPunctuation(rawCandidate);
            string trailingJunk = rawCandidate[cleanUrl.Length..];

            if (Uri.TryCreate(cleanUrl, UriKind.Absolute, out Uri? uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                var hyperlink = new Hyperlink(new Run(cleanUrl))
                {
                    NavigateUri = uri,
                    ToolTip = cleanUrl
                };
                hyperlink.Click += OnNoteHyperlinkClick;
                paragraph.Inlines.Add(hyperlink);
            }
            else
            {
                paragraph.Inlines.Add(new Run(cleanUrl));
            }

            if (!string.IsNullOrEmpty(trailingJunk))
            {
                paragraph.Inlines.Add(new Run(trailingJunk));
            }

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < text.Length)
        {
            paragraph.Inlines.Add(new Run(text[lastIndex..]));
        }

        NoteDocument.Blocks.Add(paragraph);
    }

    private void OnNoteHyperlinkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Hyperlink hyperlink) return;
        e.Handled = true;

        string? url = hyperlink.ToolTip as string ?? hyperlink.NavigateUri?.AbsoluteUri;
        if (string.IsNullOrWhiteSpace(url)) return;

        try
        {
            ProcessLauncherService.LaunchTargetAsync(url, null, false, _tile?.Title);
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NoteViewerDialog: Failed to open inline note URL");
        }
    }

    private static string TrimTrailingUrlPunctuation(string candidate)
    {
        while (candidate.Length > 0)
        {
            char lastChar = candidate[^1];
            if (Array.IndexOf(UrlPunctuationTrimChars, lastChar) >= 0 || lastChar == '>' || lastChar == '<')
            {
                candidate = candidate[..^1];
                continue;
            }

            if (lastChar == ')' && CountChar(candidate, ')') > CountChar(candidate, '('))
            {
                candidate = candidate[..^1];
                continue;
            }

            if (lastChar == ']' && CountChar(candidate, ']') > CountChar(candidate, '['))
            {
                candidate = candidate[..^1];
                continue;
            }

            break;
        }

        return candidate;
    }

    private static int CountChar(string text, char target)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == target) count++;
        }
        return count;
    }

    private void UpdateReadingMetadata(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            ReadingMetadataText.Text = "0 characters";
            return;
        }

        int charCount = text.Length;
        ReadingMetadataText.Text = charCount == 1 ? "1 character" : $"{charCount:N0} characters";
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void OnSourceWebButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_tile != null && !string.IsNullOrWhiteSpace(_tile.Arguments))
        {
            try
            {
                ProcessLauncherService.LaunchTargetAsync(_tile.Arguments, null, false, _tile.Title);
            }
            catch (Exception ex)
            {
                Safe.Log(ex, "NoteViewerDialog: Failed to open source URL");
            }
        }
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_noteText)) return;

        try
        {
            Clipboard.SetText(_noteText);
            CopyButtonText.Text = "Copied!";
            CopyButtonIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Checkmark24;
            _copyTimer.Stop();
            _copyTimer.Start();
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NoteViewerDialog: Failed to copy to clipboard");
        }
    }

    private void OnOpenWithClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_filePath) || !File.Exists(_filePath))
        {
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _filePath,
                Verb = "openas",
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception win32Ex) when (win32Ex.NativeErrorCode == 1223)
        {
            // 1223 = ERROR_CANCELLED: User clicked "Cancel" in Open With picker.
            Safe.Ignore(win32Ex, "NoteViewerDialog.OpenWithCancelled");
        }
        catch (Exception ex)
        {
            Safe.Log(ex, "NoteViewerDialog: 'openas' failed, falling back to default launch");
            ProcessLauncherService.LaunchTargetAsync(_filePath, null, false, _tile?.Title);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DismissDialog();
    }
}
