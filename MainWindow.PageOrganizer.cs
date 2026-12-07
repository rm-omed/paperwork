using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Paperwork;

public partial class MainWindow
{
    private Point? documentDragStart;
    private DocumentPage? documentDragPage;
    private DocumentPage[]? documentDragSelection;
    private ListBoxItem? documentDropTarget;
    private DateTime nextDocumentScroll;

    private void DocumentSelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshDocumentWorkspace();

    private DocumentPage[] SelectedInDocumentOrder()
    {
        var selected = DocumentCards.SelectedItems.OfType<DocumentPage>().ToHashSet();
        return DocumentPages.Where(selected.Contains).ToArray();
    }

    private void SelectDocumentCards(IReadOnlyList<DocumentPage> selected)
    {
        updatingDocumentSelection = true;
        DocumentCards.SelectedItems.Clear();
        foreach (var page in selected) DocumentCards.SelectedItems.Add(page);
        if (selected.Count > 0) DocumentCards.ScrollIntoView(selected[0]);
        updatingDocumentSelection = false;
        RefreshDocumentWorkspace();
    }

    private static void RefreshDocumentNumbers(ObservableCollection<DocumentPage> collection)
    {
        for (var i = 0; i < collection.Count; i++) collection[i].SetNumber(i + 1);
    }

    private void MoveDocumentSelection(object sender, RoutedEventArgs e)
    {
        var step = int.Parse((string)((Button)sender).Tag);
        var selected = SelectedInDocumentOrder().ToHashSet();
        var ordered = DocumentPages.ToArray();
        if (selected.Count == 0 || ordered.Length < 2) return;
        var indices = step < 0 ? Enumerable.Range(1, ordered.Length - 1) : Enumerable.Range(0, ordered.Length - 1).Reverse();
        foreach (var index in indices)
        {
            var neighbor = index + step;
            if (selected.Contains(ordered[index]) && !selected.Contains(ordered[neighbor]))
                (ordered[index], ordered[neighbor]) = (ordered[neighbor], ordered[index]);
        }
        ApplyDocumentOrder(ordered, selected);
    }

    private void RemoveDocumentSelection(object sender, RoutedEventArgs e)
    {
        var selected = SelectedInDocumentOrder();
        if (selected.Length == 0) return;
        var nextIndex = DocumentPages.IndexOf(selected[0]);
        updatingDocumentSelection = true;
        foreach (var page in selected) DocumentPages.Remove(page);
        RefreshDocumentNumbers(DocumentPages);
        DocumentCards.SelectedIndex = Math.Min(DocumentPages.Count - 1, nextIndex);
        updatingDocumentSelection = false;
        RefreshDocumentWorkspace();
        SetStatus($"Removed {selected.Length} {(selected.Length == 1 ? "page" : "pages")} from the document.");
    }

    private void DuplicateDocumentSelection(object sender, RoutedEventArgs e)
    {
        var selected = SelectedInDocumentOrder();
        if (selected.Length == 0) return;
        var copies = selected.Select(page => page.Copy()).ToArray();
        var insertAt = DocumentPages.IndexOf(selected[^1]) + 1;
        foreach (var page in copies) DocumentPages.Insert(insertAt++, page);
        RefreshDocumentNumbers(DocumentPages);
        SelectDocumentCards(copies);
        SetStatus($"Duplicated {copies.Length} {(copies.Length == 1 ? "page" : "pages")}.");
    }

    private void RotateDocumentSelection(object sender, RoutedEventArgs e)
    {
        var degrees = int.Parse((string)((Button)sender).Tag);
        foreach (var page in SelectedInDocumentOrder()) page.Rotate(degrees);
        RefreshDocumentWorkspace();
    }

    private void OpenDocumentOrder(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SortCardsButton };
        var filename = new MenuItem { Header = "Sort by file name" };
        filename.Click += (_, _) =>
        {
            var names = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
            ApplyDocumentOrder(DocumentPages.OrderBy(page => Path.GetFileName(page.Source.SourcePath), names).ThenBy(page => page.Source.Frame).ToArray(),
                SelectedInDocumentOrder());
        };
        var reverse = new MenuItem { Header = "Reverse page order" };
        reverse.Click += (_, _) => ApplyDocumentOrder(DocumentPages.Reverse().ToArray(), SelectedInDocumentOrder());
        menu.Items.Add(filename);
        menu.Items.Add(reverse);
        menu.IsOpen = true;
    }

    private void ApplyDocumentOrder(IReadOnlyList<DocumentPage> ordered, IEnumerable<DocumentPage> reselect)
    {
        if (ordered.SequenceEqual(DocumentPages)) return;
        var selected = reselect.ToHashSet();
        updatingDocumentSelection = true;
        DocumentPages.Clear();
        foreach (var page in ordered) DocumentPages.Add(page);
        RefreshDocumentNumbers(DocumentPages);
        SelectDocumentCards(ordered.Where(selected.Contains).ToArray());
        SetStatus("Page order updated.");
    }

    private ListBoxItem? FindDocumentCard(object source) =>
        source is DependencyObject element ? ItemsControl.ContainerFromElement(DocumentCards, element) as ListBoxItem : null;

    private void RememberDocumentDrag(object sender, MouseButtonEventArgs e)
    {
        documentDragPage = IsOrganizer && !busy ? FindDocumentCard(e.OriginalSource)?.Content as DocumentPage : null;
        documentDragStart = documentDragPage is null ? null : e.GetPosition(DocumentCards);
        documentDragSelection = documentDragPage is { } page && DocumentCards.SelectedItems.Contains(page) ? SelectedInDocumentOrder() : null;
    }

    private void BeginDocumentDrag(object sender, MouseEventArgs e)
    {
        if (!IsOrganizer || documentDragPage is not { } page || documentDragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
            return;
        var point = e.GetPosition(DocumentCards);
        if (Math.Abs(point.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        documentDragStart = null;
        documentDragPage = null;
        var selection = documentDragSelection ?? (DocumentCards.SelectedItems.Contains(page) ? SelectedInDocumentOrder() : [page]);
        documentDragSelection = null;
        try
        {
            DragDrop.DoDragDrop(DocumentCards, new DataObject(DocumentDragFormat, selection), DragDropEffects.Move);
        }
        finally
        {
            ClearDocumentDropTarget();
        }
    }

    private void DocumentDragOver(object sender, DragEventArgs e)
    {
        if (!IsOrganizer || busy || !e.Data.GetDataPresent(DocumentDragFormat)) return;
        var target = FindDocumentCard(e.OriginalSource);
        if (target != documentDropTarget) ClearDocumentDropTarget();
        if (target is not null)
        {
            documentDropTarget = target;
            var after = e.GetPosition(target).X > target.ActualWidth / 2;
            target.BorderBrush = (Brush)FindResource("Accent");
            target.BorderThickness = after ? new Thickness(1, 1, 3, 1) : new Thickness(3, 1, 1, 1);
        }
        var point = e.GetPosition(DocumentCards);
        if (DateTime.UtcNow >= nextDocumentScroll && (point.Y < 32 || point.Y > DocumentCards.ActualHeight - 32)
            && FindVisualChild<ScrollViewer>(DocumentCards) is { } scroll)
        {
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + (point.Y < 32 ? -28 : 28));
            nextDocumentScroll = DateTime.UtcNow.AddMilliseconds(35);
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void DocumentDragLeave(object sender, DragEventArgs e)
    {
        var point = e.GetPosition(DocumentCards);
        if (!new Rect(DocumentCards.RenderSize).Contains(point)) ClearDocumentDropTarget();
    }

    private void ClearDocumentDropTarget()
    {
        if (documentDropTarget is null) return;
        documentDropTarget.ClearValue(BorderBrushProperty);
        documentDropTarget.ClearValue(BorderThicknessProperty);
        documentDropTarget = null;
    }

    private void DropDocumentPages(object sender, DragEventArgs e)
    {
        if (!IsOrganizer || busy || e.Data.GetData(DocumentDragFormat) is not DocumentPage[] pagesToMove) return;
        var target = FindDocumentCard(e.OriginalSource);
        var destination = DocumentPages.Count;
        if (target?.Content is DocumentPage card)
            destination = DocumentPages.IndexOf(card) + (e.GetPosition(target).X > target.ActualWidth / 2 ? 1 : 0);
        ReorderDraggedPages(pagesToMove, destination);
        ClearDocumentDropTarget();
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void ReorderDraggedPages(DocumentPage[] moved, int insertion)
    {
        var moveSet = moved.ToHashSet();
        var current = DocumentPages.ToArray();
        var ordered = current.Where(page => !moveSet.Contains(page)).ToList();
        var destination = current.Take(insertion).Count(page => !moveSet.Contains(page));
        ordered.InsertRange(destination, current.Where(moveSet.Contains));
        ApplyDocumentOrder(ordered, moveSet);
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T current) return current;
            if (FindVisualChild<T>(child) is { } match) return match;
        }
        return null;
    }

    private async void OpenCardPreview(object sender, MouseButtonEventArgs e)
    {
        if (FindDocumentCard(e.OriginalSource)?.Content is DocumentPage page)
        {
            e.Handled = true;
            await PreviewDocumentCardAsync(page);
        }
    }

    private async void OpenCardPreviewButton(object sender, RoutedEventArgs e)
    {
        if (DocumentCards.SelectedItem is DocumentPage page) await PreviewDocumentCardAsync(page);
    }

    private async Task PreviewDocumentCardAsync(DocumentPage card)
    {
        if (busy) return;
        var destination = TempPath(".png");
        BitmapSource? image = null;
        await WithBusy("Preparing page preview…", async () =>
        {
            var input = card.Source.Input() with { Modified = true, Edits = new PageEdits(Rotation: card.Rotation) };
            try
            {
                await engine.RunAsync(new { operation = "preview", page = input, destination }, lifetime.Token);
                image = ReadBitmap(destination);
                SetStatus($"Preview ready for {card.PageLabel.ToLowerInvariant()}.");
            }
            finally
            {
                File.Delete(destination);
            }
        }, clearResult: false);
        if (image is not null) ShowDocumentImage(card.Caption, image);
    }

    private void ShowDocumentImage(string title, BitmapSource image)
    {
        var window = new Window
        {
            Owner = this, Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Width = Math.Min(Width, 940), Height = Math.Min(Height, 860),
            MinWidth = 460, MinHeight = 400, Background = (Brush)FindResource("Surface"),
            FontFamily = FontFamily, FontSize = FontSize
        };
        var root = new DockPanel { Margin = new Thickness(14) };
        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var zoom = new Button { Content = "Zoom", Padding = new Thickness(11, 4, 11, 4), Margin = new Thickness(0, 0, 6, 0) };
        var close = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(11, 4, 11, 4) };
        close.Click += (_, _) => window.Close();
        buttons.Children.Add(zoom);
        buttons.Children.Add(close);
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        bar.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        var fitImage = new Image { Source = image, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(fitImage, BitmapScalingMode.HighQuality);
        var zoomView = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new Image { Source = image, Width = image.PixelWidth, Height = image.PixelHeight }
        };
        var stage = new Border { Padding = new Thickness(14), CornerRadius = new CornerRadius(8), Background = BrushOf("#ECE7F4"), Child = fitImage };
        zoom.Click += (_, _) =>
        {
            var fit = stage.Child == fitImage;
            stage.Child = fit ? zoomView : fitImage;
            zoom.Content = fit ? "Fit page" : "Zoom";
        };
        root.Children.Add(stage);
        window.Content = root;
        window.ShowDialog();
    }

    private sealed class DocumentPage(ScanPage source, bool preview = false) : INotifyPropertyChanged
    {
        private int number;
        private bool included = true;
        public ScanPage Source { get; } = source;
        public BitmapSource Thumbnail => Source.Thumbnail;
        public Visibility CheckVisibility => Visible(preview);
        public string PageLabel => $"Page {(preview ? Source.Frame + 1 : number)}";
        public string CheckLabel => $"Include {PageLabel.ToLowerInvariant()}";
        public string Caption => $"{PageLabel} · {Source.Name}";
        public string Dimensions => $"{(Rotation % 180 == 0 ? Source.Width : Source.Height):N0} × {(Rotation % 180 == 0 ? Source.Height : Source.Width):N0} {(Source.IsPdf ? "pt" : "px")}";
        public string SourceLabel => preview ? Dimensions : Source.IsPdf ? $"{Path.GetFileName(Source.SourcePath)} · {Source.Frame + 1}" : Source.Name;
        public int Rotation { get; private set; }
        public bool Included
        {
            get => included;
            set
            {
                if (included == value) return;
                included = value;
                Changed(nameof(Included));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetNumber(int value)
        {
            if (number == value) return;
            number = value;
            Changed(nameof(PageLabel));
            Changed(nameof(Caption));
        }

        public void Rotate(int degrees)
        {
            Rotation = (Rotation + degrees + 360) % 360;
            Changed(nameof(Rotation));
        }

        public PageInput ExportInput() => Source.IsPdf
            ? Source.Input() with { PdfRotation = Rotation }
            : Source.Input() with { Modified = Rotation != 0, Edits = new PageEdits(Rotation: Rotation) };

        public DocumentPage Copy() => new(Source) { Rotation = Rotation };
        private void Changed(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}
