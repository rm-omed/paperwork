"""JSON transport for the Windows desktop interface."""

import json
import os
import sys
from pathlib import Path
from tempfile import NamedTemporaryFile

from imaging import apply_edits, plan_scan, save_image
from documents import finish_batch, inspect_sources, page_image, parse_pages, write_pdf
from ocr import languages, recognize_pages


def progress(message):
    print("progress\t" + message.replace("\n", " "), file=sys.stderr, flush=True)


def export(request):
    destination = Path(request["destination"])
    pages = request["pages"]
    if not pages:
        raise ValueError("Add a page before exporting.")
    original_paths = [page["path"] for page in pages] + request.get("sourcePaths", [])
    if any(Path(source).resolve() == destination.resolve() for source in original_paths):
        raise ValueError("Choose a different file name to keep your original file.")
    with NamedTemporaryFile(dir=destination.parent, prefix=".paperwork-", delete=False) as temporary:
        path = Path(temporary.name)
    stats = None
    try:
        if request["format"] == "PDF":
            stats = write_pdf(pages, path, request["paper"], destination.stem,
                              request.get("detail", "print"), request.get("margin", 6), progress, request.get("ocrLanguage"))
        else:
            page = pages[0]
            image = apply_edits(page_image(page), page["edits"])
            save_image(image, path, request["format"], request["quality"])
        os.replace(path, destination)
    finally:
        path.unlink(missing_ok=True)
    return {"path": str(destination), "ocr": stats}


def run(request):
    operation = request["operation"]
    if operation == "inspect":
        return inspect_sources(request["paths"], request["folder"], request.get("selection", ""), request.get("password", ""), progress)
    if operation == "select_pages":
        return {"frames": parse_pages(request["selection"], request["count"])}
    if operation == "ocr_languages":
        return {"languages": languages()}
    if operation == "ocr":
        return {"pages": recognize_pages(request["pages"], request["language"], progress)}
    if operation == "clean":
        results, errors = [], []
        pages = request["pages"]
        for index, page in enumerate(pages, 1):
            progress(f"Analyzing page {index} of {len(pages)}…")
            try:
                plan = plan_scan(page_image(page, max_side=1500), page["edits"])
                results.append({"index": index - 1, **plan})
            except Exception as error:
                errors.append(f"{page.get('name', 'Page')}: {error}")
        return {"results": results, "errors": errors}
    if operation == "preview":
        original = page_image(request["page"], max_side=2000)
        if request.get("originalDestination"):
            original.save(request["originalDestination"], format="PNG")
        if request["page"].get("modified"):
            apply_edits(original, request["page"]["edits"]).save(request["destination"], format="PNG")
        return {"path": request["destination"]}
    if operation == "export":
        return export(request)
    if operation == "batch":
        return finish_batch(request, progress)
    if operation == "word":
        from word_export import export_word
        return export_word(request, progress)
    raise ValueError("Unknown operation.")


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    try:
        sys.stdin.reconfigure(encoding="utf-8")
        result = run(json.load(sys.stdin))
        print(json.dumps({"ok": True, "data": result}, ensure_ascii=False))
    except Exception as error:
        print(json.dumps({"ok": False, "error": str(error)}, ensure_ascii=False))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
