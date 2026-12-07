using System.Windows;
using System.Windows.Controls;

namespace Paperwork;

internal sealed record PdfExportSettings(string Paper = "a4", string Detail = "print", int Margin = 6, string? OcrLanguage = null);

public partial class PdfOptionsWindow : Window
{
    internal PdfOptionsWindow(int files)
    {
        InitializeComponent();
        Title = Heading.Text = "Import PDF pages";
        Description.Text = $"Choose which pages to add from {files} {(files == 1 ? "PDF" : "PDFs")}.";
        ExportFields.Visibility = Visibility.Collapsed;
        ConfirmButton.Content = "Import pages";
        Loaded += (_, _) => PageSelection.Focus();
    }

    internal PdfOptionsWindow(PdfExportSettings settings, int pages, bool hasPdf, bool hasImagePages, IReadOnlyList<OcrLanguageOption> languages)
    {
        InitializeComponent();
        Title = Heading.Text = "Export PDF";
        Description.Text = $"Set the output for {pages} {(pages == 1 ? "page" : "pages")}.";
        ImportFields.Visibility = Visibility.Collapsed;
        ImageExportFields.Visibility = hasImagePages ? Visibility.Visible : Visibility.Collapsed;
        ConfirmButton.Content = "Choose file name";
        ExportPaper.SelectedIndex = IndexOf(ExportPaper, settings.Paper);
        ExportDetail.SelectedIndex = IndexOf(ExportDetail, settings.Detail);
        ExportMargin.SelectedIndex = IndexOf(ExportMargin, settings.Margin.ToString());
        ExportHint.Visibility = hasPdf ? Visibility.Visible : Visibility.Collapsed;
        OcrLanguageBox.ItemsSource = languages;
        OcrLanguageBox.SelectedItem = languages.FirstOrDefault(item => item.Code == settings.OcrLanguage) ?? languages.FirstOrDefault();
        SearchablePdf.IsEnabled = languages.Count > 0;
        SearchablePdf.IsChecked = languages.Count > 0 && settings.OcrLanguage is not null;
        if (languages.Count == 0) SearchableHint.Text = "Install Paperwork with the OCR runtime to add searchable text.";
        UpdateSearchableOptions(this, new RoutedEventArgs());
        UpdateMargin();
    }

    internal string Selection => PageSelection.Text;
    internal string Password => ImportPassword.Password;
    internal PdfExportSettings Settings => new(GetTag(ExportPaper), GetTag(ExportDetail), int.Parse(GetTag(ExportMargin)),
        SearchablePdf.IsChecked == true ? (OcrLanguageBox.SelectedItem as OcrLanguageOption)?.Code : null);

    private static string GetTag(ComboBox control) => (string)((ComboBoxItem)control.SelectedItem).Tag;
    private static int IndexOf(ComboBox control, string tag) =>
        control.Items.Cast<ComboBoxItem>().TakeWhile(item => !Equals(item.Tag, tag)).Count();

    private void PaperChanged(object sender, SelectionChangedEventArgs e) => UpdateMargin();

    private void UpdateSearchableOptions(object sender, RoutedEventArgs e)
    {
        if (OcrLanguageBox is not null)
            OcrLanguageBox.Visibility = SearchablePdf.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMargin()
    {
        if (ExportMargin is not null && ExportPaper.SelectedItem is ComboBoxItem item)
            ExportMargin.IsEnabled = !Equals(item.Tag, "image");
    }

    private void Confirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
