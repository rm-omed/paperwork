"""PDF creation, page rendering, and size optimization."""

import io
import math
import re
import shutil
import zlib
from contextlib import ExitStack
from itertools import groupby
from pathlib import Path
from tempfile import TemporaryDirectory

from PIL import Image

from imaging import apply_edits, load_image, save_image, white_background


PDF_QUALITIES = {"balanced": (2000, 74), "small": (1400, 60)}
EXPORT_DPI = {"screen": 180, "print": 300, "original": None}


def page_image(spec, max_side=0, dpi=300):
    if spec.get("isPdf"):
        with open_pdf(spec["path"], spec.get("password", "")) as pdf:
            pdf.init_forms()
            return raster_page(pdf, spec["frame"], dpi, max_side)
    image = load_image(spec["path"], spec["frame"])
    if max_side:
        image.thumbnail((max_side, max_side), Image.Resampling.LANCZOS)
    return image


def inspect_sources(paths, folder, selection, password, progress):
    folder = Path(folder)
    pages, errors, file_errors = [], [], []
    for number, path in enumerate(map(Path, paths), 1):
        progress(f"Importing file {number} of {len(paths)}…")
        stored = folder / f"input-{number}{path.suffix}"
        imported = []
        try:
            shutil.copyfile(path, stored)
            is_pdf = path.suffix.lower() == ".pdf"
            if is_pdf:
                with open_pdf(str(stored), password) as pdf:
                    pdf.init_forms()
                    selected = parse_pages(selection, len(pdf))
                    for page_number, index in enumerate(selected, 1):
                        if page_number == 1 or page_number % 12 == 0:
                            progress(f"Importing page {page_number} of {len(selected)} in {path.name}…")
                        image = raster_page(pdf, index, max_side=156)
                        width, height = pdf.get_page_size(index)
                        imported.append(write_thumbnail(image, folder, path, stored, index, True, width, height, len(pages) + len(imported)))
            else:
                with Image.open(stored) as source:
                    count = source.n_frames if source.format == "TIFF" else 1
                for index in range(count):
                    image = load_image(stored, index)
                    width, height = image.size
                    image.thumbnail((156, 156), Image.Resampling.LANCZOS)
                    imported.append(write_thumbnail(image, folder, path, stored, index, False, width, height, len(pages) + len(imported), count > 1))
            pages.extend(imported)
        except Exception as error:
            for item in imported:
                Path(item["preview"]).unlink(missing_ok=True)
            stored.unlink(missing_ok=True)
            errors.append(f"{path.name}: {error}")
            file_errors.append({"sourcePath": str(path), "message": str(error)})
    return {"pages": pages, "errors": errors, "fileErrors": file_errors}


def write_thumbnail(image, folder, source, stored, index, is_pdf, width, height, slot, multi=False):
    preview = folder / f"page-{slot}.png"
    image.save(preview)
    return {
        "path": str(stored), "sourcePath": str(source), "frame": index, "isPdf": is_pdf,
        "name": f"{source.name} · page {index + 1}" if is_pdf or multi else source.name,
        "preview": str(preview), "width": round(width), "height": round(height),
    }


def write_pdf(pages, destination, paper, title, quality="print", margin_mm=6, progress=lambda message: None, ocr_language=None):
    from pypdf import PdfReader, PdfWriter
    from ocr import OcrEngine, add_image_text, add_original_page_text, existing_text, load_original_pdf

    def original_pdf(spec):
        return spec["path"] if spec.get("isPdf") and not spec.get("modified", True) else None

    ocr = OcrEngine(ocr_language) if ocr_language else None
    if ocr is None and not any(map(original_pdf, pages)):
        write_image_pdf(pages, destination, paper, title, quality, margin_mm, progress)
        return
    result = PdfWriter()
    result.add_metadata({"/Title": title, "/Creator": "Paperwork"})
    readers = {}
    appended = 0
    with TemporaryDirectory(prefix="paperwork-merge-") as folder, ExitStack() as resources:
        for group_index, (source, group) in enumerate(groupby(pages, original_pdf)):
            batch = list(group)
            if source:
                progress(f"Adding original PDF pages {appended + 1}–{appended + len(batch)} of {len(pages)}…")
                if source not in readers:
                    stream = resources.enter_context(open(source, "rb"))
                    reader = load_original_pdf(stream, batch[0].get("password", ""))
                    fields = reader.get_fields() or {}
                    if reader.root_object.get("/Perms") or any(field.get("/FT") == "/Sig" and field.get("/V") for field in fields.values()):
                        raise ValueError("This source PDF has a digital signature. Import an unsigned copy to assemble its original pages.")
                    if fields:
                        reader.add_form_topname(f"source_{len(readers) + 1}")
                    readers[source] = reader
                result.append(readers[source], pages=[page["frame"] for page in batch], import_outline=False)
                for index, spec in enumerate(batch, appended):
                    if rotation := spec.get("pdfRotation", 0):
                        result.pages[index].rotate(rotation)
                    if ocr is not None:
                        page = result.pages[index]
                        if existing_text(page):
                            ocr.stats["existing"] += 1
                        else:
                            progress(f"Recognizing text on page {index + 1} of {len(pages)}…")
                            image = page_image(spec, max_side=3800)
                            if rotation:
                                image = image.rotate(-rotation, expand=True)
                            if layer := ocr.layer(image):
                                add_original_page_text(page, layer)
            else:
                path = Path(folder) / f"photos-{group_index}.pdf"
                layers = write_image_pdf(batch, path, paper, title, quality, margin_mm, progress, appended, len(pages), ocr)
                result.append(str(path), import_outline=False)
                for index, layer, bounds in layers:
                    add_image_text(result.pages[index], layer, bounds)
            appended += len(batch)
        result.write(destination)
    return ocr.stats if ocr is not None else None


def write_image_pdf(pages, destination, paper, title, quality, margin_mm, progress, offset=0, total=None, ocr=None):
    from reportlab.lib.pagesizes import A4, LEGAL, LETTER
    from reportlab.lib.utils import ImageReader
    from reportlab.pdfgen.canvas import Canvas

    pdf = Canvas(str(destination), pageCompression=1)
    pdf.setTitle(title)
    pdf.setCreator("Paperwork")
    paper_sizes = {"a4": A4, "letter": LETTER, "legal": LEGAL}
    dpi_limit = EXPORT_DPI[quality]
    layers = []
    for number, spec in enumerate(pages, offset + 1):
        progress(f"Preparing page {number} of {total or len(pages)}…")
        image = apply_edits(page_image(spec, dpi=450 if quality == "original" else 300), spec["edits"])
        wide = image.width > image.height
        if paper == "image":
            dpi = image.info.get("dpi", (150, 150))
            x_dpi, y_dpi = (min(1200, max(36, value)) for value in dpi)
            width, height = image.width * 72 / x_dpi, image.height * 72 / y_dpi
            scale = min(1, 14400 / max(width, height))
            width, height = max(1, width * scale), max(1, height * scale)
            margin = 0
        else:
            width, height = paper_sizes[paper]
            if wide:
                width, height = height, width
            margin = margin_mm * 72 / 25.4
        multiplier = min((width - 2 * margin) / image.width, (height - 2 * margin) / image.height)
        draw_width, draw_height = image.width * multiplier, image.height * multiplier
        x, y = (width - draw_width) / 2, (height - draw_height) / 2
        if ocr is not None:
            progress(f"Recognizing text on page {number} of {total or len(pages)}…")
            if layer := ocr.layer(image):
                layers.append((number - 1, layer, (x, y, draw_width, draw_height)))
        if dpi_limit:
            image.thumbnail((max(1, round(draw_width * dpi_limit / 72)), max(1, round(draw_height * dpi_limit / 72))), Image.Resampling.LANCZOS)
        if image.mode in ("1", "L"):
            pdf_image = ImageReader(image.convert("L"))
        elif quality == "original":
            pdf_image = ImageReader(white_background(image))
        else:
            jpeg = io.BytesIO()
            white_background(image).save(jpeg, format="JPEG", quality=95 if quality == "print" else 87, optimize=True, subsampling=0)
            jpeg.seek(0)
            pdf_image = ImageReader(jpeg)
        pdf.setPageSize((width, height))
        pdf.drawImage(pdf_image, x, y, draw_width, draw_height)
        pdf.showPage()
    pdf.save()
    return layers


def parse_pages(selection, count):
    if not selection.strip() or selection.strip().lower() == "all":
        return list(range(count))
    pages = {}
    for part in selection.split(","):
        part = part.strip().lower()
        if part in ("odd", "even"):
            pages.update(dict.fromkeys(range(int(part == "even"), count, 2)))
            continue
        match = re.fullmatch(r"(\d+)(?:\s*-\s*(\d*)\s*)?", part)
        if not match:
            raise ValueError(f'Invalid selection "{part}". Try 1, 3-5, 8-, odd, or even.')
        first = int(match[1])
        last = int(match[2]) if match[2] else count if match[2] == "" else first
        if not 1 <= first <= count or not 1 <= last <= count:
            raise ValueError(f'Page selection "{part}" is outside this PDF’s {count} pages.')
        step = 1 if first <= last else -1
        pages.update(dict.fromkeys(range(first - 1, last - 1 + step, step)))
    if not pages:
        raise ValueError("This selection has no pages in the PDF.")
    return list(pages)


def open_pdf(source, password):
    import pypdfium2 as pdfium

    try:
        return pdfium.PdfDocument(source, password=password or None)
    except pdfium.PdfiumError as error:
        raise ValueError(f"Could not open the PDF. {error}") from None


def raster_page(pdf, index, dpi=150, max_side=0):
    page = pdf[index]
    bitmap = None
    try:
        width, height = page.get_size()
        if not (width > 0 and height > 0):
            raise ValueError(f"Page {index + 1} has invalid dimensions.")
        scale = max_side / max(width, height) if max_side else dpi / 72
        if math.ceil(width * scale) * math.ceil(height * scale) > 55_000_000:
            raise ValueError(f"Page {index + 1} is too large at this resolution. Choose a lower DPI.")
        bitmap = page.render(scale=scale, draw_annots=True)
        image = bitmap.to_pil().copy()
        image.info["dpi"] = (round(scale * 72, 2),) * 2
        return image
    finally:
        if bitmap is not None:
            bitmap.close()
        page.close()


def render_pdf(source, folder, dpi, fmt, selection, password, progress, source_name=None):
    suffix = {"PNG": "png", "JPEG": "jpg", "WEBP": "webp"}[fmt]
    with open_pdf(source, password) as doc:
        pages = list(dict.fromkeys(selection)) if isinstance(selection, list) else parse_pages(selection, len(doc))
        if not pages or any(not isinstance(index, int) or not 0 <= index < len(doc) for index in pages):
            raise ValueError("Choose valid pages from this PDF.")
        doc.init_forms()
        for number, index in enumerate(pages, 1):
            progress(f"Rendering page {number} of {len(pages)} in {source_name or Path(source).name}…")
            image = raster_page(doc, index, dpi)
            save_image(image, Path(folder) / f"page-{index + 1:04}.{suffix}", fmt, quality=94)
    return len(pages)


def optimize_stream(stream):
    from pypdf.generic import NameObject

    if stream.get("/Filter") != "/FlateDecode":
        return
    original = stream._data
    if len(original) < 200:
        return
    try:
        inflate = zlib.decompressobj()
        data = inflate.decompress(original, 24_000_000)
        if not inflate.eof:
            return
    except zlib.error:
        return
    compressed = zlib.compress(data, 9)
    if len(compressed) < len(original):
        stream._data = compressed
        if NameObject("/Length") in stream:
            del stream[NameObject("/Length")]


def reduce_embedded_images(writer, max_side, quality):
    visited = set()
    for page in writer.pages:
        try:
            image_keys = page.images.keys()
        except Exception:
            continue
        for key in image_keys:
            try:
                # Resolve the stream first to avoid decoding very large or masked images.
                resources = page
                for name in key if isinstance(key, (list, tuple)) else [key]:
                    resources = resources["/Resources"]["/XObject"][name].get_object()
                stream = resources
                reference = stream.indirect_reference
                if reference is None or reference.idnum in visited:
                    continue
                visited.add(reference.idnum)
                color = stream.get("/ColorSpace")
                width, height = stream.get("/Width", 0), stream.get("/Height", 0)
                if (
                    color not in ("/DeviceRGB", "/DeviceGray")
                    or stream.get("/BitsPerComponent") != 8
                    or max(width, height) <= max_side
                    or width * height > 40_000_000
                    or any(name in stream for name in ("/Mask", "/SMask", "/ImageMask", "/Decode", "/Alternates", "/SMaskInData", "/OC", "/StructParent", "/Metadata"))
                ):
                    continue
                embedded = page.images[key]
                image = embedded.image
                if image is None or image.mode not in ("RGB", "L"):
                    continue
                image.thumbnail((max_side, max_side), Image.Resampling.LANCZOS)
                jpeg = io.BytesIO()
                image.save(jpeg, format="JPEG", quality=quality, optimize=True, subsampling=0)
                data = jpeg.getvalue()
                if len(data) >= len(stream._data):
                    continue
                from pypdf.generic import NameObject, NumberObject

                stream._data = data
                stream[NameObject("/Width")] = NumberObject(image.width)
                stream[NameObject("/Height")] = NumberObject(image.height)
                stream[NameObject("/Filter")] = NameObject("/DCTDecode")
                for attribute in ("/DecodeParms", "/Length"):
                    stream.pop(NameObject(attribute), None)
            except Exception:
                # Complex or malformed image streams can still be copied intact.
                continue


def compress_pdf(source, destination, preset):
    from pypdf import PdfReader, PdfWriter
    from pypdf.generic import EncodedStreamObject

    with open(source, "rb") as stream:
        reader = PdfReader(stream)
        if reader.is_encrypted:
            raise ValueError("This PDF is password-protected. Save an unlocked copy before compressing it.")
        fields = (reader.get_fields() or {}).values()
        if reader.root_object.get("/Perms") or any(field.get("/FT") == "/Sig" and field.get("/V") for field in fields):
            raise ValueError("This PDF has a digital signature. Compressing it would invalidate the signature.")
        writer = PdfWriter(clone_from=reader)
        if preset in PDF_QUALITIES:
            reduce_embedded_images(writer, *PDF_QUALITIES[preset])
        for item in writer._objects:
            if isinstance(item, EncodedStreamObject):
                optimize_stream(item)
        writer.compress_identical_objects(remove_duplicates=True, remove_unreferenced=True)
        writer.write(destination)
    original_size = Path(source).stat().st_size
    if destination.stat().st_size >= original_size:
        shutil.copyfile(source, destination)
    return original_size, destination.stat().st_size


def finish_batch(request, progress=lambda message: None):
    kind = request["kind"]
    output = Path(request["folder"])
    results, errors = [], []
    documents = request.get("documents")
    if documents is None:
        documents = [{"path": path} for path in request["paths"]]
    for number, document in enumerate(documents, 1):
        source = Path(document["path"])
        source_name = Path(document.get("sourcePath", source))
        progress(f"Processing file {number} of {len(documents)}…")
        try:
            with TemporaryDirectory(prefix=".paperwork-", dir=output) as staging:
                stage = Path(staging)
                if kind == "pdf-images":
                    selection = document.get("frames", request.get("pages", ""))
                    password = document.get("password", request.get("password", ""))
                    count = render_pdf(str(source), stage, request["dpi"], request["format"], selection, password, progress, source_name.name)
                    final = available_path(output, f"{source_name.stem} images")
                    stage.rename(final)
                    results.append({"path": str(final), "count": count})
                else:
                    final = available_path(output, f"{source.stem} compressed", request["suffix"])
                    temporary = stage / "output"
                    if kind == "pdf-compress":
                        before, after = compress_pdf(source, temporary, request["preset"])
                    else:
                        before, after = compress_image(source, temporary, request)
                    temporary.rename(final)
                    results.append({"path": str(final), "before": before, "after": after})
        except Exception as error:
            errors.append(f"{source_name.name}: {error}")
    return {"results": results, "errors": errors}


def available_path(folder, stem, extension=""):
    candidate = folder / f"{stem}{extension}"
    index = 2
    while candidate.exists():
        candidate = folder / f"{stem} ({index}){extension}"
        index += 1
    return candidate


def compress_image(source, destination, request):
    fmt = request["format"]
    with Image.open(source) as original:
        if getattr(original, "n_frames", 1) > 1:
            raise ValueError("This image has multiple frames. Import it in Scan & edit to export individual TIFF pages.")
        original_format = original.format
    before = source.stat().st_size
    image = load_image(source)
    limit = request["maxSide"]
    resized = bool(limit and max(image.size) > limit)
    save_image(image, destination, fmt, request["quality"], limit)
    if destination.stat().st_size >= before and original_format == fmt and not resized:
        shutil.copyfile(source, destination)
    return before, destination.stat().st_size
