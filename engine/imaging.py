"""Non-destructive image edits and enhancement for photographed documents."""

from io import BytesIO
import numpy as np
from PIL import Image, ImageCms, ImageEnhance, ImageFilter, ImageOps


FULL_PAGE = [[0, 0], [1, 0], [1, 1], [0, 1]]
MAX_PIXELS = 40_000_000
PAPER_RATIOS = {"a4": 210 / 297, "letter": 8.5 / 11, "legal": 8.5 / 14}


def load_image(path, frame=0):
    with Image.open(path) as source:
        source.seek(frame)
        if source.width * source.height > Image.MAX_IMAGE_PIXELS:
            raise ValueError("This image is too large. Resize it before importing.")
        image = ImageOps.exif_transpose(source)
        if image.info.get("icc_profile") and image.mode in ("RGB", "RGBA", "CMYK", "L", "LAB"):
            try:
                profile = ImageCms.ImageCmsProfile(BytesIO(image.info["icc_profile"]))
                output_mode = "RGBA" if image.mode == "RGBA" else "RGB"
                return ImageCms.profileToProfile(image, profile, ImageCms.createProfile("sRGB"), outputMode=output_mode)
            except (ImageCms.PyCMSError, OSError, ValueError):
                image.info.pop("icc_profile", None)
        if image.mode in ("RGB", "RGBA", "L", "1"):
            return image
        converted = image.convert("RGBA" if image.has_transparency_data else "RGB")
        converted.info.pop("icc_profile", None)
        return converted


def white_background(image):
    if image.has_transparency_data:
        transparent = image.convert("RGBA")
        return Image.alpha_composite(Image.new("RGBA", image.size, "white"), transparent).convert("RGB")
    return image.convert("RGB")


def cross(a, b, c):
    return (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])


def polygon_area(points):
    return abs(sum(a[0] * b[1] - a[1] * b[0] for a, b in zip(points, np.roll(points, -1, axis=0)))) / 2


def valid_corners(corners):
    points = np.asarray(corners, dtype=float)
    return (
        points.shape == (4, 2) and np.isfinite(points).all()
        and (points >= 0).all() and (points <= 1).all()
        and all(cross(points[i - 2], points[i - 1], points[i]) > 0.0002 for i in range(4))
        and polygon_area(points) > 0.003
    )


def hull(points):
    points = sorted(set(points))
    chains = []
    for order in (points, reversed(points)):
        chain = []
        for point in order:
            while len(chain) >= 2 and cross(chain[-2], chain[-1], point) <= 0:
                chain.pop()
            chain.append(point)
        chains.extend(chain[:-1])
    return chains


def components(mask):
    """Return pixel counts and boundary points for connected runs of pixels."""
    parent, runs, previous = [], [], []

    def root(index):
        while parent[index] != index:
            parent[index] = parent[parent[index]]
            index = parent[index]
        return index

    padded = np.pad(mask.astype(np.int8), ((0, 0), (1, 1)))
    for y, line in enumerate(np.diff(padded, axis=1)):
        current = []
        preceding = 0
        for start, end in np.flatnonzero(line).reshape(-1, 2).tolist():
            index = len(runs)
            parent.append(index)
            runs.append((start, end - 1, y))
            current.append((start, end, index))
            while preceding < len(previous) and previous[preceding][1] < start:
                preceding += 1
            nearby = preceding
            while nearby < len(previous) and previous[nearby][0] <= end:
                parent[root(index)] = root(previous[nearby][2])
                nearby += 1
        previous = current

    groups = {}
    for index, (start, end, y) in enumerate(runs):
        group = groups.setdefault(root(index), [0, []])
        group[0] += end - start + 1
        group[1].extend(((start, y), (end, y)))
    return sorted(groups.values(), key=lambda group: group[0], reverse=True)


def detect_page(image):
    """Find a supported four-sided page, or return None for manual review."""
    color = white_background(image)
    color.thumbnail((520, 520), Image.Resampling.LANCZOS)
    gray = ImageOps.grayscale(color)
    gray = gray.filter(ImageFilter.GaussianBlur(1))
    pixels = np.asarray(gray)
    height, width = pixels.shape
    if min(width, height) < 24:
        return None
    # Detect both light paper and a sheet distinguished by its color from the desk.
    rgb = np.asarray(color.filter(ImageFilter.GaussianBlur(1)), dtype=np.float32)
    border = np.concatenate((rgb[0], rgb[-1], rgb[:, 0], rgb[:, -1]))
    distance = np.clip(np.linalg.norm(rgb - np.median(border, axis=0), axis=-1), 0, 255).astype(np.uint8)
    channels = [(pixels, 9), (distance, 12)]
    best, best_score = None, 0.0
    for channel, min_contrast in channels:
        histogram = np.bincount(channel.ravel(), minlength=256)
        weight = np.cumsum(histogram) / channel.size
        mean = np.cumsum(histogram * np.arange(256)) / channel.size
        threshold = int(np.argmax((mean[-1] * weight - mean) ** 2 / np.maximum(weight * (1 - weight), 1e-8)))
        levels = sorted(set(int(t) for t in (threshold - 8, threshold, threshold + 14, np.percentile(channel, 56))))
        for level in levels:
            binary = Image.fromarray(np.where(channel > level, 255, 0).astype(np.uint8))
            binary = binary.filter(ImageFilter.MaxFilter(5)).filter(ImageFilter.MinFilter(5))
            best, best_score = score_candidates(channel, np.asarray(binary) > 0, min_contrast, best, best_score)
    if best is None:
        return None
    points = np.asarray(best)
    return (points + 0.012 * (points.mean(axis=0) - points)).tolist()


def score_candidates(pixels, mask, min_contrast, best, best_score):
    height, width = pixels.shape
    for count, boundary in components(mask)[:5]:
        area_fraction = count / pixels.size
        if not 0.12 <= area_fraction <= 0.94:
            continue
        shape = hull(boundary)
        if len(shape) < 4:
            continue
        hull_area = polygon_area(shape)
        while len(shape) > 4:
            least = min(range(len(shape)), key=lambda i: abs(cross(shape[i - 1], shape[i], shape[(i + 1) % len(shape)])))
            shape.pop(least)
        corner = min(range(4), key=lambda i: shape[i][0] / width + shape[i][1] / height)
        points = np.asarray(shape[corner:] + shape[:corner], dtype=float)
        normalized = points / (width - 1, height - 1)
        quad_area = polygon_area(points)
        if not valid_corners(normalized) or quad_area / hull_area < 0.75 or count / hull_area < 0.65:
            continue
        center = np.mean(points, axis=0)
        evidence = []
        for start, end in zip(points, np.roll(points, -1, axis=0)):
            sample = start + np.linspace(0.18, 0.82, 15)[:, None] * (end - start)
            toward = center - sample
            toward *= 5 / np.maximum(np.linalg.norm(toward, axis=1, keepdims=True), 1)
            inside = np.rint(sample + toward).astype(int)
            outside = np.rint(sample - toward).astype(int)
            visible = ((outside >= 0) & (outside < (width, height))).all(axis=1)
            if visible.sum() < 5:
                continue
            ix, iy = inside[visible].T
            ox, oy = outside[visible].T
            evidence.append(float(np.median(pixels[iy, ix].astype(float) - pixels[oy, ox])))
        if len(evidence) < 2 or sorted(evidence, reverse=True)[1] < min_contrast:
            continue
        score = (quad_area / pixels.size) * (quad_area / hull_area) * (0.6 + np.clip(np.mean(evidence), 0, 100) / 100)
        if score > best_score:
            best, best_score = normalized.tolist(), score
    return best, best_score


def rectify(image, corners, paper="auto"):
    if corners is None or np.allclose(corners, FULL_PAGE):
        return image
    if not valid_corners(corners):
        raise ValueError("Place the four corners around the page without crossing the edges.")
    points = np.asarray(corners) * (image.width - 1, image.height - 1)
    edges = np.linalg.norm(points - np.roll(points, -1, axis=0), axis=1)
    width, height = (edges[0] + edges[2]) / 2, (edges[1] + edges[3]) / 2
    if ratio := PAPER_RATIOS.get(paper):
        ratio = ratio if width <= height else 1 / ratio
        width, height = np.sqrt(width * height * ratio), np.sqrt(width * height / ratio)
    scale = min(1.0, np.sqrt(MAX_PIXELS / max(width * height, 1)))
    width, height = max(2, round(width * scale)), max(2, round(height * scale))
    destination = ((0, 0), (width - 1, 0), (width - 1, height - 1), (0, height - 1))
    matrix, values = [], []
    for (u, v), (x, y) in zip(destination, points):
        matrix.extend(((u, v, 1, 0, 0, 0, -x * u, -x * v), (0, 0, 0, u, v, 1, -y * u, -y * v)))
        values.extend((x, y))
    coeffs = np.linalg.solve(matrix, values)
    if image.mode == "1":
        image = image.convert("L")
    return image.transform((width, height), Image.Transform.PERSPECTIVE, coeffs, Image.Resampling.BICUBIC)


def clean_paper(image, mode, ink_bias=0):
    rgb = white_background(image)
    source = rgb if mode == "color" else ImageOps.grayscale(rgb)
    channels = 3 if source.mode == "RGB" else 1
    longest = max(source.size)
    cols, rows = (max(2, round(24 * side / longest)) for side in source.size)
    cell = 24
    sample = source.resize((cols * cell, rows * cell), Image.Resampling.BOX)
    cells = np.asarray(sample).reshape(rows, cell, cols, cell, channels)
    cells = cells.transpose(0, 2, 1, 3, 4).reshape(rows, cols, cell * cell, channels)
    # A percentile rejects bright resampling artifacts around letters while ignoring darker ink.
    grid = np.percentile(cells, 83, axis=2).astype(np.uint8)
    illumination = Image.fromarray(grid if channels == 3 else grid[:, :, 0]).resize(source.size, Image.Resampling.BICUBIC)
    result = Image.new(source.mode, source.size)
    for y in range(0, source.height, 128):
        region = (0, y, source.width, min(y + 128, source.height))
        background = np.maximum(np.asarray(illumination.crop(region), dtype=np.float32), 35)
        pixels = np.asarray(source.crop(region), dtype=np.float32)
        adjusted = np.clip((pixels * 263 / background - 16) * 1.08, 0, 255).astype(np.uint8)
        result.paste(Image.fromarray(adjusted), region)
    if mode == "binary":
        local = result.filter(ImageFilter.BoxBlur(max(3, min(result.size) // 48)))
        binary = Image.new("1", result.size)
        for y in range(0, result.height, 128):
            region = (0, y, result.width, min(y + 128, result.height))
            limit = np.clip(np.asarray(local.crop(region), dtype=np.int16) - 18 + ink_bias, 88, 245)
            mask = np.where(np.asarray(result.crop(region)) < limit, 0, 255).astype(np.uint8)
            binary.paste(Image.fromarray(mask).convert("1", dither=Image.Dither.NONE), region)
        return binary
    return result.filter(ImageFilter.UnsharpMask(radius=0.9, percent=80, threshold=5))


def estimate_straightening(image):
    sample = ImageOps.grayscale(white_background(image))
    sample.thumbnail((640, 640), Image.Resampling.LANCZOS)
    if min(sample.size) < 100:
        return 0.0
    gray = np.asarray(sample, dtype=np.int16)
    local = np.asarray(sample.filter(ImageFilter.BoxBlur(11)), dtype=np.int16)
    ink = ((gray < local - 19) & (gray < 195)).astype(np.uint8)
    x, y = sample.width // 16, sample.height // 16
    ink = ink[y:-y, x:-x]
    if not 0.012 < ink.mean() < 0.30:
        return 0.0
    mask = Image.fromarray(ink * 255)

    def score(angle):
        rotated = np.asarray(mask.rotate(angle, Image.Resampling.BILINEAR), dtype=np.float32) / 255
        counts = rotated.sum(axis=1)
        return float(np.mean((counts[2:] - counts[:-2]) ** 2))

    coarse = max(range(-8, 9), key=score)
    if abs(coarse) == 8:
        return 0.0
    best = max(np.arange(coarse - 0.75, coarse + 1, 0.25), key=score)
    return float(best) if abs(best) >= 0.35 and score(best) > 1.22 * score(0) else 0.0


def plan_scan(image, edits):
    detected = detect_page(image) if edits.get("corners") is None else None
    cropped = rectify(image, detected or edits.get("corners"), edits.get("paperShape", "auto"))
    if edits.get("rotation"):
        cropped = cropped.rotate(-edits["rotation"], expand=True)
    if edits.get("flip"):
        cropped = ImageOps.mirror(cropped)
    straighten = estimate_straightening(cropped) if not edits.get("straighten") else edits["straighten"]
    return {"corners": detected, "straighten": straighten}


def apply_edits(image, edits):
    info = image.info.copy()
    if image.width * image.height > MAX_PIXELS:
        scale = np.sqrt(MAX_PIXELS / (image.width * image.height))
        image = image.resize((max(1, round(image.width * scale)), max(1, round(image.height * scale))), Image.Resampling.LANCZOS)
    image = rectify(image, edits.get("corners"), edits.get("paperShape", "auto"))
    mode = edits.get("mode", "original")
    rotation = edits.get("rotation", 0) % 360
    if rotation:
        image = image.rotate(-rotation, expand=True)
        if rotation in (90, 270) and "dpi" in info:
            info["dpi"] = info["dpi"][::-1]
    if edits.get("flip", False):
        image = ImageOps.mirror(image)
    angle = edits.get("straighten", 0)
    if angle:
        fill = (255, 255, 255, 0) if image.mode == "RGBA" else "white"
        image = image.rotate(angle, Image.Resampling.BICUBIC, expand=True, fillcolor=fill)
    if mode != "original":
        image = clean_paper(image, mode, edits.get("inkBias", 0))
    brightness, contrast = edits.get("brightness", 0), edits.get("contrast", 0)
    if brightness or contrast:
        if image.mode == "1":
            image = image.convert("L")
        image = ImageEnhance.Brightness(image).enhance(1 + brightness / 100)
        image = ImageEnhance.Contrast(image).enhance(1 + contrast / 100)
    if "dpi" in info:
        image.info["dpi"] = info["dpi"]
    if mode == "original" and "icc_profile" in info:
        image.info["icc_profile"] = info["icc_profile"]
    return image


def save_image(image, path, fmt, quality=86, max_side=0):
    if max_side:
        image.thumbnail((max_side, max_side), Image.Resampling.LANCZOS)
    info = image.info
    options = {}
    if fmt in ("PNG", "JPEG") and info.get("dpi"):
        options["dpi"] = info["dpi"]
    if info.get("icc_profile"):
        options["icc_profile"] = info["icc_profile"]
    if fmt == "JPEG":
        if image.mode == "1":
            image = image.convert("L")
        elif image.mode not in ("RGB", "L"):
            image = white_background(image)
        options.update(quality=quality, optimize=True, progressive=True)
    elif fmt == "WEBP":
        options.update(quality=quality, method=5)
    else:
        options.update(optimize=True)
    image.save(path, format=fmt, **options)
