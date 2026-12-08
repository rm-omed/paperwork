"""Recover reading order and cells from PDF page geometry."""

import re
import unicodedata as unicode
from dataclasses import dataclass
from statistics import median

import numpy as np
from pdfplumber.utils import cluster_objects
from PIL import ImageOps


@dataclass
class Line:
    text: str
    box: tuple
    size: float = 11
    bold: bool = False


@dataclass
class Grid:
    columns: list
    rows: list
    cells: list

    @property
    def box(self):
        return self.columns[0], self.rows[0], self.columns[-1], self.rows[-1]


def normalized(text, arabic=False):
    # Expand Arabic presentation forms without altering numbers or symbols in other scripts.
    if arabic:
        # Some PDF producers map identical Arabic glyphs to Persian/Urdu character codes.
        text = text.translate(str.maketrans("\ufbfe\ufbff\u06be\ufbaa\ufbab\ufbac\ufbad", "\u064a\u064a\u0647\u0647\u0647\u0647\u0647"))
    return "".join(unicode.normalize("NFKC", char) if
                   0xFB50 <= ord(char) <= 0xFDFF or 0xFE70 <= ord(char) <= 0xFEFC else char
                   for char in text)


def direction(char):
    bidi = unicode.bidirectional(char)
    if bidi in ("R", "AL"):
        return "r"
    if bidi in ("L", "EN", "AN"):
        return "l"
    return ""


def right_to_left(text):
    rtl = sum(unicode.bidirectional(char) in ("R", "AL") for char in text)
    ltr = sum(unicode.bidirectional(char) == "L" for char in text)
    if rtl == ltr:
        return next((unicode.bidirectional(char) in ("R", "AL")
                     for char in text if unicode.bidirectional(char) in ("R", "AL", "L")), False)
    return rtl > ltr


def logical_text(pieces):
    """Reorder spatial glyphs, keeping Latin and numeric runs in their own direction."""
    base = "r" if right_to_left("".join(pieces)) else "l"
    kinds = [next((direction(char) for char in piece if direction(char)), "") for piece in pieces]
    # Combining marks belong to the preceding glyph. Digits and their decimal separators stay together.
    start = 0
    while start < len(kinds):
        if kinds[start]:
            start += 1
            continue
        end = start + 1
        while end < len(kinds) and not kinds[end]:
            end += 1
        previous = kinds[start - 1] if start else base
        following = kinds[end] if end < len(kinds) else base
        kinds[start:end] = [previous if previous == following else base] * (end - start)
        start = end
    runs = []
    for piece, kind in zip(pieces, kinds):
        if not runs or runs[-1][0] != kind:
            runs.append((kind, []))
        if piece and unicode.combining(piece[0]) and runs[-1][1]:
            runs[-1][1][-1] += piece
        else:
            runs[-1][1].append(piece)
    if base == "r":
        runs.reverse()
    mirrors = str.maketrans("()[]{}<>", ")(][}{><")
    return "".join(
        "".join(part.translate(mirrors) for part in reversed(run)) if kind == "r" else "".join(run)
        for kind, run in runs
    ).strip()


def char_center(char):
    return (char["x0"] + char["x1"]) / 2, (char["top"] + char["bottom"]) / 2


def inside(point, box):
    return box[0] <= point[0] < box[2] and box[1] <= point[1] < box[3]


def text_lines(chars, arabic=False):
    lines = []
    if not chars:
        return lines
    typical_size = median(char["size"] for char in chars)
    for band in cluster_objects(chars, "bottom", max(2, min(5, typical_size * .31))):
        clusters = [[]]
        for char in sorted(band, key=lambda item: item["x0"]):
            previous = clusters[-1][-1] if clusters[-1] else None
            if previous and char["x0"] - previous["x1"] > max(24, typical_size * 2.6):
                clusters.append([])
            clusters[-1].append(char)
        for cluster in clusters:
            pieces = []
            previous_right = None
            for char in cluster:
                if previous_right is not None and char["x0"] - previous_right > max(1.35, char["size"] * .17):
                    pieces.append(" ")
                pieces.append(normalized(char["text"], arabic))
                previous_right = max(previous_right or char["x1"], char["x1"])
            text = logical_text(pieces)
            if text:
                lines.append(Line(text, (
                    min(char["x0"] for char in cluster), min(char["top"] for char in cluster),
                    max(char["x1"] for char in cluster), max(char["bottom"] for char in cluster),
                ), median(char["size"] for char in cluster),
                    sum("bold" in char["fontname"].lower() for char in cluster) * 2 >= len(cluster)))
    rtl = right_to_left(" ".join(line.text for line in lines))
    return sorted(lines, key=lambda line: (round(line.box[1] / 3), -line.box[2] if rtl else line.box[0]))


def readable(text):
    return (not re.search(r"\(cid:\d+\)|\ufffd|[\ue000-\uf8ff]", text)
            and any(char.isalnum() for char in text))


def grid_from_boxes(boxes, chars, arabic):
    xs = sorted({round(value, 2) for box in boxes for value in (box[0], box[2])})
    ys = sorted({round(value, 2) for box in boxes for value in (box[1], box[3])})
    return Grid(xs, ys, [(box, text_lines([char for char in chars if inside(char_center(char), box)], arabic))
                         for box in boxes])


def borderless_grid(table, chars, arabic):
    left, _, right, _ = table.bbox
    rows = []
    for row in table.rows:
        _, top, _, bottom = row.bbox
        band = sorted((char for char in chars if top <= char_center(char)[1] < bottom
                       and char["text"].strip()), key=lambda char: char["x0"])
        if not any(left - 1 <= char_center(char)[0] <= right + 1 for char in band):
            continue
        rows.append((top, bottom))
        # Text-based boundaries can stop at a short aligned value. Include adjacent words
        # in the same outer cell while leaving visibly separated page columns alone.
        row_right = right
        for char in band:
            if right - 1 <= char["x1"] and char["x0"] <= row_right + max(3, char["size"] * .55):
                row_right = max(row_right, char["x1"])
        row_left = left
        for char in reversed(band):
            if char["x0"] <= left + 1 and char["x1"] >= row_left - max(3, char["size"] * .55):
                row_left = min(row_left, char["x0"])
        left, right = min(left, row_left), max(right, row_right)
    if len(rows) < 3:
        return None
    xs = [left, *(column.bbox[0] for column in table.columns[1:]), right]
    ys = [*(top for top, _ in rows), rows[-1][1]]
    boxes = [(a, c, b, d) for c, d in zip(ys, ys[1:]) for a, b in zip(xs, xs[1:])]
    return grid_from_boxes(boxes, chars, arabic)


def vector_tables(page, chars, mode, arabic):
    if mode == "off":
        return []
    ranked = [(table, False) for table in page.find_tables()]
    if mode == "borderless":
        settings = dict(vertical_strategy="text", horizontal_strategy="text", min_words_vertical=3,
                        min_words_horizontal=2, snap_y_tolerance=2, intersection_x_tolerance=4)
        ranked.extend((table, True) for table in page.find_tables(settings))
    grids = []
    for table, borderless in ranked:
        if len(table.columns) < 2 or len(table.rows) < 2:
            continue
        box = table.bbox
        if any(min(box[2], grid.box[2]) > max(box[0], grid.box[0])
               and min(box[3], grid.box[3]) > max(box[1], grid.box[1]) for grid in grids):
            continue
        grid = borderless_grid(table, chars, arabic) if borderless else grid_from_boxes(table.cells, chars, arabic)
        if grid is None or (len(grid.columns) - 1) * (len(grid.rows) - 1) > 1200:
            continue
        if borderless:
            filled_rows = {}
            for cell, lines in grid.cells:
                if lines:
                    filled_rows[cell[1]] = filled_rows.get(cell[1], 0) + 1
            if sum(count >= 2 for count in filled_rows.values()) < 3:
                continue
        if any(lines for _, lines in grid.cells):
            grids.append(grid)
    return grids


def scan_grid(image):
    """Find one high-confidence grid on a scan using its dark, intersecting rules."""
    reduced = ImageOps.grayscale(image)
    reduced.thumbnail((1500, 1500))
    dark = np.asarray(reduced) < 180
    height, width = dark.shape

    def centers(mask):
        indices = np.flatnonzero(mask)
        groups = np.split(indices, np.flatnonzero(np.diff(indices) > 2) + 1)
        return [int(np.median(group)) for group in groups if len(group)]

    ys = centers(dark.sum(axis=1) > width * .30)
    if not 3 <= len(ys) <= 35 or ys[-1] - ys[0] < 20:
        return None
    xs = centers(dark[ys[0]:ys[-1] + 1].mean(axis=0) >= .74)
    if not 3 <= len(xs) <= 12:
        return None
    ys = centers(dark[:, xs[0]:xs[-1] + 1].mean(axis=1) >= .78)
    if (not 3 <= len(ys) or (len(xs) - 1) * (len(ys) - 1) > 48
            or min(np.diff(xs)) < 15 or min(np.diff(ys)) < 12
            or dark[np.ix_(ys, xs)].mean() < .9):
        return None
    x = [round(value * image.width / width) for value in xs]
    y = [round(value * image.height / height) for value in ys]
    return x, y
