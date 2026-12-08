"""Export PDF pages as reflowable Word content or a faithful page image."""

import io
import os
import re
from contextlib import ExitStack
from pathlib import Path
from tempfile import NamedTemporaryFile

import pdfplumber
from docx import Document
from docx.enum.section import WD_ORIENT, WD_SECTION_START
from docx.enum.table import WD_TABLE_ALIGNMENT, WD_TABLE_DIRECTION
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.shared import Pt, RGBColor
from PIL import Image, ImageOps

from documents import available_path, open_pdf, raster_page
from ocr import OcrEngine, languages
from word_layout import Grid, Line, char_center, direction, inside, normalized, readable, right_to_left, scan_grid, text_lines, vector_tables


def paragraph_text(paragraph, line, align_right=False):
    text = re.sub(r"[\x00-\x08\x0b\x0c\x0e-\x1f\ufffe\uffff]", "", line.text)
    rtl = right_to_left(text)
    paragraph.alignment = WD_ALIGN_PARAGRAPH.RIGHT if align_right else WD_ALIGN_PARAGRAPH.LEFT
    props = paragraph._p.get_or_add_pPr()
    if rtl:
        props.insert_element_before(OxmlElement("w:bidi"), "w:spacing", "w:ind", "w:jc")
        # With w:bidi, start is the physical right edge in Word.
        props.jc.set(qn("w:val"), "start")
    paragraph.paragraph_format.space_after = Pt(2)
    paragraph.paragraph_format.line_spacing = 1.08
    # The paragraph defines the base direction. Only strong Arabic/Hebrew runs get the RTL flag.
    runs = []
    kind = "r" if rtl else "l"
    for char in text:
        kind = direction(char) or kind
        if not runs or runs[-1][0] != kind:
            runs.append((kind, []))
        runs[-1][1].append(char)
    for kind, letters in runs:
        run = paragraph.add_run("".join(letters))
        size = min(48, max(7, line.size))
        run.font.name = "Arial"
        run.font.size = Pt(size)
        run.font.bold = line.bold
        run.font.color.rgb = RGBColor(0, 0, 0)
        run.font.rtl = kind == "r"
        fonts = run._r.rPr.rFonts
        fonts.set(qn("w:cs"), "Arial")
        complex_size = OxmlElement("w:szCs")
        complex_size.set(qn("w:val"), str(round(size * 2)))
        run._r.rPr.insert_element_before(complex_size, "w:rtl")
        if line.bold:
            run.font.cs_bold = True


def write_table(document, grid, usable_width):
    column_count = len(grid.columns) - 1
    row_count = len(grid.rows) - 1
    table = document.add_table(rows=row_count, cols=column_count)
    table.style = "Table Grid"
    table.autofit = False
    rtl = right_to_left(" ".join(line.text for _, lines in grid.cells if isinstance(lines, list) for line in lines))
    table.table_direction = WD_TABLE_DIRECTION.RTL if rtl else WD_TABLE_DIRECTION.LTR
    table.alignment = WD_TABLE_ALIGNMENT.LEFT
    total = min(usable_width, grid.columns[-1] - grid.columns[0])
    widths = [Pt(total * (b - a) / (grid.columns[-1] - grid.columns[0]))
              for a, b in zip(grid.columns, grid.columns[1:])]
    if rtl:
        widths.reverse()
    for column, width in zip(table.columns, widths):
        column.width = width
    for row in table.rows:
        for cell, width in zip(row.cells, widths):
            cell.width = width
    for (left, top, right, bottom), lines in grid.cells:
        x0, x1 = (grid.columns.index(round(value, 2)) for value in (left, right))
        y0, y1 = (grid.rows.index(round(value, 2)) for value in (top, bottom))
        if rtl:
            x0, x1 = column_count - x1, column_count - x0
        cell = table.cell(y0, x0)
        if x1 - x0 > 1 or y1 - y0 > 1:
            cell = cell.merge(table.cell(y1 - 1, x1 - 1))
        if isinstance(lines, Image.Image):
            paragraph = cell.paragraphs[0]
            paragraph.alignment = WD_ALIGN_PARAGRAPH.RIGHT if rtl else WD_ALIGN_PARAGRAPH.LEFT
            available = max(8, cell.width.pt - 12)
            add_picture(paragraph, lines, min(available, lines.width * (right - left) / (lines.info["cell_width"])),
                        description="Original PDF cell")
        else:
            for index, line in enumerate(lines):
                paragraph_text(cell.paragraphs[0] if index == 0 else cell.add_paragraph(), line, align_right=rtl)


def add_picture(paragraph, image, width, height=None, description=None):
    paragraph.paragraph_format.space_before = Pt(0)
    paragraph.paragraph_format.space_after = Pt(0)
    paragraph.paragraph_format.line_spacing = 1
    run = paragraph.add_run()
    run.font.size = Pt(1)
    with io.BytesIO() as buffer:
        image.save(buffer, format="PNG")
        buffer.seek(0)
        picture = run.add_picture(buffer, width=Pt(width), height=Pt(height) if height else None)
        if description:
            picture._inline.docPr.set("descr", description)


def set_page(document, width, height, margin, new_section):
    section = document.add_section(WD_SECTION_START.NEW_PAGE) if new_section else document.sections[-1]
    if new_section:
        marker = document.paragraphs[-1]
        marker.paragraph_format.line_spacing = Pt(1)
        marker.paragraph_format.space_after = Pt(0)
        marker.paragraph_format.space_before = Pt(0)
    section.orientation = WD_ORIENT.LANDSCAPE if width > height else WD_ORIENT.PORTRAIT
    section.page_width, section.page_height = Pt(width), Pt(height)
    section.left_margin = section.right_margin = section.top_margin = section.bottom_margin = Pt(margin)
    section.header_distance = section.footer_distance = Pt(0)


def ocr_region(ocr, image, box, segmentation):
    if box[2] <= box[0] or box[3] <= box[1]:
        return []
    crop = ImageOps.grayscale(image.crop(box))
    # Skip white margins and empty cells without starting an OCR process.
    bounds = crop.point(lambda value: 255 if value < 180 else 0).getbbox()
    if bounds is None:
        return []
    text = ocr.recognize(crop, segmentation=segmentation)
    return [Line(normalized(value.strip()), box) for value in text.splitlines() if value.strip()]


def ocr_cell(ocr, image, box):
    region = image.crop(box)
    gray = ImageOps.grayscale(region)
    bounds = gray.point(lambda value: 255 if value < 178 else 0).getbbox()
    if bounds is None:
        return []
    crop = gray.crop(bounds)
    prepared = ImageOps.expand(crop, border=max(12, min(40, crop.height // 3)), fill=255)
    text, score = ocr.recognize(prepared, segmentation=6, min_long_edge=0, confidence=True)
    if score < 75:
        retry, confidence = ocr.recognize(prepared, segmentation=8, min_long_edge=0, confidence=True)
        if confidence > score:
            text, score = retry, confidence
    if score >= 75 and readable(text):
        return [Line(normalized(value.strip()), box) for value in text.splitlines() if value.strip()]
    retained = region.crop(bounds)
    retained.info["cell_width"] = region.width
    return retained


def scan_content(ocr, image, tables, width, height):
    grid = scan_grid(image) if tables != "off" else None
    if not grid:
        return ocr_region(ocr, image, (0, 0, image.width, image.height), None)
    x, y = grid
    cells = []
    for top, bottom in zip(y, y[1:]):
        for left, right in zip(x, x[1:]):
            pad = max(3, round(min(right - left, bottom - top) * .045))
            lines = ocr_cell(ocr, image, (left + pad, top + pad, right - pad, bottom - pad))
            cells.append(((left, top, right, bottom), lines))
    if not any(lines for _, lines in cells):
        return ocr_region(ocr, image, (0, 0, image.width, image.height), None)
    columns = [round(value * width / image.width, 2) for value in x]
    rows = [round(value * height / image.height, 2) for value in y]
    table = Grid(columns, rows, [
        ((round(left * width / image.width, 2), round(top * height / image.height, 2),
          round(right * width / image.width, 2), round(bottom * height / image.height, 2)), lines)
        for (left, top, right, bottom), lines in cells
    ])
    before = ocr_region(ocr, image, (0, 0, image.width, y[0]), 6)
    left = ocr_region(ocr, image, (0, y[0], x[0], y[-1]), 6)
    right = ocr_region(ocr, image, (x[-1], y[0], image.width, y[-1]), 6)
    after = ocr_region(ocr, image, (0, y[-1], image.width, image.height), 6)
    return [*before, *left, *right, table, *after]


def embedded_content(page, table_mode, arabic):
    page = page.crop(page.cropbox, strict=False) if page.cropbox != page.bbox else page
    chars = page.dedupe_chars(tolerance=.65, extra_attrs=()).chars
    text = "".join(char["text"] for char in chars)
    if not readable(text):
        return []
    grids = vector_tables(page, chars, table_mode, arabic)
    outside = [char for char in chars if not any(inside(char_center(char), grid.box) for grid in grids)]
    lines = text_lines(outside, arabic)
    # Keep embedded photos and graphics, excluding the full-page image behind OCR text.
    pictures = []
    for image in page.images:
        box = image["x0"], image["top"], image["x1"], image["bottom"]
        image_area = (box[2] - box[0]) * (box[3] - box[1])
        if 160 < image_area < (page.bbox[2] - page.bbox[0]) * (page.bbox[3] - page.bbox[1]) * .66:
            pictures.append((box, page.bbox))
    rtl = right_to_left(text)

    def order(item):
        box = item[0] if isinstance(item, tuple) else item.box
        return round(box[1] / 3), -box[2] if rtl else box[0]

    return sorted([*lines, *grids, *pictures], key=order)


def pdf_size(pdf, index):
    page = pdf[index]
    try:
        width, height = page.get_size()
    finally:
        page.close()
    if not (width > 0 and height > 0):
        raise ValueError(f"Page {index + 1} has invalid dimensions.")
    scale = min(1, 1570 / max(width, height))
    return width * scale, height * scale


def convert(documents, options, progress):
    document = Document()
    document.core_properties.author = "Paperwork"
    visual_mode = options.get("mode") == "visual"
    recognition = options.get("recognition", "auto")
    table_mode = options.get("tables", "ruled")
    arabic = options.get("normalizeArabic", True)
    breaks = options.get("pageBreaks", True)
    dpi = int(options.get("dpi", 220))
    if not 96 <= dpi <= 400:
        raise ValueError("Choose a Word image resolution between 96 and 400 DPI.")
    language = options.get("language", "auto")
    ocr = None
    if not visual_mode and recognition != "never":
        available = set(languages())
        selected_langs = [model for model in ("ara", "fra", "eng") if model in available] if language == "auto" else language.split("+")
        if selected_langs and set(selected_langs) <= available:
            ocr = OcrEngine("+".join(selected_langs))
    summary = {"pages": 0, "tables": 0, "ocr": 0, "visual": 0, "cellImages": 0}
    warnings = []
    previous = None
    total = sum(len(source["frames"]) for source in documents)
    for source in documents:
        password = source.get("password", "")
        name = Path(source.get("sourcePath") or source["path"]).name
        with ExitStack() as resources:
            pdf = resources.enter_context(open_pdf(source["path"], password))
            layout = None
            if not visual_mode and recognition != "always":
                try:
                    layout = resources.enter_context(pdfplumber.open(source["path"], password=password))
                except Exception:
                    # PDFium can still render the page when a damaged text layer cannot be opened.
                    pass
            for index in source["frames"]:
                progress(f"Converting page {summary['pages'] + 1} of {total} to Word…")
                width, height = pdf_size(pdf, index)
                items, raster, problem = [], None, ""
                if layout is not None:
                    try:
                        items = embedded_content(layout.pages[index], table_mode, arabic)
                    except Exception:
                        problem = "The embedded PDF content could not be reconstructed."
                    finally:
                        layout.pages[index].close()
                if not items and ocr is not None:
                    try:
                        raster = raster_page(pdf, index, max_side=3600)
                        items = scan_content(ocr, raster, table_mode, width, height)
                    except (OSError, ValueError) as error:
                        problem = str(error)
                    if items:
                        summary["ocr"] += 1
                visual = visual_mode or not items
                if visual:
                    size = max(width, 8), max(height, 8), 0
                elif breaks:
                    size = max(width, 216), max(height, 216), min(32, width * .07)
                else:
                    size = 612, 792, 42
                if previous != size:
                    set_page(document, *size, new_section=previous is not None)
                elif visual or breaks:
                    marker = document.add_paragraph()
                    marker.paragraph_format.page_break_before = True
                    marker.paragraph_format.line_spacing = Pt(1)
                    marker.paragraph_format.space_after = Pt(0)
                previous = size
                usable = size[0] - 2 * size[2]
                if visual:
                    image = raster if raster is not None else raster_page(pdf, index, dpi=dpi)
                    factor = min((size[0] - 2) / width, (size[1] - 4) / height)
                    add_picture(document.add_paragraph(), image, width * factor, height * factor)
                    summary["visual"] += 1
                    if not visual_mode:
                        reason = problem or ("The selected OCR language is unavailable." if ocr is None and recognition != "never"
                                             else "No usable editable text was found.")
                        warnings.append(f"{name}, page {index + 1}: kept as an image. {reason}")
                else:
                    for item in items:
                        if isinstance(item, Line):
                            paragraph_text(document.add_paragraph(), item)
                        elif isinstance(item, Grid):
                            write_table(document, item, usable)
                            summary["tables"] += 1
                            summary["cellImages"] += sum(isinstance(content, Image.Image) for _, content in item.cells)
                        else:
                            box, region = item
                            raster = raster if raster is not None else raster_page(pdf, index, dpi=160)
                            fx, fy = raster.width / (region[2] - region[0]), raster.height / (region[3] - region[1])
                            clip = raster.crop(((box[0] - region[0]) * fx, (box[1] - region[1]) * fy,
                                                (box[2] - region[0]) * fx, (box[3] - region[1]) * fy))
                            add_picture(document.add_paragraph(), clip, min(box[2] - box[0], usable))
                summary["pages"] += 1
    return document, summary, warnings


def export_word(request, progress):
    inputs = [source for source in request["documents"] if source["frames"]]
    if not inputs:
        raise ValueError("Check at least one PDF page before exporting to Word.")
    folder = Path(request["folder"]) if request.get("folder") else None
    batches = [[source] for source in inputs] if folder else [inputs]
    results, errors = [], []
    summary = {"pages": 0, "tables": 0, "ocr": 0, "visual": 0, "cellImages": 0}
    for batch in batches:
        name = Path(batch[0].get("sourcePath") or batch[0]["path"])
        dest = available_path(folder, name.stem, ".docx") if folder else Path(request["destination"])
        if dest.suffix.lower() != ".docx" or any(dest.resolve() == Path(source[key]).resolve()
                for source in inputs for key in ("path", "sourcePath") if source.get(key)):
            raise ValueError("Choose a new file with the .docx extension.")
        stage = None
        try:
            document, counts, warnings = convert(batch, request["options"], progress)
            with NamedTemporaryFile(dir=dest.parent, prefix=".paperwork-", delete=False) as stream:
                stage = Path(stream.name)
                document.save(stream)
            if folder:
                # Reserve a free batch filename so concurrent exports never overwrite each other.
                while True:
                    try:
                        with dest.open("xb"):
                            pass
                        break
                    except FileExistsError:
                        dest = available_path(folder, name.stem, ".docx")
            try:
                os.replace(stage, dest)
            except OSError:
                if folder:
                    dest.unlink(missing_ok=True)
                raise
            results.append({"path": str(dest), "count": counts["pages"]})
            for key in summary:
                summary[key] += counts[key]
            errors.extend(warnings)
        except Exception as error:
            if not folder:
                raise
            errors.append(f"{name.name}: {error}")
        finally:
            if stage is not None:
                stage.unlink(missing_ok=True)
    return {"results": results, "summary": summary, "errors": errors}
