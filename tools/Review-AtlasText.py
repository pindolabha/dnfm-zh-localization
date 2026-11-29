"""Compare atlas text before/after and report size and overflow metrics.

For every rule in activity-atlas-labels.json, crop the sprite from the original
bundle and from the built bundle, measure the text bounding boxes, and write a
JSON report plus side-by-side PNGs.

    python tools/Review-AtlasText.py output/shop-build-root output/activity-atlas-build4 tools/activity-atlas-labels.json output/atlas-text-review
"""
import argparse
import json
from pathlib import Path

import UnityPy
from PIL import Image, ImageChops, ImageDraw

from atlas_geometry import clamped_area, glyph_bbox


def load_sprites(bundle):
    env = UnityPy.load(str(bundle))
    sprites = {}
    for obj in env.objects:
        if obj.type.name != "Sprite":
            continue
        sprite = obj.read()
        sprites[sprite.m_Name] = sprite.image.convert("RGBA")
    return sprites


def alpha_bbox(image):
    return image.getchannel("A").getbbox()


def color_bbox(image, color, tolerance=40):
    mask = Image.new("L", image.size, 0)
    pixels = image.load()
    out = mask.load()
    for y in range(image.height):
        for x in range(image.width):
            px = pixels[x, y]
            if px[3] < 16:
                continue
            if abs(px[0] - color[0]) <= tolerance and abs(px[1] - color[1]) <= tolerance and abs(px[2] - color[2]) <= tolerance:
                out[x, y] = 255
    return mask.getbbox()


def parse_color(value):
    value = value.lstrip("#")
    return tuple(int(value[i:i + 2], 16) for i in (0, 2, 4))




def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("original_root", type=Path)
    parser.add_argument("built_root", type=Path)
    parser.add_argument("rules", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()

    rules = json.loads(args.rules.read_text(encoding="utf-8"))
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "pair").mkdir(exist_ok=True)
    report = []

    for atlas, (prefix, entries) in rules.items():
        original_path = args.original_root / "DNFM_Data/StreamingAssets/bundles" / atlas
        built_path = args.built_root / atlas
        if not original_path.exists() or not built_path.exists():
            continue
        original = load_sprites(original_path)
        built = load_sprites(built_path)
        counts = {}
        for item in entries:
            counts[item[0]] = counts.get(item[0], 0) + 1
        for rule in entries:
            sprite_name = prefix + rule[0]
            if sprite_name not in original or sprite_name not in built:
                report.append({"atlas": atlas, "sprite": sprite_name, "status": "missing"})
                continue
            before = original[sprite_name]
            after = built[sprite_name]
            style = rule[2]
            text = rule[1]
            record = {
                "atlas": atlas,
                "sprite": sprite_name,
                "style": style,
                "lines": text.count("\n") + 1,
                "chars": len(text.replace("\n", "")),
            }
            if style == "clear":
                before_box = alpha_bbox(before)
                after_box = alpha_bbox(after)
                if before_box and after_box:
                    bh = before_box[3] - before_box[1]
                    ah = after_box[3] - after_box[1]
                    bw = before_box[2] - before_box[0]
                    aw = after_box[2] - after_box[0]
                    record.update({
                        "before_box": before_box,
                        "after_box": after_box,
                        "height_ratio": round(ah / bh, 3) if bh else None,
                        "width_ratio": round(aw / bw, 3) if bw else None,
                        "overflow": after_box[0] < before_box[0] - 2 or after_box[1] < before_box[1] - 2 or
                                    after_box[2] > before_box[2] + 2 or after_box[3] > before_box[3] + 2,
                    })
                    if ah > bh * 1.15 or ah < bh * 0.6:
                        record["flag"] = "size"
                    elif record["overflow"]:
                        record["flag"] = "overflow"
                else:
                    record["flag"] = "empty"
            else:
                area = rule[3] or [0, 0, 1000, 1000]
                x0, y0, x1, y1 = [round(v * n / 1000) for v, n in zip(area, (before.width, before.height, before.width, before.height))]
                glyphs = glyph_bbox(before.crop((x0, y0, x1, y1)))
                if glyphs:
                    glyphs = (glyphs[0] + x0, glyphs[1] + y0, glyphs[2] + x0, glyphs[3] + y0)
                effective = clamped_area((x0, y0, x1, y1), glyphs)
                ex0, ey0, ex1, ey1 = effective
                after_area = after.crop(effective)
                after_ink = color_bbox(after_area, parse_color(rule[5])) if len(rule) > 5 else None
                if after_ink:
                    after_ink = (after_ink[0] + ex0, after_ink[1] + ey0, after_ink[2] + ex0, after_ink[3] + ey0)
                    text_height = after_ink[3] - after_ink[1]
                    record["text_height"] = text_height
                    record["area_height"] = ey1 - ey0
                    record["height_ratio"] = round(text_height / (ey1 - ey0), 3) if ey1 > ey0 else None
                    if text_height > (ey1 - ey0) or text_height < (ey1 - ey0) * 0.25:
                        record["flag"] = "size"
                if style in ("panel", "banner", "stamp") and len(rule) > 4:
                    ring = []
                    for x in range(x0, x1):
                        for y in (y0, y1 - 1):
                            pixel = before.getpixel((x, y))
                            if pixel[3] > 128: ring.append(pixel[:3])
                    for y in range(y0, y1):
                        for x in (x0, x1 - 1):
                            pixel = before.getpixel((x, y))
                            if pixel[3] > 128: ring.append(pixel[:3])
                    if ring:
                        background = tuple(sorted(channel)[len(channel) // 2] for channel in zip(*ring))
                        fill = parse_color(rule[4])
                        distance = sum(abs(background[i] - fill[i]) for i in range(3))
                        record["fill_distance"] = distance
                        if distance > 120:
                            record["flag"] = "fill_mismatch"
                record.update({"area": list(effective), "after_ink": after_ink})
                if style == "bubble":
                    bx0, by0, bx1, by1 = x0, y0, x1, y1
                else:
                    bx0, by0, bx1, by1 = ex0, ey0, ex1, ey1
                outside = Image.new("L", before.size, 255)
                ImageDraw.Draw(outside).rectangle((bx0 - 6, by0 - 6, bx1 + 5, by1 + 5), fill=0)
                changed = ImageChops.difference(before, after)
                changed = Image.composite(changed, Image.new("RGBA", before.size, (0, 0, 0, 0)), outside)
                if counts.get(rule[0], 0) == 1 and changed.getbbox():
                    record["art_changed_outside"] = True
                    record["flag"] = "art_changed_outside"
                if glyphs:
                    glyph_width = glyphs[2] - glyphs[0]
                    glyph_height = glyphs[3] - glyphs[1]
                    if glyph_width > 0 and glyph_height > 0:
                        record["area_vs_glyph"] = [
                            round((ex1 - ex0) / glyph_width, 2),
                            round((ey1 - ey0) / glyph_height, 2),
                        ]
                        if (ex1 - ex0) > glyph_width * 1.35 or (ey1 - ey0) > glyph_height * 1.35:
                            record["flag"] = "panel_covers_art"
                if after_ink:
                    after_ink = (after_ink[0] + x0, after_ink[1] + y0, after_ink[2] + x0, after_ink[3] + y0)
                    text_height = after_ink[3] - after_ink[1]
                    record["text_height"] = text_height
                    record["area_height"] = y1 - y0
                    record["height_ratio"] = round(text_height / (y1 - y0), 3) if y1 > y0 else None
                    if text_height > (y1 - y0) or text_height < (y1 - y0) * 0.25:
                        record["flag"] = "size"
                record.update({"area": [x0, y0, x1, y1], "after_ink": after_ink})
            side = Image.new("RGBA", (before.width * 2 + 8, before.height), (32, 32, 32, 255))
            side.paste(before, (0, 0))
            side.paste(after, (before.width + 8, 0))
            side.save(args.output / "pair" / f"{sprite_name}.png")
            report.append(record)

    (args.output / "atlas-text-review.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    flagged = [row for row in report if row.get("flag")]
    print(json.dumps({"rules": len(report), "flagged": len(flagged)}, ensure_ascii=False))
    for row in flagged:
        print(f"  {row.get('flag')}: {row.get('sprite')} {row.get('height_ratio')} / {row.get('width_ratio')}")


if __name__ == "__main__":
    main()





