using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Paperwork;

public partial class MainWindow
{
    private OcrLanguageOption[]? ocrLanguages;

    private async Task<IReadOnlyList<OcrLanguageOption>> GetOcrLanguagesAsync()
    {
        if (ocrLanguages is not null) return ocrLanguages;
        var available = Array.Empty<OcrLanguageOption>();
        await WithBusy("Checking OCR languages…", async () =>
        {
            var result = await engine.RunAsync(new { operation = "ocr_languages" }, lifetime.Token);
            available = result.GetProperty("languages").EnumerateArray().Select(item => OcrLanguageOption.FromCode(item.GetString()!))
                .OrderByDescending(item => item.Code == "eng").ThenBy(item => item.Label).ToArray();
            ocrLanguages = available;
            SetStatus("Ready");
        }, clearResult: false);
        return available;
    }

    private async void OpenStudioOcr(object sender, RoutedEventArgs e)
    {
        if (busy || Current is not { } current) return;
        if (cornerDraft is not null)
        {
            SetStatus("Apply or cancel the corner adjustment before reading text.");
            return;
        }
        if (pages.Count == 1)
        {
            await OpenOcrAsync([current.Input()]);
            return;
        }
        var menu = new ContextMenu { PlacementTarget = StudioOcrButton };
        var currentPage = new MenuItem { Header = "Read current page" };
        currentPage.Click += async (_, _) => await OpenOcrAsync([current.Input()]);
        var allPages = new MenuItem { Header = $"Read all {pages.Count} pages" };
        allPages.Click += async (_, _) => await OpenOcrAsync(pages.Select(page => page.Input()).ToArray());
        menu.Items.Add(currentPage);
        menu.Items.Add(allPages);
        menu.IsOpen = true;
    }

    private async void OpenOrganizerOcr(object sender, RoutedEventArgs e) =>
        await OpenOcrAsync(SelectedInDocumentOrder().Select(page => page.ExportInput()).ToArray());

    private async void OpenPreviewOcr(object sender, RoutedEventArgs e) =>
        await OpenOcrAsync(previewDocuments.SelectMany(file => file.Pages).Where(page => page.Included)
            .Select(page => page.ExportInput()).ToArray());

    private async Task OpenOcrAsync(PageInput[] selected)
    {
        if (busy || selected.Length == 0) return;
        var languages = await GetOcrLanguagesAsync();
        var view = new OcrTextWindow(selected.Length, languages, ReadTextsAsync) { Owner = this };
        view.ShowDialog();

        async Task<OcrTextPage[]> ReadTextsAsync(string language, IProgress<string> progress, CancellationToken cancel)
        {
            var result = await engine.RunAsync(new { operation = "ocr", pages = selected, language }, cancel, progress);
            return result.GetProperty("pages").EnumerateArray().Select(ReadOcrPage).ToArray();
        }
    }

    private static OcrTextPage ReadOcrPage(JsonElement item) => new(
        item.GetProperty("number").GetInt32(),
        item.GetProperty("name").GetString()!,
        (item.GetProperty("text").GetString() ?? "").ReplaceLineEndings(Environment.NewLine),
        item.GetProperty("method").GetString()!,
        item.TryGetProperty("error", out var error) ? error.GetString() : null);
}
