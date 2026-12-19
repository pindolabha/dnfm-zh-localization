"""Conservative offline previews for Korean text baked into UI images."""
from collections import Counter, defaultdict
import hashlib
import re
import unicodedata

from PIL import Image, ImageChops, ImageDraw, ImageFont
from atlas_lettering import retouch
from image_gradient import gradient_ink


ARTWORK = re.compile(r"banner|(?:^|_)bg(?:\d|_|$)|background|title|logo|emblem|badge|glow", re.I)
HAN = re.compile(r"[㐀-鿿]")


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
    if image.width > 512 or image.height > 160:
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
    return plan_region(image, (left, top, right, bottom), text, glossary[text], cover=cover)


def plan_region(image, text_box, source, translation, *, cover=False, margin_limit=None):
    left, top, right, bottom = text_box
    if not (0 <= left < right <= image.width and 0 <= top < bottom <= image.height):
        return {"reason": "invalid-ocr-box"}
    margin = max(2, (bottom - top) // 5)
    if margin_limit is not None:
        margin = min(margin, margin_limit)
    area = (max(0, left - margin), max(0, top - margin),
            min(image.width, right + margin), min(image.height, bottom + margin))
    details = {"source": source, "translation": translation, "box": list(area)}
    if cover:
        return dict(details, style="cover", textBox=[left, top, right, bottom])
    alpha = image.getchannel("A")
    if alpha.crop(area).getextrema()[0] == 255:
        colors = flat_colors(image, area)
        if colors is not None:
            background, foreground = colors
            return dict(details, style="flat", background=background, foreground=foreground)
        text_box = [left, top, right, bottom]
        separated = gradient_ink(image, area, text_box)
        if separated is not None:
            return dict(details, style="gradient", textBox=text_box, foreground=separated[1])
        if margin_limit is not None:
            ink = regional_ink(image, area, text_box)
            if ink is not None:
                foreground, tolerance = ink
                return dict(details, style="regional-ink", foreground=foreground, tolerance=tolerance)
    else:
        visible = alpha.getbbox()
        if visible and all(area[i] <= visible[i] if i < 2 else area[i] >= visible[i] for i in range(4)):
            ink = Counter(pixel[:3] for pixel in image.crop(area).get_flattened_data() if pixel[3] >= 224)
            if ink and ink.most_common(1)[0][1] >= sum(ink.values()) * .6:
                return dict(details, style="transparent", foreground=ink.most_common(1)[0][0])
    return dict(details, reason="background-or-extra-artwork")


def intersects(left, right):
    return all(left[i] < right[i + 2] and right[i] < left[i + 2] for i in (0, 1))


def regional_ink(image, area, text_box):
    # Compare the ink candidates with the ring around the OCR rectangle.
    x0, y0, x1, y1 = area
    l, t, r, b = text_box
    pixels = image.load()
    ring = [pixels[x, y][:3] for y in range(y0, y1) for x in range(x0, x1)
            if not (l <= x < r and t <= y < b)]
    if not ring or any(max(channel) - min(channel) > 140 for channel in zip(*ring)):
        return None
    def luminance(rgb):
        return (rgb[0] * 3 + rgb[1] * 6 + rgb[2]) // 10
    low, high = min(map(luminance, ring)), max(map(luminance, ring))
    if high - low > 75:
        return None
    dark, light = [], []
    for y in range(t, b):
        for x in range(l, r):
            rgb = pixels[x, y][:3]
            level = luminance(rgb)
            if level < low - 28:
                dark.append(rgb)
            elif level > high + 28:
                light.append(rgb)
    ink, other = sorted((dark, light), key=len, reverse=True)
    area_pixels = (r - l) * (b - t)
    if not max(8, area_pixels * .05) <= len(ink) <= area_pixels * .55 or len(other) > len(ink) * .10:
        return None
    foreground = dominant_color(ink)
    def distance(rgb):
        return sum(abs(a - b) for a, b in zip(foreground, rgb))
    tolerance = min(210, min(map(distance, ring)) * 2 // 3)
    if tolerance < 45 or sum(distance(rgb) <= tolerance for rgb in ink) < len(ink) * .8:
        return None
    return foreground, tolerance


def plan_regions(row, image, glossary):
    if row.get("ocrErrors"):
        return []
    regions = list(row.get("regions", []))
    for hit in row.get("hits", []):
        if normalize(hit["text"]) in glossary:
            regions.extend({"text": hit["text"], "box": hit["box"], "korean": True, "variant": variant}
                           for variant in hit["variants"])
    replacements = []
    for region in regions:
        source = normalize(region["text"])
        if not region["korean"] or source not in glossary:
            continue
        target = glossary[source]
        peers = [other for other in regions if other["korean"] and
                 glossary.get(normalize(other["text"])) == target and same_region(region["box"], other["box"])]
        if len({other["variant"] for other in peers}) < 2:
            continue
        boxes = [other["box"] for other in peers]
        box = [min(b[0] for b in boxes), min(b[1] for b in boxes),
               max(b[2] for b in boxes), max(b[3] for b in boxes)]
        if box[2] - box[0] > 512 or box[3] - box[1] > 160:
            continue
        proposal = plan_region(image, box, source, target, margin_limit=2)
        if "style" not in proposal:
            continue
        x0, y0, x1, y1 = proposal["box"]
        sample_area = (x0 - 3, y0 - 2, x1 + 3, y1 + 2)
        if any(intersects(sample_area, other["box"])
               and (other["variant"] not in {"bright-ink", "strong-ink", "alpha-ink", "warm-ink", "warm-bright"} or
                    not same_region(box, other["box"]))
               for other in regions if other not in peers):
            continue
        if not any(intersects(sample_area, other["box"]) for other in replacements):
            replacements.append(proposal)
    return replacements


def plan_isolated_text(row, image, glossary):
    """Re-letter a transparent text-only sprite when OCR also explains its visible bounds."""
    alpha = image.getchannel("A")
    visible = alpha.point(lambda value: 255 if value >= 96 else 0).getbbox()
    if row.get("ocrErrors") or visible is None or sum(alpha.histogram()[:32]) < image.width * image.height * .20:
        return None
    if image.width > 700 or image.height > 220:
        return None
    variants = defaultdict(list)
    for region in row.get("regions", []):
        variants[region["variant"]].append(region)
    matches = defaultdict(list)
    uncertain = []
    for regions in variants.values():
        text = normalize(" ".join(region["text"].strip("|lI") for region in regions))
        target = glossary.get(text)
        if target:
            matches[target].append((text, [region["box"] for region in regions]))
        elif len(regions) == 1:
            uncertain.append((text, regions[0]["box"]))
    if len(matches) != 1:
        return None
    target, choices = next(iter(matches.items()))
    if len(choices) == 1:
        source = choices[0][0]
        if len(source) >= 4 and len(choices[0][1]) == 1:
            for text, box in uncertain:
                if (text.rstrip("1Il|") == source[:-1] and text != source[:-1]
                        and same_region(box, choices[0][1][0])):
                    choices.append((source, [box]))
                    break
    if len(choices) < 2:
        return None
    boxes = [box for _, group in choices for box in group]
    x0, y0 = min(box[0] for box in boxes), min(box[1] for box in boxes)
    x1, y1 = max(box[2] for box in boxes), max(box[3] for box in boxes)
    margin = max(3, (y1 - y0) // 7)
    ink_bounds = alpha.getbbox()
    if not (x0 - margin <= visible[0] < visible[2] <= x1 + margin
            and y0 - margin <= visible[1] < visible[3] <= y1 + margin
            and x0 - 2 * margin <= ink_bounds[0] < ink_bounds[2] <= x1 + 2 * margin
            and y0 - 2 * margin <= ink_bounds[1] < ink_bounds[3] <= y1 + 2 * margin):
        return None
    colors = [pixel[:3] for pixel in image.crop(visible).get_flattened_data() if pixel[3] >= 224]
    foreground = dominant_color(colors)
    if foreground is None:
        return None
    return {"style": "transparent", "box": list(ink_bounds), "foreground": foreground,
            "translation": target, "source": choices[0][0]}


def flat_colors(image, area):
    left, top, right, bottom = area
    width, height = image.size
    if not (left >= 2 and top >= 2 and right <= width - 2 and bottom <= height - 2):
        return None  # Never cover a border or an image edge.
    region = image.crop((left - 2, top - 2, right + 2, bottom + 2))
    if region.getchannel("A").getextrema()[0] != 255:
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


def render_cover(image, proposal, font_path):
    before = image.crop(proposal["box"])
    ox, oy = proposal["box"][:2]
    x0, y0, x1, y1 = proposal["textBox"]
    separated = cover_ink(before, (x0 - ox, y0 - oy, x1 - ox, y1 - oy))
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
    if proposal["style"] == "heading":
        from activity_titles import paint_heading
        return paint_heading(image, proposal, font_path)
    if proposal["style"] == "detected":
        from detected_text import render_line
        return render_line(image, proposal, font_path)
    if proposal["style"] == "cover":
        return render_cover(image, proposal, font_path)
    before = image.crop(proposal["box"])
    if proposal["style"] == "side-rails":
        foreground = proposal["foreground"]
        left, top, right, bottom = proposal["box"]
        after = Image.new("RGBA", (2, before.height))
        for i, x in enumerate((left-1, right)):
            after.paste(image.crop((x, top, x+1, bottom)), (i, 0))
        after = after.resize(before.size, Image.Resampling.BILINEAR)
    elif proposal["style"] == "dark-strip":
        foreground = proposal["foreground"]
        after = before.copy()
        # Reconstruct from the two verified dark rails without crossing the strip.
        for x in range(before.width):
            top, bottom = before.getpixel((x, 0)), before.getpixel((x, before.height - 1))
            for y in range(1, before.height-1):
                f = y/(before.height-1)
                after.putpixel((x, y), tuple(round(a*(1-f)+b*f) for a,b in zip(top,bottom)))
    elif proposal["style"] == "gradient":
        separated = gradient_ink(image, proposal["box"], proposal["textBox"])
        if separated is None:
            return None
        after, foreground = separated
    elif proposal["style"] == "regional-ink":
        foreground = proposal["foreground"]
        output = image.copy()
        color = "#{:02x}{:02x}{:02x}".format(*foreground)
        retouch(output, proposal["box"], [color], proposal["tolerance"], 2)
        after = output.crop(proposal["box"])
    else:
        after = before.copy()
        foreground = proposal["foreground"]
        fill = (*proposal["background"], 255) if proposal["style"] == "flat" else (0, 0, 0, 0)
        after.paste(fill, (0, 0, after.width, after.height))
    color = (*foreground, 255)
    draw = ImageDraw.Draw(after)
    text = proposal["translation"]
    stroke = max(1, after.height // 26) if proposal.get("outline") else 0
    for size in range(after.height - 2, 9, -1):
        font = ImageFont.truetype(str(font_path), size)
        left, top, right, bottom = draw.textbbox((0, 0), text, font=font, stroke_width=stroke)
        w, h = right - left, bottom - top
        if 0 < w <= after.width - 4 and 0 < h <= after.height - 4:
            draw.text(((after.width - w) // 2 - left, (after.height - h) // 2 - top), text, font=font, fill=color,
                      stroke_width=stroke, stroke_fill=tuple(proposal.get("outline", foreground)))
            if ImageChops.difference(before, after).getbbox(alpha_only=False) is None:
                return None
            output = image.copy()
            output.paste(after, proposal["box"][:2])
            return output
    return None


def export_previews(rows, bundles, output, glossary, font_path, load_bundle, *, cover=False, regional=False):
    selected = defaultdict(list)
    for row in rows:
        if row["status"] == "korean" or (row["status"] == "no-korean-detected" and row["reviewPriority"]):
            selected[row["atlas"]].append(row)
    preview = output / "image-previews"
    preview.mkdir()
    results = []
    for atlas, group in selected.items():
        objects = defaultdict(list)
        try:
            env = load_bundle(str(bundles / atlas))
            for obj in env.objects:
                kind = obj.type.name
                if kind in {"Sprite", "Texture2D"}:
                    objects[kind, obj.peek_name() or str(obj.path_id)].append(obj)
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
                original = matches[0].read().image.convert("RGBA")
                if list(original.size) != row["size"] or hashlib.sha256(original.tobytes()).hexdigest() != row["sha256"]:
                    results.append({**row, "decision": "review", "reason": "source-changed"})
                    continue
                proposal = plan(row, original, glossary, cover=cover)
                result = {**row, **proposal, "decision": "review"}
                number = f"{len(results):05d}"
                source = preview / f"{number}-original.png"
                original.save(source)
                result["originalImage"] = source.relative_to(output).as_posix()
                candidates = (plan_regions(row, original, glossary) if regional and not cover and row.get("regions")
                              else [proposal] if "style" in proposal else [])
                if candidates:
                    rebuilt = original
                    accepted = []
                    for candidate in candidates:
                        updated = render(rebuilt, candidate, font_path)
                        if updated is not None:
                            rebuilt = updated
                            accepted.append(candidate)
                    if accepted:
                        path = preview / f"{number}-zh.png"
                        rebuilt.save(path)
                        comparison = Image.new("RGBA", (original.width * 2 + 8, original.height), (39, 42, 47, 255))
                        comparison.alpha_composite(original)
                        comparison.alpha_composite(rebuilt, (original.width + 8, 0))
                        pair = preview / f"{number}-comparison.png"
                        comparison.save(pair)
                        result.update(decision="preview", chineseImage=path.relative_to(output).as_posix(),
                                      comparisonImage=pair.relative_to(output).as_posix())
                        if regional and not cover:
                            result.pop("reason", None)
                            result["replacements"] = accepted
                    else:
                        result["reason"] = "translation-does-not-fit-or-no-change"
                results.append(result)
            except Exception as error:
                results.append({**row, "decision": "error", "reason": "preview-error", "detail": str(error)})
    return {"format": "dnfm-offline-image-localization-v1", "ocrCounts": dict(Counter(row["status"] for row in rows)),
            "decisions": dict(Counter(row["decision"] for row in results)), "images": results}
