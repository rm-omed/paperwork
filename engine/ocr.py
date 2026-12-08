"""Local text recognition and invisible PDF text layers."""

import csv
import io
import os
import shutil
import subprocess
from contextlib import ExitStack
from pathlib import Path

from PIL import Image, ImageOps

from imaging import apply_edits, white_background


def find_tesseract():
    app = Path(__file__).resolve().parent.parent
    bundled = app / "runtime" / "tesseract" / "tesseract.exe"
    configured = os.environ.get("PAPERWORK_TESSERACT")
    program_files = Path(os.environ.get("ProgramFiles", "C:/Program Files"))
    candidates = [bundled, configured, program_files / "Tesseract-OCR" / "tesseract.exe", shutil.which("tesseract")]
    for candidate in candidates:
        if candidate:
            path = Path(candidate)
            override = os.environ.get("PAPERWORK_TESSDATA") if path != bundled else None
            data = Path(override) if override else path.parent / "tessdata"
            if path.is_file() and data.is_dir():
                return path, data
    return None


def language_models(data):
    return sorted(
        path.stem for path in data.glob("*.traineddata")
        if path.stem not in ("osd", "equ") and path.stem.replace("_", "").isalnum()
    )


def languages():
    runtime = find_tesseract()
    return language_models(runtime[1]) if runtime else []


class OcrEngine:
    def __init__(self, language="eng"):
        self.language = language
        self.stats = {"recognized": 0, "existing": 0, "empty": 0}

    def recognize(self, image, pdf=False, segmentation=None, min_long_edge=1200, confidence=False):
        runtime = find_tesseract()
        if not runtime:
            raise ValueError("OCR is unavailable. Install the latest Paperwork setup or point PAPERWORK_TESSERACT to a Tesseract installation.")
        executable, data = runtime
        if not set(self.language.split("+")).issubset(language_models(data)):
            raise ValueError(f"The selected OCR language ({self.language}) is unavailable.")
        grayscale = ImageOps.autocontrast(ImageOps.grayscale(white_background(image)), cutoff=0.25)
        grayscale.thumbnail((3800, 3800), Image.Resampling.LANCZOS)
        if 0 < max(grayscale.size) < min_long_edge:
            size = tuple(max(1, round(side * min_long_edge / max(grayscale.size))) for side in grayscale.size)
            grayscale = grayscale.resize(size, Image.Resampling.LANCZOS)
        with io.BytesIO() as content:
            grayscale.save(content, format="PNG", dpi=(300, 300))
            if pdf:
                options = ["-c", "textonly_pdf=1", "pdf"]
            elif confidence:
                options = ["-c", "tessedit_create_tsv=1"]
            else:
                options = ["txt"]
            command = [str(executable), "stdin", "stdout", "--tessdata-dir", str(data), "-l", self.language, "--dpi", "300"]
            if segmentation is not None:
                command.extend(["--psm", str(segmentation)])
            command.extend(options)
            try:
                result = subprocess.run(
                    command, input=content.getvalue(), capture_output=True, timeout=120,
                    creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                    env={**os.environ, "OMP_THREAD_LIMIT": "2"},
                )
            except subprocess.TimeoutExpired:
                raise ValueError("OCR timed out on this page. Try improving the crop or using a smaller image.") from None
        if result.returncode:
            detail = result.stderr.decode("utf-8", errors="replace").strip().splitlines()
            raise ValueError(f"OCR could not read this page. {detail[-1] if detail else ''}".strip())
        if pdf:
            return result.stdout
        text = result.stdout.decode("utf-8").strip()
        if not confidence:
            return text
        lines = {}
        scores = []
        for row in csv.DictReader(io.StringIO(text), delimiter="\t", quoting=csv.QUOTE_NONE):
            word = (row["text"] or "").strip()
            if row["level"] == "5" and word:
                key = row["block_num"], row["par_num"], row["line_num"]
                lines.setdefault(key, []).append(word)
                scores.append(float(row["conf"]))
        return "\n".join(" ".join(words) for words in lines.values()), min(scores, default=0)

    def layer(self, image):
        from pypdf import PdfReader

        page = PdfReader(io.BytesIO(self.recognize(image, pdf=True))).pages[0]
        if existing_text(page):
            self.stats["recognized"] += 1
            return page
        self.stats["empty"] += 1
        return None


def existing_text(page):
    try:
        return (page.extract_text() or "").strip()
    except Exception:
        return ""


def load_original_pdf(stream, password):
    from pypdf import PdfReader

    reader = PdfReader(stream, password=password or None)
    if reader.is_encrypted and not password:
        reader.decrypt("")
    return reader


def recognize_pages(pages, language, progress):
    from documents import page_image

    ocr = OcrEngine(language)
    recognized = []
    readers = {}
    with ExitStack() as resources:
        for index, spec in enumerate(pages, 1):
            progress(f"Reading text on page {index} of {len(pages)}…")
            entry = {"number": index, "name": spec.get("name", f"Page {index}"), "text": "", "method": "ocr"}
            try:
                if spec.get("isPdf") and not spec.get("modified"):
                    path = spec["path"]
                    if path not in readers:
                        stream = resources.enter_context(open(path, "rb"))
                        readers[path] = load_original_pdf(stream, spec.get("password", ""))
                    entry["text"] = existing_text(readers[path].pages[spec["frame"]])
                if entry["text"]:
                    entry["method"] = "original"
                else:
                    image = apply_edits(page_image(spec, max_side=3800), spec["edits"])
                    if spec.get("pdfRotation"):
                        image = image.rotate(-spec["pdfRotation"], expand=True)
                    entry["text"] = ocr.recognize(image)
            except Exception as error:
                entry["error"] = str(error)
            recognized.append(entry)
    return recognized


def add_image_text(page, layer, bounds):
    from pypdf import Transformation

    x, y, width, height = bounds
    sx, sy = width / float(layer.mediabox.width), height / float(layer.mediabox.height)
    page.merge_transformed_page(layer, Transformation().scale(sx, sy).translate(x, y))


def add_original_page_text(page, layer):
    from pypdf import Transformation

    # Convert OCR's displayed coordinates back into the PDF's unrotated crop box.
    left = max(float(page.cropbox.left), float(page.mediabox.left))
    bottom = max(float(page.cropbox.bottom), float(page.mediabox.bottom))
    right = min(float(page.cropbox.right), float(page.mediabox.right))
    top = min(float(page.cropbox.top), float(page.mediabox.top))
    width, height = right - left, top - bottom
    lw, lh = float(layer.mediabox.width), float(layer.mediabox.height)
    matrix = {
        0: (width / lw, 0, 0, height / lh, left, bottom),
        90: (0, height / lw, -width / lh, 0, right, bottom),
        180: (-width / lw, 0, 0, -height / lh, right, top),
        270: (0, -height / lw, width / lh, 0, left, top),
    }[page.rotation % 360]
    page.merge_transformed_page(layer, Transformation(ctm=matrix))
