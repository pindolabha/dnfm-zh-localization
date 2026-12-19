"""Preview and approve offline replacements for Korean text baked into UI images."""
import argparse
from collections import Counter, defaultdict
import hashlib
import json
from pathlib import Path
import re
import unicodedata

from PIL import Image, ImageChops, ImageDraw, ImageFont

from atlas_geometry import edit_area, sprite_texture


ARTWORK = re.compile(r"banner|(?:^|_)bg(?:\d|_|$)|background|title|logo|emblem|badge|glow", re.I)
HAN = re.compile(r"[㐀-鿿]")
HANGUL = re.compile(r"[가-힣]")
UNSAFE_LABEL = re.compile(r"[<>{}\\%\r\n\0]")
REPORT_FORMAT = "dnfm-offline-image-localization-v1"
AUTOMATIC_STYLES = {"flat", "smooth", "transparent"}


def pixel_hash(image):
    return hashlib.sha256(image.tobytes()).hexdigest()


def read_png(path, size, expected=None):
    with Image.open(path) as image:
        if image.format != "PNG" or image.size != tuple(size):
            raise ValueError(f"Expected a PNG of size {size}: {path}")
        rgba = image.convert("RGBA")
    if expected is not None and pixel_hash(rgba) != expected:
        raise ValueError(f"PNG pixels changed since approval: {path}")
    return rgba


def validate_replacement(original, replacement, rule):
    key = rule[0]
    if original.size != replacement.size:
        raise ValueError(f"Replacement dimensions changed: {key}")
    left, top, right, bottom = edit_area(original, rule)
    changed = ImageChops.difference(original, replacement).getbbox(alpha_only=False)
    if not changed or not (left <= changed[0] and top <= changed[1] and changed[2] <= right and changed[3] <= bottom):
        raise ValueError(f"Replacement must change pixels inside its declared bounds: {key}")


def replace_approved_image(original, rule):
    options = rule[6]
    if pixel_hash(original) != options["sourceSha256"]:
        raise ValueError(f"Approved sprite original changed: {rule[0]}")
    replacement = read_png(Path(options["path"]), original.size, options["sha256"])
    validate_replacement(original, replacement, rule)
    return replacement


def approved_rules(report_path, selectors, rules, baseline, *, automatic=False):
    report = json.loads(report_path.read_text(encoding="utf-8-sig"))
    if report.get("format") != REPORT_FORMAT:
        raise ValueError("Unsupported image localization report")
    directory = report_path.resolve().parent
    selected = set(selectors)
    if not automatic and (not selected or len(selected) != len(selectors)):
        raise ValueError("Select each approved atlas/sprite exactly once")
    matched = set()
    for row in report["images"]:
        atlas, sprite = row.get("atlas"), row.get("sprite")
        key = f"{atlas}/{sprite}"
        if automatic:
            if (row.get("decision") != "preview" or row.get("kind") != "Sprite"
                    or row.get("style") not in AUTOMATIC_STYLES or not row.get("packable")):
                continue
        elif key not in selected:
            continue
        if key in matched:
            raise ValueError(f"Ambiguous preview: {key}")
        matched.add(key)
        if row.get("decision") != "preview" or row.get("kind") != "Sprite":
            raise ValueError(f"Only rendered Sprite previews can be packed: {key}")
        if (Path(atlas).name != atlas or not atlas.startswith(("ui_atlas_", "sprite_item_"))
                or not atlas.endswith(".npk")):
            raise ValueError(f"Unsupported atlas: {atlas}")
        prefix, entries = rules.setdefault(atlas, ["", []])
        if any(prefix + rule[0] == sprite for rule in entries):
            if automatic:
                continue
            raise ValueError(f"An existing atlas rule already controls {key}")
        if not sprite.startswith(prefix):
            # Existing rules encode names with a shared prefix. Use full names
            # for the merged atlas so approved names need not share it.
            entries = [[prefix + rule[0], *rule[1:]] for rule in entries]
            prefix = ""
            rules[atlas] = [prefix, entries]
        paths = {}
        for field in ("originalImage", "chineseImage"):
            relative = Path(row[field])
            path = (directory / relative).resolve()
            if relative.is_absolute() or not path.is_relative_to(directory) or path.suffix.lower() != ".png":
                raise ValueError(f"Expected a PNG inside the report folder for {key}")
            paths[field] = path
        size = row["size"]
        original = read_png(paths["originalImage"], size, row["sha256"])
        replacement = read_png(paths["chineseImage"], size, row.get("chineseSha256"))
        known = baseline.setdefault(atlas, {}).get(sprite)
        if known is not None and known != row["sha256"]:
            raise ValueError(f"Preview does not match the pinned original: {key}")
        baseline[atlas][sprite] = row["sha256"]
        rule = [
            sprite[len(prefix):], row["translation"], "image", row["box"], None, None,
            {"path": str(paths["chineseImage"]), "sha256": pixel_hash(replacement), "sourceSha256": row["sha256"],
             "automatic": automatic},
        ]
        validate_replacement(original, replacement, rule)
        entries.append(rule)
    if missing := selected - matched:
        raise ValueError("Approved preview not found: " + ", ".join(sorted(missing)))
    return rules, baseline


def normalize(text):
    return " ".join(unicodedata.normalize("NFC", text).split())


def translations(entries):
    if not isinstance(entries, dict):
        raise ValueError("Expected an object mapping Korean labels to verified Chinese labels")
    result = {}
    for source, target in entries.items():
        if not isinstance(target, str) or not HAN.search(target) or not target.strip() == target or any(c in target for c in "\r\n\0"):
            raise ValueError(f"Expected a single-line Chinese translation for {source!r}")
        key = normalize(source)
        if key in result and result[key] != target:
            raise ValueError(f"Conflicting translations for {source!r}")
        result[key] = target
    return result


def memory_labels(memory, requested):
    """Reuse an existing translation only when every matching entry agrees."""
    choices = defaultdict(set)
    for table in memory.values():
        for source, target in table.values():
            key = normalize(source)
            if key not in requested or len(key) > 24 or not HANGUL.search(key) or UNSAFE_LABEL.search(source):
                continue
            safe = han_label(target) and re.findall(r"[0-9]+", source) == re.findall(r"[0-9]+", target)
            choices[key].add(target if safe else None)
    return {source: next(iter(targets)) for source, targets in choices.items() if len(targets) == 1 and None not in targets}


def han_label(text):
    return (0 < len(text) <= 24 and text == text.strip() and HAN.search(text)
            and not HANGUL.search(text) and not UNSAFE_LABEL.search(text))


def same_region(left, right):
    x0, y0 = max(left[0], right[0]), max(left[1], right[1])
    x1, y1 = min(left[2], right[2]), min(left[3], right[3])
    intersection = max(0, x1 - x0) * max(0, y1 - y0)
    area = sum((b[2] - b[0]) * (b[3] - b[1]) for b in (left, right))
    return intersection > 0 and intersection * 5 >= (area - intersection) * 3


def plan(row, image, glossary, *, cover=False):
    if not cover and ARTWORK.search(row["sprite"]):
        return {"reason": "artwork-name"}
    if row.get("ocrErrors"):
        return {"reason": "ocr-variant-failed"}
    if row.get("otherTextDetected"):
        return {"reason": "additional-text-detected"}
    hits = row.get("hits", [])
    if not hits:
        return {"reason": "no-korean-detected"}
    width, height = image.size
    if width > 512 or height > 160:
        return {"reason": "large-or-complex-image"}
    text = normalize(hits[0]["text"])
    if any(normalize(hit["text"]) != text or not same_region(hits[0]["box"], hit["box"]) for hit in hits):
        return {"reason": "conflicting-or-multiple-lines"}
    variants = {variant for hit in hits for variant in hit.get("variants", [])}
    if len(variants) < 2:
        return {"reason": "ocr-not-confirmed", "source": text}
    if text not in glossary:
        return {"reason": "no-verified-translation", "source": text}
    boxes = [hit["box"] for hit in hits]
    left, top = min(box[0] for box in boxes), min(box[1] for box in boxes)
    right, bottom = max(box[2] for box in boxes), max(box[3] for box in boxes)
    if not (0 <= left < right <= width and 0 <= top < bottom <= height):
        return {"reason": "invalid-ocr-box"}
    margin = max(2, (bottom - top) // 5)
    area = (max(0, left - margin), max(0, top - margin), min(width, right + margin), min(height, bottom + margin))
    details = {"source": text, "translation": glossary[text], "box": list(area)}
    if cover:
        return dict(details, style="cover", textBox=[left, top, right, bottom])
    colors = flat_colors(image, area)
    if colors is not None:
        background, foreground = colors
        return dict(details, style="flat", background=background, foreground=foreground)
    alpha = image.getchannel("A")
    if image.crop(area).getchannel("A").getextrema()[0] == 255:
        crop = image.crop(area)
        text_box = (left - area[0], top - area[1], right - area[0], bottom - area[1])
        if smooth_ink(crop, text_box) is not None:
            return dict(details, style="smooth", textBox=[left, top, right, bottom])
    if alpha.getextrema()[0] < 255:
        visible = alpha.getbbox()
        if visible and all(area[i] <= visible[i] if i < 2 else area[i] >= visible[i] for i in range(4)):
            ink = Counter(pixel[:3] for pixel in image.crop(area).get_flattened_data() if pixel[3] >= 224)
            if ink and ink.most_common(1)[0][1] >= sum(ink.values()) * .6:
                return dict(details, style="transparent", foreground=ink.most_common(1)[0][0])
    return dict(details, reason="background-or-extra-artwork")


def flat_colors(image, area):
    left, top, right, bottom = area
    width, height = image.size
    if not (left >= 2 and top >= 2 and right <= width - 2 and bottom <= height - 2):
        return None  # Never cover a border or an image edge.
    region = image.crop((left - 2, top - 2, right + 2, bottom + 2))
    if region.getchannel("A").getextrema()[0] < 255:
        return None
    region = region.convert("RGB")
    w, h = region.size
    pixels = region.load()
    ring = [pixels[x, y] for y in range(h) for x in range(w)
            if x < 2 or x >= w - 2 or y < 2 or y >= h - 2]
    background = Counter(ring).most_common(1)[0][0]
    if any(max(abs(a - b) for a, b in zip(pixel, background)) > 5 for pixel in ring):
        return None
    inside = list(image.crop(area).convert("RGB").get_flattened_data())
    ink = Counter(pixel for pixel in inside if max(abs(a - b) for a, b in zip(pixel, background)) >= 60)
    if not ink:
        return None
    foreground, count = ink.most_common(1)[0]
    if count < sum(ink.values()) * .5 or sum(ink.values()) > len(inside) * .6:
        return None
    # Reject colorful graphics in the rectangle: antialiased strokes can mix two colors, not introduce a third.
    delta = tuple(a - b for a, b in zip(foreground, background))
    step = max(range(3), key=lambda index: abs(delta[index]))
    for pixel in set(inside):
        fraction = (pixel[step] - background[step]) / delta[step]
        if not -.1 <= fraction <= 1.1 or any(abs(pixel[i] - (background[i] + fraction * delta[i])) > 18 for i in range(3)):
            return None
    return background, foreground


def dominant_color(pixels):
    groups = Counter(tuple(channel // 16 for channel in pixel) for pixel in pixels)
    if not groups:
        return None
    bucket = groups.most_common(1)[0][0]
    return Counter(pixel for pixel in pixels if tuple(channel // 16 for channel in pixel) == bucket).most_common(1)[0][0]


def cover_ink(before, box):
    left, top, right, bottom = box
    px = before.load()
    surround = [px[x, y] for y in range(before.height) for x in range(before.width)
                if x < left or x >= right or y < top or y >= bottom]
    if not surround:
        return None
    transparent = sum(pixel[3] < 32 for pixel in surround) * 2 > len(surround)
    def distance(a, b):
        return max(abs(x - y) for x, y in zip(a[:3], b[:3]))

    background = (0, 0, 0, 0) if transparent else dominant_color([p for p in surround if p[3] >= 224])
    if background is None:
        return None
    inner = [px[x, y] for y in range(top, bottom) for x in range(left, right)]
    foreground = dominant_color([p for p in inner if p[3] >= 224 and (transparent or distance(p, background) >= 45)])
    if foreground is None:
        return None
    delta = tuple(a - b for a, b in zip(foreground[:3], background[:3]))
    axis = max(range(3), key=lambda i: abs(delta[i]))
    mask = Image.new("L", before.size)
    masked = mask.load()
    for y in range(top, bottom):
        for x in range(left, right):
            pixel = px[x, y]
            if transparent:
                is_ink = pixel[3] > 0 and distance(pixel, foreground) <= 35
            else:
                amount = (pixel[axis] - background[axis]) / delta[axis]
                is_ink = pixel[3] >= 192 and .14 <= amount <= 1.12 and all(
                    abs(pixel[i] - (background[i] + amount * delta[i])) <= 24 for i in range(3))
            if is_ink:
                masked[x, y] = 255
    ink_box = mask.getbbox()
    if ink_box is None:
        return None
    cleaned = before.copy()
    cleaned.paste(background, (0, 0, before.width, before.height), mask)
    return cleaned, (*foreground[:3], 255), ink_box


def smooth_ink(before, box):
    """Erase single-color strokes over a smooth, opaque button background."""
    left, top, right, bottom = box
    width, height = before.size
    if before.getchannel("A").getextrema()[0] < 255 or not (0 < left < right < width and 0 < top < bottom < height):
        return None
    # OCR can clip the antialiased edge of a stroke by a pixel.
    left, top = max(1, left - 1), max(1, top - 1)
    right, bottom = min(width - 1, right + 1), min(height - 1, bottom + 1)
    pixels = before.load()
    border = ([pixels[x, y] for x in range(width) for y in (0, height - 1)]
              + [pixels[x, y] for y in range(height) for x in (0, width - 1)])
    if any(max(channel) - min(channel) > 48 for channel in zip(*border)):
        return None

    def background_at(x, y):
        across, down = x / (width - 1), y / (height - 1)
        return tuple(round((pixels[0, y][c] * (1 - across) + pixels[width - 1, y][c] * across
                            + pixels[x, 0][c] * (1 - down) + pixels[x, height - 1][c] * down) / 2)
                     for c in range(3))

    contrasted = []
    estimates = {}
    for y in range(top, bottom):
        for x in range(left, right):
            pixel = pixels[x, y][:3]
            background = background_at(x, y)
            estimates[x, y] = background
            if max(abs(a - b) for a, b in zip(pixel, background)) >= 64:
                contrasted.append(pixel)
    foreground = dominant_color(contrasted)
    if foreground is None or len(contrasted) > (right - left) * (bottom - top) * .65:
        return None
    clean = before.copy()
    mask = Image.new("L", before.size)
    for (x, y), background in estimates.items():
        pixel = pixels[x, y][:3]
        delta = tuple(a - b for a, b in zip(foreground, background))
        axis = max(range(3), key=lambda i: abs(delta[i]))
        if abs(delta[axis]) < 48:
            return None
        strength = (pixel[axis] - background[axis]) / delta[axis]
        fits = all(abs(pixel[i] - (background[i] + strength * delta[i])) <= 22 for i in range(3))
        if .16 <= strength <= 1.16 and fits:
            clean.putpixel((x, y), (*background, 255))
            mask.putpixel((x, y), 255)
        elif max(abs(a - b) for a, b in zip(pixel, background)) >= 42:
            return None
    ink = mask.getbbox()
    if ink is None:
        return None
    # Large contrast outside the OCR line suggests an outline or another icon.
    for y in range(height):
        for x in range(width):
            if (x, y) not in estimates and max(abs(a - b) for a, b in zip(pixels[x, y], background_at(x, y))) >= 42:
                return None
    return clean, (*foreground, 255), ink


def render_cover(image, proposal, font_path):
    before = image.crop(proposal["box"])
    ox, oy = proposal["box"][:2]
    x0, y0, x1, y1 = proposal["textBox"]
    separate = smooth_ink if proposal["style"] == "smooth" else cover_ink
    separated = separate(before, (x0 - ox, y0 - oy, x1 - ox, y1 - oy))
    if separated is None:
        return None
    after, color, (_, ink_top, _, ink_bottom) = separated
    height = ink_bottom - ink_top
    text = proposal["translation"]
    draw = ImageDraw.Draw(after)
    # Match the original's visible glyph height; do not shrink to make a long translation fit.
    fits = []
    for size in range(4, max(5, height * 2 + 1)):
        font = ImageFont.truetype(str(font_path), size)
        left, top, right, bottom = draw.textbbox((0, 0), text, font=font)
        width, glyph_height = right - left, bottom - top
        if 0 < width <= x1 - x0 and glyph_height > 0:
            fits.append((abs(glyph_height - height), -size, font, (left, top, width, glyph_height)))
    if not fits:
        return None
    error, _, font, (left, top, width, glyph_height) = min(fits, key=lambda item: item[:2])
    x = (x0 - ox + x1 - ox - width) // 2
    y = (ink_top + ink_bottom - glyph_height) // 2
    if error > 1 or width > x1 - x0 or x < 0 or y < 0 or x + width > after.width or y + glyph_height > after.height:
        return None
    draw.text((x - left, y - top), text, font=font, fill=color)
    output = image.copy()
    output.paste(after, (ox, oy))
    return output


def render(image, proposal, font_path):
    if proposal["style"] in {"cover", "smooth"}:
        return render_cover(image, proposal, font_path)
    before = image.crop(proposal["box"])
    after = before.copy()
    color = (*proposal["foreground"], 255)
    fill = (*proposal["background"], 255) if proposal["style"] == "flat" else (0, 0, 0, 0)
    after.paste(fill, (0, 0, after.width, after.height))
    draw = ImageDraw.Draw(after)
    text = proposal["translation"]
    for size in range(after.height - 2, 9, -1):
        font = ImageFont.truetype(str(font_path), size)
        left, top, right, bottom = draw.textbbox((0, 0), text, font=font)
        w, h = right - left, bottom - top
        if 0 < w <= after.width - 4 and 0 < h <= after.height - 4:
            draw.text(((after.width - w) // 2 - left, (after.height - h) // 2 - top), text, font=font, fill=color)
            if ImageChops.difference(before, after).getbbox(alpha_only=False) is None:
                return None
            output = image.copy()
            output.paste(after, proposal["box"][:2])
            return output
    return None


def can_pack(asset, entries):
    return hasattr(asset, "m_RD") and sprite_texture(asset, entries) is not None


def export_previews(rows, bundles, output, glossary, font_path, load_bundle, *, cover=False):
    selected = defaultdict(list)
    for row in rows:
        if row["status"] == "korean" or (row["status"] == "no-korean-detected" and row["reviewPriority"]):
            selected[row["atlas"]].append(row)
    preview = output / "image-previews"
    preview.mkdir()
    results = []
    for atlas, group in selected.items():
        objects = defaultdict(list)
        entries = {}
        try:
            env = load_bundle(str(bundles / atlas))
            for obj in env.objects:
                kind = obj.type.name
                if kind in {"Sprite", "Texture2D"}:
                    objects[kind, obj.peek_name() or str(obj.path_id)].append(obj)
                if kind == "SpriteAtlas":
                    entries.update(obj.read().m_RenderDataMap)
        except Exception as error:
            for row in group:
                results.append({**row, "decision": "error", "reason": "resource-read-error", "detail": str(error)})
            continue
        for row in group:
            try:
                matches = objects[row["kind"], row["sprite"]]
                if len(matches) != 1:
                    results.append({**row, "decision": "review", "reason": "image-not-unique"})
                    continue
                asset = matches[0].read()
                original = asset.image.convert("RGBA")
                if list(original.size) != row["size"] or pixel_hash(original) != row["sha256"]:
                    results.append({**row, "decision": "review", "reason": "source-changed"})
                    continue
                proposal = plan(row, original, glossary, cover=cover)
                result = {**row, **proposal, "decision": "review"}
                number = f"{len(results):05d}"
                source = preview / f"{number}-original.png"
                original.save(source)
                result["originalImage"] = source.relative_to(output).as_posix()
                if "style" in proposal:
                    rebuilt = render(original, proposal, font_path)
                    if rebuilt is not None:
                        path = preview / f"{number}-zh.png"
                        rebuilt.save(path)
                        comparison = Image.new("RGBA", (original.width * 2 + 8, original.height), (39, 42, 47, 255))
                        comparison.alpha_composite(original)
                        comparison.alpha_composite(rebuilt, (original.width + 8, 0))
                        pair = preview / f"{number}-comparison.png"
                        comparison.save(pair)
                        result.update(decision="preview", chineseImage=path.relative_to(output).as_posix(),
                                      chineseSha256=pixel_hash(rebuilt),
                                      comparisonImage=pair.relative_to(output).as_posix(),
                                      packable=can_pack(asset, entries) if row["kind"] == "Sprite" else False)
                    else:
                        result["reason"] = "translation-does-not-fit-or-no-change"
                results.append(result)
            except Exception as error:
                results.append({**row, "decision": "error", "reason": "preview-error", "detail": str(error)})
    return {"format": REPORT_FORMAT, "ocrCounts": dict(Counter(row["status"] for row in rows)),
            "decisions": dict(Counter(row["decision"] for row in results)), "images": results}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("report", type=Path)
    parser.add_argument("output", type=Path)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--approve", action="append", metavar="ATLAS/SPRITE")
    mode.add_argument("--auto", action="store_true", help="Use only supported and conservative preview styles")
    parser.add_argument("--rules", type=Path, required=True)
    parser.add_argument("--baseline", type=Path, required=True)
    args = parser.parse_args()
    inputs = [json.loads(path.read_text(encoding="utf-8-sig")) for path in (args.rules, args.baseline)]
    rules, baseline = approved_rules(args.report, args.approve or [], *inputs, automatic=args.auto)
    args.output.mkdir()
    for name, data in (("rules.json", rules), ("source-baseline.json", baseline)):
        (args.output / name).write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
