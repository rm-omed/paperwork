using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace Paperwork;

public partial class MainWindow : Window
{
    private const string ImagesFilter = "Images|*.jpg;*.jpeg;*.jfif;*.png;*.webp;*.tif;*.tiff;*.bmp|All files|*.*";
    private const string PdfFilter = "PDF files|*.pdf";
    private const string ImportFilter = "Photos and PDFs|*.jpg;*.jpeg;*.jfif;*.png;*.webp;*.tif;*.tiff;*.bmp;*.pdf|" + PdfFilter + "|" + ImagesFilter;
    private static readonly Brush SelectedNav = BrushOf("#443367");
    private static readonly Brush IdleNav = BrushOf("#241E34");
    private static readonly Brush MutedNavText = BrushOf("#D7D0E9");
    private static readonly Brush CropStroke = BrushOf("#8D65FB");
    private static readonly Brush CropShade = BrushOf("#88241B35");
    private static readonly Brush ImageShadow = BrushOf("#24190F30");
    private readonly ObservableCollection<ScanPage> pages = [];
    private readonly Dictionary<string, ObservableCollection<UtilityFile>> utilityQueues = new()
    {
        ["pdf-compress"] = [], ["image-compress"] = []
    };
    private readonly string session = Directory.CreateTempSubdirectory("paperwork-").FullName;
    private readonly Engine engine = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private string mode = "studio";
    private bool ready, busy, syncingSliders, originalView, startingPreview;
    private string? resultPath;
    private PdfExportSettings exportSettings = new();
    private Point[]? cornerDraft;
    private int draggedCorner = -1;
    private Rect imageBounds;
    private int previewZoom = 1;
    private Vector previewPan;
    private Point? panAnchor;
    private Vector panStart;
    private ScanPage? Current => PageQueue.SelectedItem as ScanPage;
    private bool IsStudio => mode == "studio";
    private bool IsDocumentWorkspace => IsOrganizer || IsPdfPreview;
    private bool IsCompression => mode is "pdf-compress" or "image-compress";
    private ObservableCollection<UtilityFile> CurrentFiles => utilityQueues[mode];

    public MainWindow()
    {
        InitializeComponent();
        PageQueue.ItemsSource = pages;
        PreviewSources.ItemsSource = previewDocuments;
        previewTimer.Tick += PreviewTimerTick;
        ready = true;
        SetMode("studio");
        RefreshEditor();
        QualityChanged(this, new RoutedPropertyChangedEventArgs<double>(0, ImageQuality.Value));
        UpdatePresetHint();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (busy)
        {
            e.Cancel = true;
            MessageBox.Show(this, "Wait for the current operation to finish, or close the scanner dialog.", "Paperwork", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        previewTimer.Stop();
        lifetime.Cancel();
        try { Directory.Delete(session, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        base.OnClosed(e);
    }

    private static Brush BrushOf(string color)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
        brush.Freeze();
        return brush;
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
    private static string Option(ComboBox control) => (string)((ComboBoxItem)control.SelectedItem).Tag;
    private string TempPath(string suffix) => Path.Combine(session, Guid.NewGuid().ToString("N") + suffix);

    private void Navigate(object sender, RoutedEventArgs e) => SetMode((string)((Button)sender).Tag);

    private void SetMode(string next)
    {
        var changed = mode != next;
        mode = next;
        foreach (Button button in Navigation.Children)
        {
            var selected = Equals(button.Tag, mode);
            button.Background = selected ? SelectedNav : IdleNav;
            button.Foreground = selected ? Brushes.White : MutedNavText;
        }
        (PageTitle.Text, PageSubtitle.Text) = mode switch
        {
            "image-pdf" => ("Images to PDF", "Arrange your photos and export them as one PDF."),
            "organize-pdf" => ("Organize PDF", "Reorder, rotate, duplicate, or extract pages from your PDFs."),
            "pdf-images" => ("PDF to images", "Preview every page and choose which images to export."),
            "pdf-word" => ("PDF to Word", "Convert checked PDF pages to Word, with offline OCR for scans."),
            "pdf-compress" => ("Compress PDF", "Reduce file size while keeping text and layout intact."),
            "image-compress" => ("Compress images", "Resize and compress a batch of photos."),
            _ => ("Scan & edit", "Turn photos and scanner captures into readable pages.")
        };
        Studio.Visibility = StudioActions.Visibility = Visible(IsStudio);
        DocumentWorkspace.Visibility = DocumentActions.Visibility = Visible(IsDocumentWorkspace);
        Utilities.Visibility = Visible(IsCompression);
        if (changed)
        {
            SetStatus("Ready", clearResult: true);
            UtilityResult.Visibility = Visibility.Collapsed;
        }
        if (IsStudio)
        {
            RefreshEditor();
            return;
        }
        if (IsDocumentWorkspace)
        {
            ShowDocumentWorkspace();
            return;
        }
        UtilityQueue.ItemsSource = CurrentFiles;
        UtilityEmptyTitle.Text = mode == "image-compress" ? "Choose image files" : "Choose PDF files";
        FormatControls.Visibility = Visible(mode != "pdf-compress");
        ImageCompressControls.Visibility = Visible(mode == "image-compress");
        PdfCompressControls.Visibility = Visible(mode == "pdf-compress");
        RefreshUtility();
    }

    private string[] ChooseFiles(bool images, bool studio = false)
    {
        var dialog = new OpenFileDialog { Filter = studio ? ImportFilter : images ? ImagesFilter : PdfFilter, Multiselect = true, CheckFileExists = true };
        return dialog.ShowDialog(this) == true ? dialog.FileNames : [];
    }

    private async void AddPhotos(object sender, RoutedEventArgs e)
    {
        if (!busy) await AddPhotosAsync(ChooseFiles(true, studio: true));
    }

    private async Task AddPhotosAsync(string[] paths)
    {
        if (paths.Length == 0) return;
        var pdfCount = paths.Count(path => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase));
        if (pdfCount == 0)
        {
            await WithBusy($"Importing {paths.Length} file(s)…", () => ImportPagesAsync(paths, false));
            return;
        }
        var options = new PdfOptionsWindow(pdfCount) { Owner = this };
        if (options.ShowDialog() == true)
            await WithBusy($"Importing {paths.Length} file(s)…", () => ImportPagesAsync(paths, false, options.Selection, options.Password));
    }

    private async Task ImportPagesAsync(string[] paths, bool scanned, string selection = "", string password = "")
    {
        var folder = Directory.CreateDirectory(TempPath(""));
        var response = await engine.RunAsync(new { operation = "inspect", paths, folder = folder.FullName, selection, password }, lifetime.Token, WorkProgress());
        var previousCount = pages.Count;
        foreach (var item in response.GetProperty("pages").EnumerateArray())
        {
            var page = ReadImportedPage(item, password, scanned ? $"Scan {pages.Count + 1}" : null);
            if (scanned) page.Edits = new(Mode: "color");
            pages.Add(page);
        }
        if (pages.Count > previousCount)
        {
            RefreshPageNumbers();
            PageQueue.SelectedIndex = previousCount;
            PageQueue.ScrollIntoView(Current);
        }
        var count = pages.Count - previousCount;
        var errors = ReadErrors(response);
        SetStatus(count == 0 ? "No pages imported." : $"Added {count} {(count == 1 ? "page" : "pages")}.");
        ShowErrors(errors, "Some files could not be imported");
    }

    private static ScanPage ReadImportedPage(JsonElement item, string password, string? displayName = null)
    {
        var isPdf = item.GetProperty("isPdf").GetBoolean();
        return new ScanPage(
            item.GetProperty("path").GetString()!, item.GetProperty("sourcePath").GetString()!, item.GetProperty("frame").GetInt32(),
            displayName ?? item.GetProperty("name").GetString()!,
            item.GetProperty("preview").GetString()!, item.GetProperty("width").GetInt32(), item.GetProperty("height").GetInt32(),
            isPdf, isPdf ? password : "");
    }

    private async void Scan(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        await WithBusy("Waiting for the Windows scanner dialog…", async () =>
        {
            var target = TempPath(".png");
            if (await WindowsScanner.AcquireAsync(target))
                await ImportPagesAsync([target], true);
            else
                SetStatus("Scan canceled.");
        });
    }

    private void SelectPage(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        foreach (var previous in e.RemovedItems.OfType<ScanPage>())
        {
            previous.ClearBitmaps();
        }
        cornerDraft = null;
        originalView = false;
        previewZoom = 1;
        previewPan = default;
        DragEnded();
        RefreshEditor();
    }

    private void RefreshPageNumbers()
    {
        for (int index = 0; index < pages.Count; index++) pages[index].SetNumber(index + 1);
    }

    private void MovePage(object sender, RoutedEventArgs e)
    {
        var selected = PageQueue.SelectedIndex;
        var destination = selected + int.Parse((string)((Button)sender).Tag);
        if (selected < 0 || destination < 0 || destination >= pages.Count) return;
        pages.Move(selected, destination);
        PageQueue.SelectedIndex = destination;
        PageQueue.ScrollIntoView(Current);
        RefreshPageNumbers();
        RefreshEditor();
    }

    private void RemovePage(object sender, RoutedEventArgs e)
    {
        var index = PageQueue.SelectedIndex;
        if (index < 0) return;
        pages.RemoveAt(index);
        if (pages.Count > 0) PageQueue.SelectedIndex = Math.Min(index, pages.Count - 1);
        RefreshPageNumbers();
        RefreshEditor();
    }

    private void DuplicatePage(object sender, RoutedEventArgs e)
    {
        if (Current is not { } page) return;
        var index = PageQueue.SelectedIndex + 1;
        pages.Insert(index, page.Duplicate());
        RefreshPageNumbers();
        PageQueue.SelectedIndex = index;
        PageQueue.ScrollIntoView(Current);
    }

    private void RefreshEditor()
    {
        var page = Current;
        EmptyPreview.Visibility = Visible(page is null);
        EditedTab.IsEnabled = OriginalTab.IsEnabled = ZoomButton.IsEnabled = EditControls.IsEnabled = SaveImageButton.IsEnabled = page is not null;
        ExportPdfButton.IsEnabled = pages.Count > 0;
        StudioOcrButton.IsEnabled = pages.Count > 0;
        var index = PageQueue.SelectedIndex;
        MoveLeftButton.IsEnabled = index > 0;
        MoveRightButton.IsEnabled = index >= 0 && index < pages.Count - 1;
        RemovePageButton.IsEnabled = DuplicatePageButton.IsEnabled = index >= 0;
        CleanAllButton.IsEnabled = pages.Count > 1;
        UpdateZoomButton();
        PageCount.Text = pages.Count == 0 ? "Pages" : pages.Count == 1 ? "1 page" : $"{pages.Count} pages";
        PreviewTitle.Text = page?.Name ?? "Page preview";
        CornerButton.Content = cornerDraft is null ? "Adjust corners" : "Apply crop";
        CornerActions.Visibility = Visible(cornerDraft is not null);
        syncingSliders = true;
        StraightenSlider.Value = page?.Edits.Straighten ?? 0;
        BrightnessSlider.Value = page?.Edits.Brightness ?? 0;
        ContrastSlider.Value = page?.Edits.Contrast ?? 0;
        InkSlider.Value = page?.Edits.InkBias ?? 0;
        CropShape.SelectedIndex = CropShape.Items.Cast<ComboBoxItem>().TakeWhile(item => !Equals(item.Tag, page?.Edits.PaperShape ?? "auto")).Count();
        syncingSliders = false;
        InkControls.Visibility = Visible(page?.Edits.Mode == "binary");
        UpdateSliderLabels();
        foreach (Button button in FilterButtons.Children)
            MarkSelected(button, Equals(button.Tag, page?.Edits.Mode));
        MarkSelected(EditedTab, !originalView && cornerDraft is null);
        MarkSelected(OriginalTab, originalView || cornerDraft is not null);
        UpdatePreviewCaption();
        DrawPreview();
        RequestPreview();
    }

    private void UpdatePreviewCaption()
    {
        var page = Current;
        PreviewCaption.Text = page is null
            ? "PDF, JPG, PNG, WebP, TIFF and BMP"
            : cornerDraft is not null
                ? "Drag each corner to the paper edge, then apply the crop."
                : page.IsPdf
                    ? $"PDF page {page.Frame + 1} · {page.Width:N0} × {page.Height:N0} pt"
                    : $"{page.Width:N0} × {page.Height:N0} px original";
    }

    private void MarkSelected(Button button, bool selected)
    {
        button.Background = selected ? (Brush)FindResource("Tint") : Brushes.White;
        button.Foreground = (Brush)FindResource(selected ? "Accent" : "Ink");
    }

    private void ShowEdited(object sender, RoutedEventArgs e)
    {
        if (cornerDraft is not null) return;
        originalView = false;
        RefreshEditor();
    }

    private void ShowOriginal(object sender, RoutedEventArgs e)
    {
        if (cornerDraft is not null) return;
        originalView = true;
        RefreshEditor();
    }

    private void SetFilter(object sender, RoutedEventArgs e)
    {
        if (Current is { } page) ChangeEdits(page.Edits with { Mode = (string)((Button)sender).Tag });
    }

    private void CropShapeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && !syncingSliders && Current is { } page)
            ChangeEdits(page.Edits with { PaperShape = Option(CropShape) });
    }

    private void Rotate(object sender, RoutedEventArgs e)
    {
        if (Current is { } page)
            ChangeEdits(page.Edits with { Rotation = (page.Edits.Rotation + int.Parse((string)((Button)sender).Tag) + 360) % 360 });
    }

    private void Flip(object sender, RoutedEventArgs e)
    {
        if (Current is { } page) ChangeEdits(page.Edits with { Flip = !page.Edits.Flip });
    }

    private void ResetEdits(object sender, RoutedEventArgs e)
    {
        cornerDraft = null;
        ChangeEdits(new());
        SetStatus("Page edits reset.");
    }

    private void SlidersChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || syncingSliders || Current is not { } page) return;
        page.Edits = page.Edits with
        {
            Straighten = StraightenSlider.Value,
            Brightness = (int)Math.Round(BrightnessSlider.Value),
            Contrast = (int)Math.Round(ContrastSlider.Value),
            InkBias = (int)Math.Round(InkSlider.Value)
        };
        UpdateSliderLabels();
        if (originalView && cornerDraft is null)
        {
            originalView = false;
            MarkSelected(EditedTab, true);
            MarkSelected(OriginalTab, false);
        }
        RequestPreview();
    }

    private void UpdateSliderLabels()
    {
        StraightenValue.Text = $"{StraightenSlider.Value:0.##}°";
        BrightnessValue.Text = $"{BrightnessSlider.Value:+0;-0;0}";
        ContrastValue.Text = $"{ContrastSlider.Value:+0;-0;0}";
        InkValue.Text = $"{InkSlider.Value:+0;-0;0}";
    }

    private void ChangeEdits(PageEdits edits)
    {
        if (Current is not { } page) return;
        page.Edits = edits;
        originalView = false;
        RefreshEditor();
    }

    private async void AutoScan(object sender, RoutedEventArgs e)
    {
        if (Current is { } page && !busy) await CleanPagesAsync([page]);
    }

    private async void CleanPhotos(object sender, RoutedEventArgs e)
    {
        var photos = pages.Where(page => !page.IsPdf).ToArray();
        if (photos.Length == pages.Count || photos.Length == 0)
        {
            await CleanPagesAsync(pages.ToArray());
            return;
        }
        var menu = new ContextMenu { PlacementTarget = CleanAllButton };
        var photosItem = new MenuItem { Header = "Clean photos and scanner captures" };
        var allItem = new MenuItem { Header = "Clean every page, including PDFs" };
        photosItem.Click += async (_, _) => await CleanPagesAsync(photos);
        allItem.Click += async (_, _) => await CleanPagesAsync(pages.ToArray());
        menu.Items.Add(photosItem);
        menu.Items.Add(allItem);
        menu.IsOpen = true;
    }

    private async Task CleanPagesAsync(ScanPage[] selected)
    {
        if (busy || selected.Length == 0) return;
        if (cornerDraft is not null)
        {
            SetStatus("Apply or cancel the corner adjustment before cleaning.");
            return;
        }
        await WithBusy("Analyzing document pages…", async () =>
        {
            var request = new { operation = "clean", pages = selected.Select(page => page.Input()).ToArray() };
            var response = await engine.RunAsync(request, lifetime.Token, WorkProgress());
            var count = 0;
            var cropped = 0;
            foreach (var result in response.GetProperty("results").EnumerateArray())
            {
                var page = selected[result.GetProperty("index").GetInt32()];
                var found = result.GetProperty("corners");
                var corners = found.ValueKind == JsonValueKind.Array ? found.Deserialize<double[][]>() : null;
                if (corners is not null) cropped++;
                page.Edits = page.Edits with
                {
                    Mode = page.Edits.Mode == "original" ? "color" : page.Edits.Mode,
                    Corners = corners ?? page.Edits.Corners,
                    Straighten = result.GetProperty("straighten").GetDouble()
                };
                count++;
            }
            originalView = false;
            RefreshEditor();
            SetStatus(count == 0 ? "No pages were cleaned." : count == 1
                ? cropped == 1 ? "Paper cropped and enhanced." : "Page enhanced. Use Adjust corners if the paper needs a crop."
                : $"Enhanced {count} pages and detected {cropped} new page boundaries.");
            ShowErrors(ReadErrors(response), "Some pages could not be cleaned");
        });
    }

    private static Point[] FullPage() => [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];

    private void ToggleCorners(object sender, RoutedEventArgs e)
    {
        if (Current is not { } page) return;
        if (cornerDraft is null)
        {
            cornerDraft = page.Edits.Corners?.Select(p => new Point(p[0], p[1])).ToArray() ?? FullPage();
            RefreshEditor();
            return;
        }
        for (var i = 0; i < 4; i++)
        {
            var edge = cornerDraft[(i + 1) % 4] - cornerDraft[i];
            var next = cornerDraft[(i + 2) % 4] - cornerDraft[(i + 1) % 4];
            if (Vector.CrossProduct(edge, next) <= 0.0002)
            {
                SetStatus("Place the four corners in order without crossing the edges.");
                return;
            }
        }
        var polygonArea = Enumerable.Range(0, 4).Sum(i =>
            cornerDraft[i].X * cornerDraft[(i + 1) % 4].Y - cornerDraft[i].Y * cornerDraft[(i + 1) % 4].X) / 2;
        if (polygonArea <= 0.003)
        {
            SetStatus("The crop is too small. Move the corners farther apart.");
            return;
        }
        var corners = cornerDraft.SequenceEqual(FullPage()) ? null : cornerDraft.Select(point => new[] { point.X, point.Y }).ToArray();
        cornerDraft = null;
        ChangeEdits(page.Edits with { Corners = corners });
        SetStatus("Crop applied.");
    }

    private void FullCorners(object sender, RoutedEventArgs e)
    {
        cornerDraft = FullPage();
        DrawPreview();
    }

    private void CancelCorners(object sender, RoutedEventArgs e)
    {
        cornerDraft = null;
        DragEnded();
        RefreshEditor();
    }

    private void PreviewResized(object sender, SizeChangedEventArgs e)
    {
        if (ready) DrawPreview();
    }

    private void DrawPreview()
    {
        Preview.Children.Clear();
        imageBounds = Rect.Empty;
        if (Current is not { } page || Preview.ActualWidth < 33 || Preview.ActualHeight < 33) return;
        var original = page.Original ?? page.Thumbnail;
        var bitmap = originalView || cornerDraft is not null ? original : page.Rendered ?? original;
        var scale = Math.Min((Preview.ActualWidth - 40) / bitmap.PixelWidth, (Preview.ActualHeight - 34) / bitmap.PixelHeight);
        if (scale <= 0) return;
        scale *= previewZoom;
        var width = bitmap.PixelWidth * scale;
        var height = bitmap.PixelHeight * scale;
        var panX = Math.Max(0, (width - Preview.ActualWidth) / 2 + (previewZoom > 1 ? 22 : 0));
        var panY = Math.Max(0, (height - Preview.ActualHeight) / 2 + (previewZoom > 1 ? 22 : 0));
        var left = (Preview.ActualWidth - width) / 2 + Math.Clamp(previewPan.X, -panX, panX);
        var top = (Preview.ActualHeight - height) / 2 + Math.Clamp(previewPan.Y, -panY, panY);
        imageBounds = new Rect(left, top, width, height);
        Place(new Rectangle { Width = width + 2, Height = height + 2, Fill = ImageShadow }, left + 3, top + 4);
        var previewImage = new Image { Source = bitmap, Width = width, Height = height, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(previewImage, BitmapScalingMode.HighQuality);
        Place(previewImage, left, top);
        if (cornerDraft is null) return;
        var points = cornerDraft.Select(ProjectCorner).ToArray();
        var hole = new PathGeometry([new PathFigure(points[0], [new PolyLineSegment(points.Skip(1), true)], true)]);
        var shade = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(imageBounds), hole);
        Preview.Children.Add(new System.Windows.Shapes.Path { Data = shade, Fill = CropShade, IsHitTestVisible = false });
        Preview.Children.Add(new Polygon { Points = new PointCollection(points), Stroke = CropStroke, StrokeThickness = 2.3, IsHitTestVisible = false });
        foreach (var point in points)
            Place(new Ellipse { Width = 15, Height = 15, Fill = Brushes.White, Stroke = CropStroke, StrokeThickness = 2.5 }, point.X - 7.5, point.Y - 7.5);
    }

    private void Place(UIElement element, double left, double top)
    {
        Canvas.SetLeft(element, left);
        Canvas.SetTop(element, top);
        Preview.Children.Add(element);
    }

    private Point ProjectCorner(Point point) => new(imageBounds.Left + point.X * imageBounds.Width, imageBounds.Top + point.Y * imageBounds.Height);

    private void ZoomPreview(object sender, RoutedEventArgs e)
    {
        previewZoom = previewZoom % 3 + 1;
        if (previewZoom == 1) previewPan = default;
        UpdateZoomButton();
        DrawPreview();
    }

    private void UpdateZoomButton()
    {
        ZoomButton.Content = previewZoom == 1 ? "Fit" : $"{previewZoom}×";
        Preview.Cursor = previewZoom == 1 ? Cursors.Arrow : Cursors.SizeAll;
    }

    private void CornerDown(object sender, MouseButtonEventArgs e)
    {
        if (cornerDraft is null)
        {
            PanDown(sender, e);
            return;
        }
        if (imageBounds.IsEmpty) return;
        var pointer = e.GetPosition(Preview);
        var closest = Enumerable.Range(0, 4).MinBy(index => (pointer - ProjectCorner(cornerDraft[index])).LengthSquared);
        if ((pointer - ProjectCorner(cornerDraft[closest])).Length > 21) return;
        draggedCorner = closest;
        Preview.CaptureMouse();
        e.Handled = true;
    }

    private void CornerMove(object sender, MouseEventArgs e)
    {
        if (panAnchor is { } start)
        {
            previewPan = panStart + (e.GetPosition(Preview) - start);
            DrawPreview();
            return;
        }
        if (draggedCorner < 0 || cornerDraft is null || imageBounds.IsEmpty) return;
        var pointer = e.GetPosition(Preview);
        cornerDraft[draggedCorner] = new Point(
            Math.Clamp((pointer.X - imageBounds.Left) / imageBounds.Width, 0, 1),
            Math.Clamp((pointer.Y - imageBounds.Top) / imageBounds.Height, 0, 1));
        DrawPreview();
    }

    private void CornerUp(object sender, MouseButtonEventArgs e) => DragEnded();
    private void CornerCaptureLost(object sender, MouseEventArgs e)
    {
        draggedCorner = -1;
        panAnchor = null;
    }

    private void PanDown(object sender, MouseButtonEventArgs e)
    {
        if (previewZoom == 1 || imageBounds.IsEmpty || draggedCorner >= 0) return;
        panAnchor = e.GetPosition(Preview);
        panStart = previewPan;
        Preview.CaptureMouse();
        e.Handled = true;
    }

    private void DragEnded()
    {
        draggedCorner = -1;
        panAnchor = null;
        if (Preview.IsMouseCaptured) Preview.ReleaseMouseCapture();
    }

    private void RequestPreview()
    {
        previewTimer.Stop();
        if (Current is not { } page || !IsStudio) return;
        if (!page.IsModified && page.Rendered is not null)
        {
            page.Rendered = null;
            page.RenderedEdits = page.Edits;
            DrawPreview();
        }
        if (page.Original is null || (page.IsModified && page.RenderedEdits != page.Edits && !originalView && cornerDraft is null))
            previewTimer.Start();
    }

    private async void PreviewTimerTick(object? sender, EventArgs e)
    {
        previewTimer.Stop();
        if (startingPreview || Current is not { } page || !IsStudio) return;
        var edits = page.Edits;
        var destination = TempPath(".png");
        var originalDestination = page.Original is null ? TempPath(".png") : null;
        var input = page.Input();
        if (originalView || cornerDraft is not null) input = input with { Modified = false };
        startingPreview = true;
        try
        {
            await engine.RunAsync(new { operation = "preview", page = input, destination, originalDestination }, lifetime.Token);
            if (Current == page)
            {
                if (originalDestination is not null) page.Original = ReadBitmap(originalDestination);
                if (page.Edits == edits && input.Modified)
                {
                    page.Rendered = ReadBitmap(destination);
                    page.RenderedEdits = edits;
                }
                DrawPreview();
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (Current == page && page.Edits == edits)
            {
                page.Original ??= page.Thumbnail;
                page.RenderedEdits = edits;
                if (!busy) SetStatus($"Preview unavailable. {error.Message}");
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            startingPreview = false;
            File.Delete(destination);
            if (originalDestination is not null) File.Delete(originalDestination);
            if (!lifetime.IsCancellationRequested) RequestPreview();
        }
    }

    private async void ExportPdf(object sender, RoutedEventArgs e) => await ExportAsync(true);
    private async void SaveImage(object sender, RoutedEventArgs e) => await ExportAsync(false);

    private async Task ExportAsync(bool pdf)
    {
        if (busy || pages.Count == 0 || (!pdf && Current is null)) return;
        if (cornerDraft is not null)
        {
            SetStatus("Apply or cancel the corner adjustment before exporting.");
            return;
        }
        var selected = pdf ? pages.ToArray() : [Current!];
        var baseName = Path.GetFileNameWithoutExtension(selected[0].SourcePath);
        var defaultName = selected[0].Name.StartsWith("Scan ", StringComparison.Ordinal) ? "Scan" : $"{baseName} {(pdf ? "document" : "edited")}";
        await SavePagesAsync(selected.Select(page => page.Input()).ToArray(), pages.Select(page => page.SourcePath).Distinct().ToArray(),
            pdf, defaultName);
    }

    private async Task SavePagesAsync(PageInput[] exportPages, string[] sourcePaths, bool pdf, string defaultName)
    {
        if (pdf)
        {
            var languages = await GetOcrLanguagesAsync();
            var options = new PdfOptionsWindow(exportSettings, exportPages.Length, exportPages.Any(page => page.IsPdf),
                exportPages.Any(page => !page.IsPdf || page.Modified), languages) { Owner = this };
            if (options.ShowDialog() != true) return;
            exportSettings = options.Settings;
        }
        var dialog = new SaveFileDialog
        {
            Filter = pdf ? "PDF document|*.pdf" : "PNG image|*.png|JPEG image|*.jpg|WebP image|*.webp",
            FileName = defaultName,
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        var format = Path.GetExtension(dialog.FileName).ToLowerInvariant() switch
        {
            ".pdf" when pdf => "PDF",
            ".jpg" or ".jpeg" when !pdf => "JPEG",
            ".webp" when !pdf => "WEBP",
            ".png" when !pdf => "PNG",
            _ => null
        };
        if (format is null)
        {
            ShowErrors([pdf ? "Use a .pdf file extension." : "Use a .png, .jpg, or .webp file extension."], "Choose an output format");
            return;
        }
        await WithBusy(pdf ? $"Exporting {exportPages.Length} PDF page(s)…" : "Saving the image…", async () =>
        {
            var output = await engine.RunAsync(new
            {
                operation = "export", destination = dialog.FileName, format, paper = exportSettings.Paper,
                detail = exportSettings.Detail, margin = exportSettings.Margin, quality = 94, pages = exportPages, sourcePaths,
                ocrLanguage = pdf ? exportSettings.OcrLanguage : null
            }, lifetime.Token, WorkProgress());
            var message = $"Saved {Path.GetFileName(dialog.FileName)}";
            if (output.GetProperty("ocr") is { ValueKind: JsonValueKind.Object } stats)
            {
                var recognized = stats.GetProperty("recognized").GetInt32();
                var empty = stats.GetProperty("empty").GetInt32();
                message += $" · Text added to {recognized} page(s).";
                if (empty > 0) message += $" {empty} page(s) had no recognized text.";
            }
            PublishResult(output.GetProperty("path").GetString()!, message);
        });
    }

    private void AddUtilityFiles(object sender, RoutedEventArgs e) => AddUtilities(ChooseFiles(mode == "image-compress"));

    private void AddUtilities(string[] paths)
    {
        if (busy || !IsCompression) return;
        var skipped = 0;
        foreach (var path in paths)
        {
            if (!File.Exists(path) || (mode != "image-compress" && !Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)))
            {
                skipped++;
                continue;
            }
            if (CurrentFiles.Any(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
            var file = new FileInfo(path);
            CurrentFiles.Add(new(path, file.Name, HumanSize(file.Length)));
        }
        UtilityResult.Visibility = Visibility.Collapsed;
        RefreshUtility();
        if (skipped > 0) SetStatus($"Skipped {skipped} unsupported file(s).");
    }

    private void UtilitySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && IsCompression) RefreshUtility();
    }

    private void RemoveUtilityFile(object sender, RoutedEventArgs e)
    {
        if (UtilityQueue.SelectedItem is UtilityFile item) CurrentFiles.Remove(item);
        RefreshUtility();
    }

    private void RefreshUtility()
    {
        var count = CurrentFiles.Count;
        UtilityEmpty.Visibility = Visible(count == 0);
        UtilityCount.Text = count == 0 ? "Files" : count == 1 ? "1 file" : $"{count} files";
        RemoveFileButton.IsEnabled = UtilityQueue.SelectedItem is UtilityFile;
        RunUtilityButton.IsEnabled = count > 0;
        RefreshFormatOptions();
    }

    private void FormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        RefreshFormatOptions();
    }

    private void RefreshFormatOptions()
    {
        var quality = Option(ImageFormat) != "PNG";
        QualityLabel.Visibility = ImageQuality.Visibility = Visible(quality);
    }

    private void QualityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ready) QualityValue.Text = $"{(int)e.NewValue}%";
    }

    private void PresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready) UpdatePresetHint();
    }

    private void UpdatePresetHint()
    {
        PresetHint.Text = Option(PdfPreset) switch
        {
            "lossless" => "Recompresses PDF data without changing image quality.",
            "small" => "Reduces large embedded images more aggressively. Text remains selectable where present.",
            _ => "Reduces large embedded images and keeps contained text and vector graphics."
        };
    }

    private async void RunUtility(object sender, RoutedEventArgs e)
    {
        if (busy || CurrentFiles.Count == 0) return;
        var dialog = new OpenFolderDialog { Title = "Choose an output folder" };
        if (dialog.ShowDialog(this) != true) return;
        var paths = CurrentFiles.Select(item => item.Path).ToArray();
        var format = Option(ImageFormat);
        var suffix = mode == "pdf-compress" ? ".pdf" : format switch { "JPEG" => ".jpg", "WEBP" => ".webp", _ => ".png" };
        var request = new
        {
            operation = "batch", kind = mode, folder = dialog.FolderName, paths, format, suffix,
            quality = (int)ImageQuality.Value, maxSide = int.Parse(Option(ImageMaxSide)), preset = Option(PdfPreset)
        };
        await WithBusy($"Processing {paths.Length} file(s)…", async () =>
        {
            var response = await engine.RunAsync(request, lifetime.Token, WorkProgress());
            var results = response.GetProperty("results").EnumerateArray().ToArray();
            var errors = ReadErrors(response);
            var detail = CompressionSummary(results);
            UtilityResult.Text = errors.Length > 0 ? $"{detail} {errors.Length} file(s) could not be processed." : detail;
            UtilityResult.Visibility = Visibility.Visible;
            if (results.Length > 0) PublishResult(dialog.FolderName, detail);
            else SetStatus("No files were processed.");
            ShowErrors(errors, "Files that could not be processed");
        });
    }

    private static string CompressionSummary(JsonElement[] results)
    {
        var before = results.Sum(item => item.GetProperty("before").GetInt64());
        var after = results.Sum(item => item.GetProperty("after").GetInt64());
        var size = $"{HumanSize(before)} → {HumanSize(after)}";
        if (results.Length == 0) return "No output saved.";
        if (after < before) return $"Saved {results.Length} file(s). {size} · {100.0 * (before - after) / before:0.#}% smaller.";
        if (after > before) return $"Saved {results.Length} file(s). {size} · The selected format or settings increased size.";
        return $"Saved {results.Length} file(s). {size} · No size reduction.";
    }

    private static string HumanSize(long bytes) => bytes switch
    {
        >= 1_073_741_824 => $"{bytes / 1073741824.0:0.##} GB",
        >= 1_048_576 => $"{bytes / 1048576.0:0.##} MB",
        >= 1024 => $"{bytes / 1024.0:0.##} KB",
        _ => $"{bytes} B"
    };

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (IsDocumentWorkspace && e.Data.GetDataPresent(DocumentDragFormat)) return;
        e.Effects = !busy && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (busy || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        if (IsStudio) await AddPhotosAsync(paths);
        else if (IsDocumentWorkspace) await AddDocumentFilesAsync(paths);
        else AddUtilities(paths);
    }

    private async void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (busy) return;
        if (e.Key == Key.Escape && cornerDraft is not null)
        {
            CancelCorners(sender, e);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
        {
            e.Handled = true;
            if (IsStudio) await AddPhotosAsync(ChooseFiles(true, studio: true));
            else if (IsDocumentWorkspace) await AddDocumentFilesAsync(ChooseFiles(mode == "image-pdf"));
            else AddUtilityFiles(sender, e);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S && IsStudio)
        {
            e.Handled = true;
            await ExportAsync(true);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S && IsDocumentWorkspace)
        {
            e.Handled = true;
            await ExportDocumentAsync();
        }
        else if (IsOrganizer && DocumentCards.IsKeyboardFocusWithin && e.Key == Key.Delete)
        {
            e.Handled = true;
            RemoveDocumentSelection(sender, e);
        }
    }

    private async Task WithBusy(string status, Func<Task> operation, bool clearResult = true)
    {
        busy = true;
        Navigation.IsEnabled = Studio.IsEnabled = StudioActions.IsEnabled = Utilities.IsEnabled =
            DocumentWorkspace.IsEnabled = DocumentActions.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        SetStatus(status, clearResult);
        try { await operation(); }
        catch (Exception error)
        {
            SetStatus(error.Message);
            ShowErrors([error.Message], "Paperwork");
        }
        finally
        {
            busy = false;
            Navigation.IsEnabled = Studio.IsEnabled = StudioActions.IsEnabled = Utilities.IsEnabled =
                DocumentWorkspace.IsEnabled = DocumentActions.IsEnabled = true;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private static string[] ReadErrors(JsonElement result) =>
        result.GetProperty("errors").EnumerateArray().Select(item => item.GetString() ?? "").ToArray();

    private IProgress<string> WorkProgress() => new Progress<string>(message =>
    {
        if (busy) SetStatus(message);
    });

    private void ShowErrors(string[] errors, string title)
    {
        if (errors.Length == 0) return;
        var text = string.Join("\n\n", errors.Take(5));
        if (errors.Length > 5) text += $"\n\nAnd {errors.Length - 5} more.";
        MessageBox.Show(this, text, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void SetStatus(string message, bool clearResult = false)
    {
        Status.Text = message;
        Status.ToolTip = message;
        if (!clearResult) return;
        resultPath = null;
        OpenResultButton.Visibility = Visibility.Collapsed;
    }

    private void PublishResult(string path, string message)
    {
        resultPath = path;
        SetStatus(message);
        OpenResultButton.Visibility = Visibility.Visible;
    }

    private void OpenResult(object sender, RoutedEventArgs e)
    {
        if (resultPath is null) return;
        try { Process.Start(new ProcessStartInfo(resultPath) { UseShellExecute = true }); }
        catch (Exception error) { ShowErrors([error.Message], "Could not open output"); }
    }

    private static BitmapSource ReadBitmap(string path, int decodeWidth = 0)
    {
        using var stream = File.OpenRead(path);
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = stream;
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (decodeWidth > 0) image.DecodePixelWidth = decodeWidth;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private sealed class ScanPage(string path, string sourcePath, int frame, string name, string preview, int width, int height, bool isPdf, string password) : INotifyPropertyChanged
    {
        public string Path { get; } = path;
        public string SourcePath { get; } = sourcePath;
        public int Frame { get; } = frame;
        public string Name { get; } = name;
        public string Preview { get; } = preview;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public bool IsPdf { get; } = isPdf;
        public string Password { get; } = password;
        public string Label { get; private set; } = "";
        public BitmapSource Thumbnail { get; } = ReadBitmap(preview);
        public BitmapSource? Original { get; set; }
        public BitmapSource? Rendered { get; set; }
        public PageEdits? RenderedEdits { get; set; }
        public PageEdits Edits { get; set; } = new();
        public bool IsModified => (Edits.Corners is null ? Edits with { PaperShape = "auto" } : Edits) != new PageEdits();
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetNumber(int number)
        {
            Label = $"Page {number}";
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        }

        public void ClearBitmaps()
        {
            Original = null;
            Rendered = null;
            RenderedEdits = null;
        }

        public PageInput Input() => new(Path, Frame, Name, IsPdf, Password, IsModified, Edits);

        public ScanPage Duplicate() => new(Path, SourcePath, Frame, Name, Preview, Width, Height, IsPdf, Password) { Edits = Edits };
    }

    private sealed record PageEdits(string Mode = "original", double[][]? Corners = null, int Rotation = 0,
        bool Flip = false, double Straighten = 0, int Brightness = 0, int Contrast = 0, string PaperShape = "auto", int InkBias = 0);

    private sealed record PageInput(string Path, int Frame, string Name, bool IsPdf, string Password, bool Modified, PageEdits Edits, int PdfRotation = 0);

    private sealed record UtilityFile(string Path, string Name, string Summary);
}
