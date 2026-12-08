using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Paperwork;

public partial class MainWindow
{
    private const string DocumentDragFormat = "Paperwork.DocumentPages";
    private readonly ObservableCollection<DocumentPage> imageDocumentPages = [];
    private readonly ObservableCollection<DocumentPage> organizedPdfPages = [];
    private readonly ObservableCollection<PreviewDocument> previewDocuments = [];
    private readonly ObservableCollection<DocumentPage> emptyDocument = [];
    private bool updatingDocumentSelection;

    private bool IsPdfPreview => mode is "pdf-images" or "pdf-word";
    private bool IsPdfToWord => mode == "pdf-word";
    private bool IsOrganizer => mode is "image-pdf" or "organize-pdf";
    private PreviewDocument? ActivePreview => PreviewSources.SelectedItem as PreviewDocument;
    private ObservableCollection<DocumentPage> DocumentPages => mode switch
    {
        "image-pdf" => imageDocumentPages,
        "organize-pdf" => organizedPdfPages,
        _ => ActivePreview?.Pages ?? emptyDocument
    };

    private void ShowDocumentWorkspace()
    {
        updatingDocumentSelection = true;
        DocumentCards.ItemsSource = null;
        DocumentCards.SelectionMode = IsPdfPreview ? SelectionMode.Single : SelectionMode.Extended;
        DocumentCards.ItemsSource = DocumentPages;
        if (DocumentPages.Count > 0) DocumentCards.SelectedIndex = 0;
        updatingDocumentSelection = false;
        PreviewExportSettings.Visibility = Visible(IsPdfPreview);
        ImageExportOptions.Visibility = Visible(!IsPdfToWord);
        WordExportOptions.Visibility = Visible(IsPdfToWord);
        if (IsPdfToWord) UpdateWordOptions();
        OrganizerToolbar.Visibility = OrganizerPageTools.Visibility = Visible(IsOrganizer);
        PreviewRange.Text = ActivePreview?.Range ?? "";
        PreviewPassword.Clear();
        DocumentImportButton.Content = DocumentEmptyButton.Content = mode == "image-pdf" ? "Choose images" : "Choose PDFs";
        RefreshDocumentWorkspace();
    }

    private void RefreshDocumentWorkspace()
    {
        if (!ready || !IsDocumentWorkspace || updatingDocumentSelection) return;
        var current = DocumentPages;
        var selection = DocumentCards.SelectedItems.Count;
        var active = ActivePreview;
        var checkedPages = IsPdfPreview ? previewDocuments.Sum(pdf => pdf.Pages.Count(page => page.Included)) : 0;
        DocumentExportButton.Content = mode switch
        {
            "pdf-word" => "Export Word",
            "pdf-images" when checkedPages > 0 => $"Export {checkedPages} {(checkedPages == 1 ? "image" : "images")}",
            "pdf-images" => "Export images",
            _ => "Export PDF"
        };
        DocumentExportButton.IsEnabled = IsPdfPreview ? checkedPages > 0 : current.Count > 0;
        PreviewOcrButton.IsEnabled = checkedPages > 0;
        DocumentEmpty.Visibility = Visible(current.Count == 0);
        DocumentCards.Visibility = Visible(current.Count > 0);
        DocumentEmptyButton.Visibility = Visible(!IsPdfPreview || active is null);
        PreviewSourceBar.Visibility = Visible(IsPdfPreview && previewDocuments.Count > 0);
        PreviewSelectionBar.Visibility = Visible(IsPdfPreview && current.Count > 0);
        DocumentEmptyTitle.Text = mode switch
        {
            "image-pdf" => "Choose your images",
            "organize-pdf" => "Add PDFs to organize",
            _ => active is null ? "Choose a PDF to preview" : busy ? "Loading page previews" : "Preview unavailable"
        };
        DocumentEmptyHint.Text = mode switch
        {
            "image-pdf" => "Drop photos here, then drag the pages into order.",
            "organize-pdf" => "Drop one or more PDFs here to arrange their pages.",
            _ => active is null ? "The pages will appear here as soon as you open a PDF." : active.Error ?? "Reading this PDF’s pages."
        };
        if (IsPdfPreview)
        {
            PreviewSources.IsEnabled = previewDocuments.Count > 0;
            RemovePreviewSourceButton.IsEnabled = active is not null;
            PreviewUnlockPanel.Visibility = Visible(active is { Error: not null } && current.Count == 0);
            PreviewSelectionCount.Text = $"{current.Count(page => page.Included)} of {current.Count} checked";
            WordSeparate.IsEnabled = previewDocuments.Count(pdf => pdf.Pages.Any(page => page.Included)) > 1;
            ApplyPreviewRangeButton.IsEnabled = PreviewRange.IsEnabled = current.Count > 0;
            DocumentFooterHint.Text = checkedPages > 0
                ? $"{checkedPages} checked across {previewDocuments.Count(pdf => pdf.Pages.Any(page => page.Included))} PDF(s) · Double-click a page to zoom."
                : "Check the pages you want to export.";
            return;
        }

        OrganizerPageCount.Text = selection > 1 ? $"{selection} selected" : $"{current.Count} {(current.Count == 1 ? "page" : "pages")}";
        SortCardsButton.IsEnabled = current.Count > 1;
        RemoveCardsButton.IsEnabled = MoveCardsEarlier.IsEnabled = MoveCardsLater.IsEnabled =
            RotateCardsLeft.IsEnabled = RotateCardsRight.IsEnabled = DuplicateCardsButton.IsEnabled =
            ExportDocumentSelectionButton.IsEnabled = OrganizerOcrButton.IsEnabled = selection > 0;
        OpenOrganizerPreviewButton.IsEnabled = DocumentCards.SelectedItem is DocumentPage;
        DocumentFooterHint.Text = current.Count > 0
            ? "Drag to reorder. Hold Ctrl or Shift to select multiple pages."
            : "";
        var selected = DocumentCards.SelectedItem as DocumentPage;
        OrganizerSelectedImage.Source = selected?.Thumbnail;
        OrganizerSelectedImage.LayoutTransform = selected is null ? Transform.Identity : new RotateTransform(selected.Rotation);
        OrganizerSelectedTitle.Text = selected?.Source.Name ?? "Select a page";
        OrganizerSelectedDetails.Text = selected?.Dimensions ?? "";
        OrganizerSelectedTitle.ToolTip = selected?.Source.Name;
    }

    private async void ChooseDocumentFiles(object sender, RoutedEventArgs e)
    {
        if (!busy) await AddDocumentFilesAsync(ChooseFiles(mode == "image-pdf"));
    }

    private async Task AddDocumentFilesAsync(string[] paths)
    {
        if (busy || paths.Length == 0) return;
        var imageMode = mode == "image-pdf";
        var matching = paths.Where(path => File.Exists(path) && IsPdfPath(path) != imageMode).ToArray();
        if (matching.Length == 0)
        {
            SetStatus(imageMode ? "Choose image files for this workspace." : "Choose PDF files for this workspace.");
            return;
        }
        if (IsPdfPreview)
        {
            await AddPreviewDocumentsAsync(matching);
            return;
        }
        var selection = "";
        var password = "";
        if (!imageMode)
        {
            var options = new PdfOptionsWindow(matching.Length) { Owner = this };
            if (options.ShowDialog() != true) return;
            selection = options.Selection;
            password = options.Password;
        }
        await ImportOrganizerPagesAsync(matching, selection, password);
    }

    private static bool IsPdfPath(string path) => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    private Task<JsonElement> InspectDocumentFilesAsync(string[] paths, string selection, string password) =>
        engine.RunAsync(new
        {
            operation = "inspect", paths, folder = Directory.CreateDirectory(TempPath("")).FullName, selection, password
        }, lifetime.Token, WorkProgress());

    private async Task ImportOrganizerPagesAsync(string[] paths, string selection, string password)
    {
        var collection = DocumentPages;
        await WithBusy("Importing document pages…", async () =>
        {
            var response = await InspectDocumentFilesAsync(paths, selection, password);
            var imported = response.GetProperty("pages").EnumerateArray()
                .Select(item => new DocumentPage(ReadImportedPage(item, password))).ToArray();
            foreach (var page in imported) collection.Add(page);
            RefreshDocumentNumbers(collection);
            if (imported.Length > 0) SelectDocumentCards([imported[0]]);
            RefreshDocumentWorkspace();
            SetStatus(imported.Length > 0 ? $"Added {imported.Length} {(imported.Length == 1 ? "page" : "pages")}." : "No pages were added.");
            ShowErrors(ReadErrors(response), "Files that could not be imported");
        });
    }

    private async Task AddPreviewDocumentsAsync(string[] paths)
    {
        var newSources = new List<PreviewDocument>();
        PreviewDocument? first = null;
        foreach (var path in paths)
        {
            var full = Path.GetFullPath(path);
            var source = previewDocuments.FirstOrDefault(pdf => pdf.Path.Equals(full, StringComparison.OrdinalIgnoreCase));
            if (source is null)
            {
                source = new PreviewDocument(full);
                previewDocuments.Add(source);
            }
            if (source.Pages.Count == 0 && !newSources.Contains(source)) newSources.Add(source);
            first ??= source;
        }
        PreviewSources.SelectedItem = first;
        if (newSources.Count > 0) await LoadPreviewDocumentsAsync(newSources.ToArray(), "");
        else RefreshDocumentWorkspace();
    }

    private async Task LoadPreviewDocumentsAsync(PreviewDocument[] sources, string password)
    {
        await WithBusy("Rendering page previews…", async () =>
        {
            foreach (var source in sources) source.Error = null;
            RefreshDocumentWorkspace();
            var response = await InspectDocumentFilesAsync(sources.Select(source => source.Path).ToArray(), "", password);
            var imported = response.GetProperty("pages").EnumerateArray().Select(item => ReadImportedPage(item, password))
                .ToLookup(page => page.SourcePath, StringComparer.OrdinalIgnoreCase);
            var fileErrors = response.GetProperty("fileErrors").EnumerateArray().ToDictionary(
                item => item.GetProperty("sourcePath").GetString()!, item => item.GetProperty("message").GetString()!, StringComparer.OrdinalIgnoreCase);
            foreach (var source in sources)
            {
                foreach (var page in imported[source.Path])
                {
                    var card = new DocumentPage(page, preview: true);
                    card.PropertyChanged += DocumentPageChanged;
                    source.Pages.Add(card);
                }
                source.Error = fileErrors.GetValueOrDefault(source.Path);
                source.UpdateDisplayName();
            }
            if (ActivePreview?.Pages.Count > 0) DocumentCards.SelectedIndex = 0;
            RefreshDocumentWorkspace();
            var count = sources.Sum(source => source.Pages.Count);
            var errors = sources.Count(source => source.Error is not null);
            SetStatus(errors > 0 ? $"Loaded {count} pages. {errors} PDF(s) need attention." : $"Preview ready for {count} {(count == 1 ? "page" : "pages")}.");
        });
        RefreshDocumentWorkspace();
    }

    private async void RetryPreviewSource(object sender, RoutedEventArgs e)
    {
        if (busy || ActivePreview is not { } source) return;
        var password = PreviewPassword.Password;
        PreviewPassword.Clear();
        await LoadPreviewDocumentsAsync([source], password);
    }

    private void PreviewSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && IsPdfPreview) ShowDocumentWorkspace();
    }

    private void RemovePreviewSource(object sender, RoutedEventArgs e)
    {
        if (ActivePreview is not { } source) return;
        var index = PreviewSources.SelectedIndex;
        foreach (var page in source.Pages) page.PropertyChanged -= DocumentPageChanged;
        previewDocuments.Remove(source);
        PreviewSources.SelectedIndex = Math.Min(index, previewDocuments.Count - 1);
        RefreshDocumentWorkspace();
    }

    private void DocumentPageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentPage.Included)) RefreshDocumentWorkspace();
    }

    private void CheckAllPreviews(object sender, RoutedEventArgs e) => SetPreviewChecks(_ => true, "");
    private void ClearPreviews(object sender, RoutedEventArgs e) => SetPreviewChecks(_ => false, "");

    private void SetPreviewChecks(Func<DocumentPage, bool> check, string range)
    {
        if (ActivePreview is not { } pdf) return;
        updatingDocumentSelection = true;
        foreach (var page in pdf.Pages) page.Included = check(page);
        pdf.Range = PreviewRange.Text = range;
        updatingDocumentSelection = false;
        RefreshDocumentWorkspace();
    }

    private async void ApplyPreviewRange(object sender, RoutedEventArgs e)
    {
        if (busy || ActivePreview is not { Pages.Count: > 0 } pdf) return;
        var selection = PreviewRange.Text;
        await WithBusy("Selecting pages…", async () =>
        {
            var result = await engine.RunAsync(new { operation = "select_pages", selection, count = pdf.Pages.Count }, lifetime.Token);
            var frames = result.GetProperty("frames").EnumerateArray().Select(frame => frame.GetInt32()).ToHashSet();
            SetPreviewChecks(page => frames.Contains(page.Source.Frame), selection);
            SetStatus($"Checked {frames.Count} page(s) in {Path.GetFileName(pdf.Path)}.");
        });
    }

    private async void ExportDocument(object sender, RoutedEventArgs e) => await ExportDocumentAsync();

    private async Task ExportDocumentAsync()
    {
        if (busy) return;
        if (IsPdfToWord) await ExportCheckedWordAsync();
        else if (IsPdfPreview) await ExportCheckedImagesAsync();
        else if (IsOrganizer && DocumentPages.Count > 0) await ExportOrganizedPagesAsync(DocumentPages.ToArray());
    }

    private PdfExportInput[] CheckedPdfInputs() =>
        previewDocuments.Select(source => source.Pages.Where(page => page.Included).ToArray())
            .Where(group => group.Length > 0)
            .Select(group => new PdfExportInput(
                group[0].Source.Path, group[0].Source.SourcePath, group[0].Source.Password,
                group.Select(page => page.Source.Frame).ToArray())).ToArray();

    private sealed record PdfExportInput(string Path, string SourcePath, string Password, int[] Frames);

    private async Task ExportCheckedImagesAsync()
    {
        var documents = CheckedPdfInputs();
        if (documents.Length == 0) return;
        var picker = new OpenFolderDialog { Title = "Choose a folder for the page images" };
        if (picker.ShowDialog(this) != true) return;
        var request = new
        {
            operation = "batch", kind = "pdf-images", folder = picker.FolderName, documents,
            dpi = int.Parse(Option(PreviewDpi)), format = Option(PreviewFormat)
        };
        await WithBusy("Exporting checked pages…", async () =>
        {
            var result = await engine.RunAsync(request, lifetime.Token, WorkProgress());
            var results = result.GetProperty("results").EnumerateArray().ToArray();
            if (results.Length > 0)
            {
                var count = results.Sum(item => item.GetProperty("count").GetInt32());
                var output = results.Length == 1 ? results[0].GetProperty("path").GetString()! : picker.FolderName;
                PublishResult(output, $"Exported {count} {(count == 1 ? "page image" : "page images")}.");
            }
            else SetStatus("No page images were exported.");
            ShowErrors(ReadErrors(result), "PDFs that could not be converted");
        });
    }

    private async void ExportDocumentSelection(object sender, RoutedEventArgs e)
    {
        var selection = SelectedInDocumentOrder();
        if (!busy && selection.Length > 0) await ExportOrganizedPagesAsync(selection);
    }

    private async Task ExportOrganizedPagesAsync(DocumentPage[] selected)
    {
        var name = Path.GetFileNameWithoutExtension(selected[0].Source.SourcePath);
        var sourcePaths = DocumentPages.Select(card => card.Source.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        await SavePagesAsync(selected.Select(page => page.ExportInput()).ToArray(), sourcePaths,
            true, $"{name} {(selected.Length < DocumentPages.Count ? "selected pages" : mode == "organize-pdf" ? "organized" : "document")}");
    }

    private sealed class PreviewDocument(string path) : INotifyPropertyChanged
    {
        public string Path { get; } = path;
        public ObservableCollection<DocumentPage> Pages { get; } = [];
        public string? Error { get; set; }
        public string Range { get; set; } = "";
        public string DisplayName => $"{System.IO.Path.GetFileName(Path)}{(Pages.Count > 0 ? $" · {Pages.Count} pages" : Error is not null ? " · Preview unavailable" : "")}";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void UpdateDisplayName() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
    }
}
