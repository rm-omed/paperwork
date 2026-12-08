using System.IO;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Paperwork;

public partial class MainWindow
{
    private void WordModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready) UpdateWordOptions();
    }

    private void UpdateWordOptions()
    {
        var visual = Option(WordMode) == "visual";
        WordEditableOptions.Visibility = Visible(!visual);
        WordVisualOptions.Visibility = Visible(visual);
        WordLanguage.IsEnabled = Option(WordRecognition) != "never";
        WordModeHint.Text = visual
            ? "Each original page is placed in Word as an image. Text cannot be edited."
            : "Rebuilds editable text and tables. Pages with unreadable text stay as images.";
    }

    private async Task ExportCheckedWordAsync()
    {
        var documents = CheckedPdfInputs();
        if (documents.Length == 0) return;

        string? destination = null;
        string? folder = null;
        if (documents.Length > 1 && WordSeparate.IsChecked == true)
        {
            var picker = new OpenFolderDialog { Title = "Choose a folder for the Word documents" };
            if (picker.ShowDialog(this) != true) return;
            folder = picker.FolderName;
        }
        else
        {
            var save = new SaveFileDialog
            {
                Title = "Export to Word",
                Filter = "Word document (*.docx)|*.docx",
                DefaultExt = ".docx",
                AddExtension = true,
                FileName = documents.Length == 1 ? Path.GetFileNameWithoutExtension(documents[0].SourcePath) : "Converted PDFs"
            };
            if (save.ShowDialog(this) != true) return;
            destination = save.FileName;
        }

        var options = new
        {
            mode = Option(WordMode), recognition = Option(WordRecognition), language = Option(WordLanguage),
            tables = Option(WordTables), pageBreaks = WordPageBreaks.IsChecked == true,
            normalizeArabic = WordArabic.IsChecked == true,
            dpi = int.Parse(Option(WordVisualDpi))
        };
        await WithBusy("Converting PDF pages to Word…", async () =>
        {
            var result = await engine.RunAsync(new { operation = "word", documents, destination, folder, options },
                lifetime.Token, WorkProgress());
            var outputs = result.GetProperty("results").EnumerateArray().ToArray();
            if (outputs.Length > 0)
            {
                var counts = result.GetProperty("summary");
                var files = outputs.Length == 1 ? "1 Word document" : $"{outputs.Length} Word documents";
                var tables = counts.GetProperty("tables").GetInt32();
                var ocr = counts.GetProperty("ocr").GetInt32();
                var images = counts.GetProperty("visual").GetInt32();
                var cells = counts.GetProperty("cellImages").GetInt32();
                var fallback = cells > 0 ? $" · {cells} cell image(s)" : "";
                PublishResult(outputs.Length == 1 ? outputs[0].GetProperty("path").GetString()! : folder!,
                    $"Saved {files} · {tables} editable table(s) · {ocr} OCR page(s) · {images} page image(s){fallback}");
            }
            else SetStatus("No Word documents were exported.");
            ShowErrors(ReadErrors(result), "Word conversion details");
        });
    }
}
