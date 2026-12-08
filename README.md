# Paperwork

Paperwork is a Windows desktop app for scanning documents, recognizing text, editing images, organizing PDFs, exporting to Word, and reducing file size. Processing runs on the PC.

![Paperwork finds text across scanned pages](docs/ocr-preview.png)

## Install Paperwork

Run **Paperwork-Setup-x64.exe** in the `output` folder on 64-bit Windows. It installs for your Windows account, includes the Python and .NET runtimes, and adds **Paperwork** to the Start menu. You can select a desktop shortcut during setup. To remove the app, use **Settings → Apps → Installed apps**.

## Find and copy scan text

- Import a photo or PDF in **Scan & edit**, then select **Recognize text**. You can also read selected pages in **Organize PDF** or checked pages in **PDF to images**.
- Search across the recognized pages in the text window. Select and copy any passage, or use **Copy page** or **Copy all text**.
- In **Export PDF**, select **Make scanned pages searchable**. The exported PDF keeps the visual pages and adds selectable text to scanned pages. Existing PDF text is carried through. The export status reports any pages where OCR found no text.

The installer includes offline Arabic, English, and French OCR via [Tesseract](https://github.com/tesseract-ocr/tesseract). Other installed language models appear in the text reader's language picker.

## Convert PDFs to Word

1. Open **PDF to Word**, choose one or more PDFs, then check the pages you want or apply a page range. Enter the password to preview a protected PDF.
2. Choose **Editable text and tables** to reconstruct text and tables in a `.docx` file. Arabic paragraphs read right to left, and **Normalize Arabic letter forms** corrects some look-alike glyph encodings. Turn this option off for Persian or Urdu.
3. Use **OCR when needed** for scanned pages, **OCR every page** if the PDF's text layer is garbled, or **PDF text only** to skip OCR. Choose a language for scans. Table detection supports ruled grids and optional borderless tables in native PDFs.
4. Select **Export Word**. Multiple PDFs can go into a single document or one file per PDF. Use **Preserve page appearance** to place each page as an image at the selected resolution when exact visual layout matters.

Editable Word output can reflow as Word lays out the text. Review OCR results and reconstructed tables on unclear scans or complex layouts. Unreadable pages and low-confidence table cells stay in the document as images.

## Scan and edit

1. In **Scan & edit**, drop photos or PDFs into the window, choose **Import files**, or select **Scan** to open the Windows scanner dialog.
2. Select **Clean scan** to detect the sheet, correct perspective, straighten tilted text, and even out the lighting. Use **Adjust corners** and the A4, US Letter, or US Legal crop proportions for a precise fit. Use **Clean batch** to apply the cleanup across multiple pages.
3. Compare **Original** and **Edited**. Cycle **Fit** to zoom and drag to pan. In corner mode, use the right mouse button to pan. Choose clean color, grayscale, or black and white. The **Ink sensitivity** slider helps retain faint strokes in black and white.
4. Use the page strip to reorder, duplicate, or remove pages. Select **Export PDF** to choose the paper size, margins, and detail level for image pages, or **Save page as image** for the current page.

**Scan** requires a scanner recognized by Windows Image Acquisition (WIA) and its manufacturer’s WIA driver. The Windows driver dialog controls available sources and resolutions. Each completed capture is added to the page strip. Import TIFF files to add all their pages in one operation.

## Convert and compress

- **Images to PDF** lays out your images as page thumbnails. Drag to reorder or use **Order** to sort by file name or reverse the sequence. Select multiple pages with Ctrl or Shift to rotate, move, duplicate, or remove them together. **Export PDF** uses the full sequence and **Export selected pages** uses the highlighted pages.
- **Organize PDF** imports pages from one or more PDFs into a single sequence. The import dialog accepts ranges such as `1, 3-5, 8-`, reverse ranges such as `5-2`, and odd or even pages. Move, rotate, duplicate, remove, or extract selected pages. Export retains original PDF content, including selectable text.
- **PDF to images** shows page previews automatically after you choose a PDF. Double-click to inspect a page at a larger size. Check individual pages or apply a range, then export the checked pages from one or more PDFs. PNG, JPEG, and WebP are available at your chosen resolution, with a separate output folder for each PDF. If a PDF is protected, enter its password and select **Load preview**.
- **Compress PDF** offers lossless, balanced, and small-file settings. The latter two downsample eligible large embedded images while keeping text and vector graphics. The app keeps the original data if a compressed copy would be larger. Digitally signed or password-protected PDFs require an unlocked, unsigned copy before they can be recompressed.
- **Compress images** can resize JPEG, PNG, WebP, TIFF, or BMP files and encode the results as PNG, JPEG, or WebP. Use WebP or JPEG to adjust compression quality. The app reports the actual change in size.

The editor works on a copy and saves changes only when you export. A scan exported to PDF contains the cleaned page image. `Ctrl+O` adds files and `Ctrl+S` exports the current set of pages.

## Build from source

Run **Launch Paperwork.cmd** with the x64 .NET 10 SDK installed. If the app asks for its processing engine, install 64-bit Python 3.12 or newer and run **Setup Paperwork.cmd** once to install the libraries. You can also set `PAPERWORK_PYTHON` to an x64 Python executable with the packages in `engine/requirements.txt`.

To rebuild the offline installer, install Inno Setup 6.3 or later and x64 Tesseract with English, Arabic, and French model data. Run `packaging\Build-Installer.ps1` in PowerShell. Use `-Python` to select an environment with `engine/requirements.txt` installed and `-TesseractRoot` to select an OCR distribution. If Arabic or French is missing from that distribution, supply the corresponding models and their license via `-LanguageData`. [Tesseract language models](https://github.com/tesseract-ocr/tessdata_best/tree/4.1.0)

Source builds can discover Tesseract through `PAPERWORK_TESSERACT` or PATH. Set `PAPERWORK_TESSDATA` to use a separate model directory.
