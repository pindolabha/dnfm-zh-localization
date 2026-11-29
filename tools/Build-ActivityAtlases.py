"""Build and preview Chinese activity atlas patches from a Windows resource snapshot."""
import argparse
import hashlib
import json
from pathlib import Path

import etcpak
from PIL import Image, ImageChops, ImageColor, ImageDraw, ImageFilter, ImageFont
import UnityPy
from UnityPy.streams import EndianBinaryReader

from atlas_geometry import clamped_area, glyph_bbox


def sha(data):
    return hashlib.sha256(data).hexdigest()


def image_box(rect, height):
    x0, x1 = round(rect.x), round(rect.x + rect.width)
    y0, y1 = round(rect.y), round(rect.y + rect.height)
    return x0, height - y1, x1, height - y0


def draw_label(image, rule, font_file):
    _, text, style, area, fill, ink = rule
    width, height = image.size
    # Text-only sprites: size the Chinese to the original glyph box, so the
    # replacement keeps the original visual size instead of filling the sprite.
    if style == "clear" and area is None:
        box = image.getchannel("A").getbbox()
        if box:
            area = [box[0] * 1000 / width, box[1] * 1000 / height,
                    box[2] * 1000 / width, box[3] * 1000 / height]
    if area is None:
        area = [0, 0, 1000, 1000]
    x0, y0, x1, y1 = [round(v * n / 1000) for v, n in zip(area, (width, height, width, height))]
    w, h = x1 - x0, y1 - y0
    if style == "clear":
        image = Image.new("RGBA", image.size)
    draw = ImageDraw.Draw(image)
    if style in {"panel", "banner"}:
        # Never cover more than the original glyph box: an oversized rule area
        # would paint over the artwork around the text.
        box = glyph_bbox(image.crop((x0, y0, x1, y1)))
        if box:
            box = (box[0] + x0, box[1] + y0, box[2] + x0, box[3] + y0)
        x0, y0, x1, y1 = clamped_area((x0, y0, x1, y1), box)
        w, h = x1 - x0, y1 - y0
    if style in {"panel", "banner", "stamp"}:
        draw.rectangle((x0, y0, x1 - 1, y1 - 1), fill=fill)
        if style == "banner":
            draw.rectangle((x0, y0, x1 - 1, y1 - 1), outline=ink, width=max(1, min(h, w) // 30))
    if style == "bubble":
        draw.rounded_rectangle((x0, y0, x1 - 1, y1 - 1), radius=h // 3, fill=fill)
    if style == "art":
        # Repaint the title in the original style: one diamond plate per
        # character, colours sampled from the source pixels, gradient glyphs.
        chars = text.splitlines()[0] if text.strip() else ""
        crop = image.crop((x0, y0, x1, y1)).convert("RGBA")
        ring = []
        for x in range(crop.width):
            for y in (0, 1, crop.height - 2, crop.height - 1):
                pixel = crop.getpixel((x, y))
                if pixel[3] > 128:
                    ring.append(pixel[:3])
        for y in range(crop.height):
            for x in (0, 1, crop.width - 2, crop.width - 1):
                pixel = crop.getpixel((x, y))
                if pixel[3] > 128:
                    ring.append(pixel[:3])

        def median_color(values, fallback):
            if not values:
                return fallback
            return tuple(sorted(channel)[len(channel) // 2] for channel in zip(*values))

        def mean_color(values, fallback):
            if not values:
                return fallback
            return tuple(sum(value[i] for value in values) // len(values) for i in range(3))

        plate = median_color(ring, (176, 59, 59))
        edge = tuple(min(255, int(value * 1.25) + 20) for value in plate)
        bright_top, bright_bottom, dark = [], [], []
        for y in range(crop.height):
            for x in range(crop.width):
                r, g, b, a = crop.getpixel((x, y))
                if a < 128:
                    continue
                luminance = 0.299 * r + 0.587 * g + 0.114 * b
                if luminance > 150 and max(r, g, b) - min(r, g, b) > 40:
                    (bright_top if y < crop.height // 2 else bright_bottom).append((r, g, b))
                elif luminance < 90:
                    dark.append((r, g, b))
        ink_top = mean_color(bright_top, (255, 240, 106))
        ink_bottom = mean_color(bright_bottom, (242, 162, 31))
        outline = mean_color(dark, (124, 29, 29))

        image.paste(Image.new("RGBA", (x1 - x0, y1 - y0), (0, 0, 0, 0)), (x0, y0))
        cell_width = w / max(1, len(chars))
        for index in range(len(chars)):
            cx = x0 + cell_width * (index + 0.5)
            cy = y0 + h / 2
            half_w, half_h = cell_width * 0.48, h * 0.48
            draw.polygon([(cx, cy - half_h), (cx + half_w, cy), (cx, cy + half_h), (cx - half_w, cy)],
                         fill=plate, outline=edge)

        size = max(4, int(h * 0.82))
        font = ImageFont.truetype(str(font_file), size)
        stroke_layer = Image.new("RGBA", image.size, (0, 0, 0, 0))
        stroke_draw = ImageDraw.Draw(stroke_layer)
        fill_mask = Image.new("L", image.size, 0)
        mask_draw = ImageDraw.Draw(fill_mask)
        for index, char in enumerate(chars):
            cx = x0 + cell_width * (index + 0.5)
            cy = y0 + h / 2
            bounds = stroke_draw.textbbox((0, 0), char, font=font, stroke_width=3)
            char_width = bounds[2] - bounds[0]
            if char_width > cell_width * 0.94:
                scale = cell_width * 0.94 / char_width
                font = ImageFont.truetype(str(font_file), max(4, int(size * scale)))
                stroke_draw = ImageDraw.Draw(stroke_layer)
                mask_draw = ImageDraw.Draw(fill_mask)
                bounds = stroke_draw.textbbox((0, 0), char, font=font, stroke_width=3)
                char_width = bounds[2] - bounds[0]
            position = (cx - char_width / 2 - bounds[0], cy - (bounds[3] - bounds[1]) / 2 - bounds[1])
            stroke_draw.text(position, char, font=font, fill=outline, stroke_width=3, stroke_fill=outline)
            mask_draw.text(position, char, font=font, fill=255)

        gradient = Image.new("RGBA", image.size, (0, 0, 0, 0))
        gradient_draw = ImageDraw.Draw(gradient)
        for y in range(y0, y1 + 1):
            ratio = (y - y0) / max(1, h)
            gradient_draw.line([(0, y), (image.width, y)],
                               fill=tuple(round(ink_top[i] + (ink_bottom[i] - ink_top[i]) * ratio) for i in range(3)))
        image.alpha_composite(Image.composite(gradient, stroke_layer, fill_mask))
        return image
    if style == "repaint":
        # Erase only the original glyph pixels (ink colour plus a dilated
        # outline) and keep the background art, then draw the Chinese on top.
        background = ImageColor.getrgb(fill)
        ink_rgb = ImageColor.getrgb(ink)
        crop = image.crop((x0, y0, x1, y1)).convert("RGBA")
        pixels = crop.load()
        mask = Image.new("L", crop.size, 0)
        masked = mask.load()
        for y in range(crop.height):
            for x in range(crop.width):
                r, g, b, a = pixels[x, y]
                if a > 64 and abs(r - ink_rgb[0]) + abs(g - ink_rgb[1]) + abs(b - ink_rgb[2]) < 180:
                    masked[x, y] = 255
        mask = mask.filter(ImageFilter.MaxFilter(5))
        crop.paste(Image.new("RGBA", crop.size, background + (255,)), (0, 0), mask)
        image.paste(crop, (x0, y0))
    lines = text.splitlines()
    stroke = 1 if style == "clear" and h >= 16 else 0
    inset = 0.96 if style == "clear" else 0.90

    def metrics(line, size):
        font = ImageFont.truetype(str(font_file), size)
        b = draw.textbbox((0, 0), line, font=font, stroke_width=stroke)
        return font, b, (b[2] - b[0], b[3] - b[1])

    def largest(line, cap):
        for candidate in range(max(4, cap), 3, -1):
            _, _, (line_width, _) = metrics(line, candidate)
            if line_width <= w * inset:
                return candidate
        raise ValueError(f"Text does not fit sprite {rule[0]}: {line!r}")

    # Art titles keep the original layout: a short headline is larger than a
    # long subtitle. Size each line to the box width, then scale the whole
    # block down until it fits the box height. Balanced multi-line text (body
    # copy, bubbles) falls through to the single-size path below.
    if style == "clear" and len(lines) > 1:
        sizes = [largest(line, int(h * inset)) for line in lines]
        while True:
            parts = [metrics(line, size) for line, size in zip(lines, sizes)]
            gaps = [max(1, size // 5) for size in sizes]
            total = sum(part[2][1] for part in parts) + sum(gaps[:-1])
            if total <= h * inset or max(sizes) <= 4:
                break
            ratio = (h * inset) / total
            sizes = [max(4, int(size * ratio)) for size in sizes]
        if max(sizes) / min(sizes) >= 1.35:
            y = y0 + (h - total) // 2
            for (line, size), (font, bounds, (line_width, line_height)), gap in zip(
                zip(lines, sizes), parts, gaps
            ):
                x = x0 + (w - line_width) // 2
                draw.text((x - bounds[0], y - bounds[1]), line, font=font, fill=ink, stroke_width=stroke,
                          stroke_fill="#4a295b" if stroke else None)
                y += line_height + gap
            return image

    for size in range(max(4, int(h / len(lines))), 3, -1):
        font = ImageFont.truetype(str(font_file), size)
        bounds = [draw.textbbox((0, 0), line, font=font, stroke_width=stroke) for line in lines]
        line_heights = [b - t for _, t, _, b in bounds]
        gap = max(1, size // 5)
        ink_height = sum(line_heights) + gap * (len(lines) - 1)
        if max(r - l for l, _, r, _ in bounds) <= w * inset and ink_height <= h * inset:
            break
    else:
        raise ValueError(f"Text does not fit sprite {rule[0]}: {text!r}")
    y = y0 + (h - ink_height) // 2
    for line, (l, t, r, _), line_height in zip(lines, bounds, line_heights):
        x = x0 + (w - (r - l)) // 2
        draw.text((x - l, y - t), line, font=font, fill=ink, stroke_width=stroke,
                  stroke_fill="#4a295b" if stroke else None)
        y += line_height + gap
    return image


def read_atlas(data):
    env = UnityPy.load(data)
    bundle, = env.files.values()
    sprites = {}
    atlas_entries = {}
    for obj in env.objects:
        if obj.type.name == "SpriteAtlas":
            atlas_entries.update(obj.read().m_RenderDataMap)
        if obj.type.name == "Sprite":
            sprite = obj.read()
            if sprite.m_Name in sprites:
                raise ValueError(f"Ambiguous sprite: {sprite.m_Name}")
            sprites[sprite.m_Name] = sprite
    return bundle, sprites, atlas_entries


def sprite_edits(sprites, entries, prefix, rules):
    edits = {}
    for rule in rules:
        name = prefix + rule[0]
        sprite = sprites[name]
        data = entries.get(sprite.m_RenderDataKey, sprite.m_RD)
        texture = data.texture.read()
        if data.settingsRaw not in (3, 67) or data.alphaTexture or texture.m_TextureFormat != 12 or texture.m_MipCount != 1:
            raise ValueError(f"Unsupported sprite or texture layout: {name}")
        edits.setdefault(texture.m_Name, (texture, {}))[1].setdefault(name, (sprite, data, []))[2].append(rule)
    return edits


def patch_texture(bundle, texture, edits, font_file):
    stream = texture.m_StreamData
    name = stream.path.rsplit("/", 1)[-1]
    w, h = texture.m_Width, texture.m_Height
    if w % 4 or h % 4 or stream.size != w * h or name not in bundle.files:
        raise ValueError(f"Unexpected BC3 resource: {texture.m_Name}")
    binary = bundle.files[name].bytes
    source = texture.image.convert("RGBA")
    edited = source.copy()
    approved = {}
    for sprite_name, (sprite, layout, rules) in edits.items():
        box = image_box(layout.textureRect, h)
        crop = source.crop(box)
        expected = sprite.image.convert("RGBA")
        if crop.size != expected.size or ImageChops.difference(expected, crop).getbbox(alpha_only=False):
            raise ValueError(f"Sprite crop does not match Unity export: {sprite_name}")
        approved[sprite_name] = sha(crop.tobytes())
        for rule in rules:
            crop = draw_label(crop, rule, font_file)
        edited.paste(crop, box)
    dirty = ImageChops.difference(source, edited).getbbox(alpha_only=False)
    if dirty is None:
        raise ValueError(f"No edits in {texture.m_Name}")
    encoded = etcpak.compress_bc3(edited.transpose(Image.Transpose.FLIP_TOP_BOTTOM).tobytes(), w, h)
    if len(encoded) != stream.size or len(binary) < stream.offset + stream.size:
        raise ValueError("BC3 stream size mismatch")
    output = bytearray(binary)
    x0, y0, x1, y1 = dirty
    for y in range(y0 // 4 * 4, y1, 4):
        for x in range(x0 // 4 * 4, x1, 4):
            block = x, y, x + 4, y + 4
            if ImageChops.difference(source.crop(block), edited.crop(block)).getbbox(alpha_only=False):
                offset = ((h - y - 4) // 4 * (w // 4) + x // 4) * 16
                start = stream.offset + offset
                output[start:start + 16] = encoded[offset:offset + 16]
    resource = EndianBinaryReader(bytes(output))
    resource.flags = bundle.files[name].flags
    bundle.files[name] = resource
    return approved


def build(args):
    rules_path = args.rules
    config = json.loads(rules_path.read_text(encoding="utf-8"))
    lock = None if args.review else json.loads(args.baseline.read_text(encoding="utf-8"))
    original_root = args.game.resolve() / "DNFM_Data/StreamingAssets/bundles"
    destination = args.output.resolve()
    if destination.is_relative_to(args.game.resolve()):
        raise ValueError("Output directory must be outside the game directory")
    destination.mkdir()
    preview = destination / "preview"
    preview.mkdir()
    manifest = {}
    actual_lock = {}
    output_bundles = {}
    for name, (prefix, rules) in config.items():
        if not name.startswith("ui_atlas_") or Path(name).name != name or not name.endswith(".npk"):
            raise ValueError(f"Invalid atlas name: {name}")
        original = (original_root / name).read_bytes()
        bundle, sprites, entries = read_atlas(original)
        actual_lock[name] = {}
        edits = sprite_edits(sprites, entries, prefix, rules)
        for texture, changes in edits.values():
            actual_lock[name].update(patch_texture(bundle, texture, changes, args.font))
        if lock is not None and lock.get(name) != actual_lock[name]:
            raise ValueError(f"Source sprite pixels changed, review needed: {name}")
        result = bundle.save(packer="lz4")
        _, rebuilt_sprites, _ = read_atlas(result)
        for sprite_name in actual_lock[name]:
            actual_image = rebuilt_sprites[sprite_name].image.convert("RGBA")
            if sha(actual_image.tobytes()) == actual_lock[name][sprite_name]:
                raise ValueError(f"Texture changes did not survive round trip: {sprite_name}")
            actual_image.save(preview / (sprite_name + ".png"))
        if not args.review:
            output_bundles[name] = result
        manifest[name] = {"originalSha256": sha(original), "patchedSha256": sha(result),
                          "spriteCount": len(actual_lock[name])}
        print(name, manifest[name]["spriteCount"], flush=True)
    for name, result in output_bundles.items():
        (destination / name).write_bytes(result)
    (destination / "activity-atlases.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    if args.review:
        (destination / "reviewed-pixels.json").write_text(
            json.dumps(actual_lock, indent=2, sort_keys=True) + "\n", encoding="utf-8"
        )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--rules", type=Path, default=Path(__file__).with_name("activity-atlas-labels.json"))
    parser.add_argument("--baseline", type=Path, default=Path(__file__).with_name("activity-atlas-pixels.json"))
    parser.add_argument("--font", type=Path, default=Path("C:/Windows/Fonts/msyhbd.ttc"))
    parser.add_argument("--review", action="store_true", help="Write previews and proposed pixel hashes for review")
    build(parser.parse_args())



