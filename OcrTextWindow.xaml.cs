using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Paperwork;

internal sealed record OcrLanguageOption(string Code, string Label)
{
    internal static OcrLanguageOption FromCode(string code) => new(code, code switch
    {
        "eng" => "English", "fra" => "French", "ara" => "Arabic", "spa" => "Spanish",
        "deu" => "German", "ita" => "Italian", "por" => "Portuguese", _ => code
    });
}

internal sealed record OcrTextPage(int Number, string Name, string Text, string Method, string? Error)
{
    public string Label => $"Page {Number}";
    public string Status => Error ?? (Text.Length == 0 ? "No text found" : Method == "original" ? "Original PDF text" : "Recognized from image");
}

public partial class OcrTextWindow : Window
{
    private readonly Func<string, IProgress<string>, CancellationToken, Task<OcrTextPage[]>> readPages;
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<(int Page, int Start, int Length)> matches = [];
    private OcrTextPage[] pages = [];
    private int activeMatch = -1;
    private bool reading;

    internal OcrTextWindow(int total, IReadOnlyList<OcrLanguageOption> languages,
        Func<string, IProgress<string>, CancellationToken, Task<OcrTextPage[]>> readPages)
    {
        this.readPages = readPages;
        InitializeComponent();
        ScopeText.Text = $"{total} {(total == 1 ? "page" : "pages")} · Local text recognition";
        LanguageChoices.ItemsSource = languages.Count > 0 ? languages : [OcrLanguageOption.FromCode("eng")];
        LanguageChoices.SelectedIndex = 0;
        UpdateActions();
        Loaded += async (_, _) => await ReadAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        lifetime.Cancel();
        base.OnClosed(e);
    }

    private async void Recognize(object sender, RoutedEventArgs e) => await ReadAsync();

    private async Task ReadAsync()
    {
        if (reading || LanguageChoices.SelectedItem is not OcrLanguageOption language) return;
        reading = true;
        UpdateActions();
        ReadStatus.Text = "Reading pages…";
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (reading && !lifetime.IsCancellationRequested) ReadStatus.Text = message;
            });
            pages = await readPages(language.Code, progress, lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            TextPages.ItemsSource = pages;
            TextPages.SelectedIndex = Array.FindIndex(pages, page => page.Text.Length > 0);
            if (TextPages.SelectedIndex < 0 && pages.Length > 0) TextPages.SelectedIndex = 0;
            RebuildMatches();
            var textPages = pages.Count(page => page.Text.Length > 0);
            var errors = pages.Count(page => page.Error is not null);
            ReadStatus.Text = errors > 0
                ? $"Text found on {textPages} page(s). {errors} page(s) could not be read."
                : $"Text found on {textPages} of {pages.Length} page(s).";
            ReadStatus.ToolTip = ReadStatus.Text;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            ReadStatus.Text = error.Message;
            ReadStatus.ToolTip = error.Message;
        }
        finally
        {
            reading = false;
            if (!lifetime.IsCancellationRequested) UpdateActions();
        }
    }

    private void SelectTextPage(object sender, SelectionChangedEventArgs e)
    {
        if (TextPages.SelectedItem is OcrTextPage page)
        {
            PageText.Text = page.Text;
            TextPageStatus.Text = page.Status;
            TextPageStatus.ToolTip = page.Status;
        }
        else
        {
            PageText.Clear();
            TextPageStatus.Text = "";
        }
        UpdateActions();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) RebuildMatches();
    }

    private void RebuildMatches()
    {
        matches.Clear();
        activeMatch = -1;
        var query = FindText.Text.Trim();
        if (query.Length > 0)
        {
            for (var page = 0; page < pages.Length; page++)
            {
                var text = pages[page].Text;
                for (var start = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); start >= 0;
                    start = text.IndexOf(query, start + query.Length, StringComparison.OrdinalIgnoreCase))
                    matches.Add((page, start, query.Length));
            }
            if (matches.Count > 0) ShowMatch(0);
        }
        FindStatus.Text = query.Length == 0 ? "" : matches.Count == 0 ? "No matches" : $"1 of {matches.Count} matches";
        UpdateActions();
    }

    private void MoveMatchBack(object sender, RoutedEventArgs e) => MoveMatch(-1);
    private void MoveMatchForward(object sender, RoutedEventArgs e) => MoveMatch(1);

    private void MoveMatch(int direction)
    {
        if (matches.Count > 0) ShowMatch((activeMatch + direction + matches.Count) % matches.Count);
    }

    private void ShowMatch(int index)
    {
        activeMatch = index;
        var match = matches[index];
        TextPages.SelectedIndex = match.Page;
        TextPages.ScrollIntoView(TextPages.SelectedItem);
        PageText.Select(match.Start, match.Length);
        var line = PageText.GetLineIndexFromCharacterIndex(match.Start);
        if (line >= 0) PageText.ScrollToLine(line);
        FindStatus.Text = $"{index + 1} of {matches.Count} matches";
    }

    private void UpdateActions()
    {
        LanguageChoices.IsEnabled = ReadTextButton.IsEnabled = !reading;
        FindText.IsEnabled = !reading && pages.Any(page => page.Text.Length > 0);
        PreviousMatch.IsEnabled = NextMatch.IsEnabled = !reading && matches.Count > 0;
        CopyPageButton.IsEnabled = !reading && TextPages.SelectedItem is OcrTextPage { Text.Length: > 0 };
        CopyAllButton.IsEnabled = !reading && pages.Any(page => page.Text.Length > 0);
    }

    private async void CopyPage(object sender, RoutedEventArgs e) => await CopyAsync(PageText.Text);
    private async void CopyAll(object sender, RoutedEventArgs e) => await CopyAsync(string.Join(Environment.NewLine + Environment.NewLine,
        pages.Where(page => page.Text.Length > 0).Select(page => page.Text)));

    private async Task CopyAsync(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                ReadStatus.ToolTip = ReadStatus.Text = "Text copied.";
                return;
            }
            catch (Exception error) when (error is ExternalException or UnauthorizedAccessException)
            {
                if (attempt < 2) await Task.Delay(70 * (attempt + 1));
                if (lifetime.IsCancellationRequested) return;
            }
        }
        ReadStatus.ToolTip = ReadStatus.Text = "Clipboard unavailable. Try copying again.";
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            FindText.Focus();
            FindText.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && FindText.IsKeyboardFocusWithin)
        {
            MoveMatch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            e.Handled = true;
        }
    }
}
