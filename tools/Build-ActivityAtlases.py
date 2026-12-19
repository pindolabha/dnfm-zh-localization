"""Build and preview Chinese activity atlas patches from a Windows resource snapshot."""
import argparse
from functools import partial
import hashlib
import json
import multiprocessing
import os
from pathlib import Path
import sys
from collections import defaultdict

import etcpak
from PIL import Image, ImageChops, ImageColor, ImageDraw, ImageFilter, ImageFont
import UnityPy
from UnityPy.streams import EndianBinaryReader

from atlas_geometry import (bind_local, edit_area, local_packing, same_visible_art, sprite_objects,
                            sprite_texture, standalone_textures, supported_texture)
from atlas_discovery import is_image_resource, is_search_image
from atlas_lettering import lettering, retouch
from desktop_image_ocr import scan_new_images
from desktop_batches import atomic_bytes, raise_on_memory_error, render_workers, run_batches
from desktop_lookup import Lookup, verify_index
from event_scene_text import is_ui_scene, patch_scene_text, scene_translations
from image_localization import render as render_ocr_label, replace_approved_image, translations
from image_ocr import read_json
from image_reuse import reviewed_art
from offline_translation import OfflineTranslator


def sha(data):
    return hashlib.sha256(data).hexdigest()


def image_box(rect, height):
    x0, x1 = round(rect.x), round(rect.x + rect.width)
    y0, y1 = round(rect.y), round(rect.y + rect.height)
    return x0, height - y1, x1, height - y0


def draw_label(image, rule, font_file):
    _, text, style, _, fill, ink = rule[:6]
    options = rule[6] if len(rule) > 6 else {}
    if style == "image":
        return replace_approved_image(image, rule)
    display_font = str(font_file)
    if style == "ocr-label":
        rendered = render_ocr_label(image, options, font_file)
        if rendered is None:
            raise ValueError(f"OCR label does not fit sprite {rule[0]}")
        return rendered
    if options.get("serif") and font_file.with_name("simsun.ttc").is_file():
        display_font = str(font_file.with_name("simsun.ttc"))
    if style == "lettering":
        return lettering(image, options, display_font)
    if style not in {"clear", "panel", "bubble", "repaint", "retouch"}:
        raise ValueError(f"Unsupported style {style!r} for {rule[0]}")
    x0, y0, x1, y1 = edit_area(image, rule)
    w, h = x1 - x0, y1 - y0
    if style == "clear":
        image = Image.new("RGBA", image.size)
    draw = ImageDraw.Draw(image)
    if style == "panel":
        draw.rectangle((x0, y0, x1 - 1, y1 - 1), fill=fill)
    if style == "bubble":
        draw.rounded_rectangle((x0, y0, x1 - 1, y1 - 1), radius=h // 3, fill=fill)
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
    if style == "retouch":
        retouch(image, (x0, y0, x1, y1), options["source_colors"], options["tolerance"], options.get("grow", 1))
        draw = ImageDraw.Draw(image)
        if "angle" in options:
            font = ImageFont.truetype(display_font, options["size"])
            left, top, right, bottom = font.getbbox(text)
            layer = Image.new("RGBA", (right - left, bottom - top))
            ImageDraw.Draw(layer).text((-left, -top), text, font=font, fill=ink)
            layer = layer.rotate(options["angle"], resample=Image.Resampling.BICUBIC, expand=True)
            if layer.width > w or layer.height > h:
                raise ValueError(f"Rotated label does not fit sprite {rule[0]}")
            image.alpha_composite(layer, (x0 + (w - layer.width) // 2, y0 + (h - layer.height) // 2))
            return image
    lines = text.splitlines()
    stroke = options.get("stroke", 1 if style == "clear" and h >= 16 else 0)
    inset = 0.96 if style == "clear" else 0.90

    def metrics(line, size):
        font = ImageFont.truetype(display_font, size)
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
                          stroke_fill=(ink if style == "retouch" else "#4a295b") if stroke else None)
                y += line_height + gap
            return image

    for size in range(max(4, int(h / len(lines))), 3, -1):
        font = ImageFont.truetype(display_font, size)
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
                  stroke_fill=(ink if style == "retouch" else "#4a295b") if stroke else None)
        y += line_height + gap
    return image


def read_atlas(data, env=None):
    if env is None:
        env = UnityPy.load(data)
    bundle = env.file
    sprites = {key: obj.read() for key, obj in sprite_objects(env).items()}
    packing = local_packing(env)
    atlas_entries = {key: item[1] for key, item in packing.items()}
    for sprite in sprites.values():
        bind_local(sprite, packing)
    return bundle, sprites, atlas_entries


def sprite_edits(sprites, entries, prefix, rules):
    edits = {}
    for rule in rules:
        if rule[2] == "preserve":
            continue
        name = prefix + rule[0]
        sprite = sprites[name]
        layout = sprite_texture(sprite, entries)
        if layout is None:
            raise ValueError(f"Unsupported sprite or texture layout: {name}")
        data, texture = layout
        edits.setdefault(texture.m_Name, (texture, {}))[1].setdefault(name, (sprite, data, []))[2].append(rule)
    return edits


def shared_blocks(texture, edits, sprites, atlas_entries):
    """Mark compression blocks also occupied by any untouched sprite."""
    width, height = texture.m_Width, texture.m_Height
    protected = Image.new("L", ((width+3) // 4, (height+3) // 4))
    draw = ImageDraw.Draw(protected)
    pixels = Image.new("L", (width, height))
    pixel_draw = ImageDraw.Draw(pixels)
    for name, sprite in sprites.items():
        if name in edits:
            continue
        layout = atlas_entries.get(sprite.m_RenderDataKey, sprite.m_RD)
        if not layout.texture or layout.texture.m_FileID or layout.texture.m_PathID != texture.object_reader.path_id:
            continue
        x0, y0, x1, y1 = image_box(layout.textureRect, height)
        if x1 > x0 and y1 > y0:
            draw.rectangle((x0 // 4, y0 // 4, (x1 - 1) // 4, (y1 - 1) // 4), fill=255)
            pixel_draw.rectangle((x0, y0, x1 - 1, y1 - 1), fill=255)
    return protected, pixels


def clear_shared_alpha(block, x, y, original, edited, protected):
    # Keep the original block endpoints and all neighboring texels. A BC3
    # alpha index can clear selected pixels when the original palette has zero.
    first, second = block[0], block[1]
    if first == 0:
        transparent = 0
    elif second == 0:
        transparent = 1
    elif first <= second:
        transparent = 6
    else:
        return block
    indices = int.from_bytes(block[2:8], "little")
    for row in range(4):
        for column in range(4):
            px, py = x + column, y + row
            if not protected[px, py] and original[px, py] and not edited[px, py]:
                shift = 3 * ((3 - row) * 4 + column)
                indices = (indices & ~(7 << shift)) | (transparent << shift)
    return block[:2] + indices.to_bytes(6, "little") + block[8:]


RECOVERABLE = (OSError, ValueError, KeyError, IndexError, AttributeError, RuntimeError, NotImplementedError)


def _apply_labels(image, rules, font, reject):
    # OCR boxes are independent. Hand-authored layers (e.g. erase then add
    # a heading) must succeed together, or we would leave a blank graphic.
    if reject is None or len(rules) <= 1 or any(row[2] != "ocr-label" for row in rules):
        for row in rules:
            image = draw_label(image, row, font)
        return image
    applied = 0
    for row in rules:
        try:
            image = draw_label(image, row, font)
            applied += 1
        except RECOVERABLE as error:
            raise_on_memory_error(error)
            reject(row[0], f"OCR box {row[6].get('box')}: {error}")
    return image if applied else None


def patch_texture(bundle, texture, edits, font_file, sprites, atlas_entries, reject=None):
    source = texture.image.convert("RGBA")
    h = source.height
    edited = source.copy()
    approved = {}
    for sprite_name, (sprite, layout, rules) in edits.items():
        try:
            box = image_box(layout.textureRect, h)
            crop = source.crop(box)
            flipped = layout.settingsRaw == 69  # Packed with horizontal flip.
            if flipped:
                crop = crop.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
            expected = sprite.image.convert("RGBA")
            if crop.size != expected.size:
                raise ValueError(f"Sprite crop does not match Unity export: {sprite_name}")
            difference = ImageChops.difference(expected, crop)
            visible = expected.getchannel("A").point(lambda value: 255 if value else 0)
            if any(ImageChops.multiply(channel, visible).getbbox() for channel in difference.split()):
                raise ValueError(f"Visible sprite crop does not match Unity export: {sprite_name}")
            crop = _apply_labels(crop, rules, font_file, reject)
            if crop is None:
                continue
            if flipped:
                crop = crop.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
            edited.paste(crop, box)
            approved[sprite_name] = sha(expected.tobytes())
        except RECOVERABLE as error:
            raise_on_memory_error(error)
            if reject is None:
                raise
            reject(sprite_name, error)
    if approved:
        # A rejected neighbour must be protected even if it was in the
        # initial edit list. Shared compression blocks include both sprites.
        write_texture(bundle, texture, source, edited, approved, sprites, atlas_entries)
    return approved


def _replace_stream(bundle, name, output):
    resource = EndianBinaryReader(bytes(output))
    resource.flags = bundle.files[name].flags
    bundle.files[name] = resource


def _raw_pixels(image, mode):
    if mode == "RGB" and image.getchannel("A").getextrema() != (255, 255):
        raise ValueError("An RGB24 texture cannot store transparent edits")
    return image.convert(mode).tobytes("raw", mode, 0, -1)


def write_texture(bundle, texture, source, edited, protected_edits, sprites, atlas_entries):
    stream = texture.m_StreamData
    name = stream.path.rsplit("/", 1)[-1]
    w, h = texture.m_Width, texture.m_Height
    block_bytes = 8 if texture.m_TextureFormat == 10 else 16
    if (not supported_texture(texture) or name not in bundle.files
            or source.size != (w, h) or edited.size != source.size):
        raise ValueError(f"Unexpected texture resource: {texture.m_Name}")
    binary = bundle.files[name].bytes
    if len(binary) < stream.offset + stream.size:
        raise ValueError("Texture stream size mismatch")
    difference = ImageChops.difference(source, edited)
    dirty = difference.getbbox(alpha_only=False)
    if dirty is None:
        raise ValueError(f"No edits in {texture.m_Name}")
    if texture.m_TextureFormat in (3, 4):
        # Standalone sprites are also shipped uncompressed, including banners
        # with odd dimensions. Verify the channel order, stride and origin
        # against every original byte before replacing just this substream.
        mode = "RGB" if texture.m_TextureFormat == 3 else "RGBA"
        area = slice(stream.offset, stream.offset + stream.size)
        if _raw_pixels(source, mode) != binary[area]:
            raise ValueError("Unrecognized raw pixel layout")
        _, protected = shared_blocks(texture, protected_edits, sprites, atlas_entries)
        encoded = _raw_pixels(Image.composite(source, edited, protected), mode)
        if len(encoded) != stream.size or encoded == binary[area]:
            raise ValueError("No safe raw texture edits")
        output = bytearray(binary)
        output[area] = encoded
        _replace_stream(bundle, name, output)
        return
    pack = etcpak.compress_bc1 if block_bytes == 8 else etcpak.compress_bc3
    encoded = pack(edited.transpose(Image.Transpose.FLIP_TOP_BOTTOM).tobytes(), w, h)
    if len(encoded) != stream.size:
        raise ValueError("Texture stream size mismatch")
    output = bytearray(binary)
    block_mask, pixel_mask = shared_blocks(texture, protected_edits, sprites, atlas_entries)
    protected_blocks = block_mask.load()
    protected_pixels = pixel_mask.load()
    original_alpha = source.getchannel("A").load()
    edited_alpha = edited.getchannel("A").load()
    # Test all four channels, including RGB under transparent pixels. Saturating
    # before reducing guarantees even one changed texel marks its BC block.
    red, green, blue, alpha = difference.split()
    changed = ImageChops.lighter(ImageChops.lighter(red, green), ImageChops.lighter(blue, alpha))
    changed_blocks = changed.point([0] + [255] * 255).reduce(4).load()
    x0, y0, x1, y1 = dirty
    for y in range(y0 // 4 * 4, y1, 4):
        for x in range(x0 // 4 * 4, x1, 4):
            if changed_blocks[x // 4, y // 4]:
                offset = ((h - y - 4) // 4 * (w // 4) + x // 4) * block_bytes
                start = stream.offset + offset
                if protected_blocks[x // 4, y // 4]:
                    if block_bytes == 8:
                        continue
                    output[start:start + 16] = clear_shared_alpha(
                        binary[start:start + 16], x, y, original_alpha, edited_alpha, protected_pixels
                    )
                else:
                    output[start:start + block_bytes] = encoded[offset:offset + block_bytes]
    _replace_stream(bundle, name, output)


def build_standalone(env, name, candidates, font, skipped):
    objects = standalone_textures(env)
    originals = {}
    for key, (digest, rules) in candidates.items():
        if key not in objects:
            continue
        try:
            texture = objects[key].read()
            if max(texture.m_Width, texture.m_Height) > 2048:
                continue
            before = texture.image.convert("RGBA")
            if sha(before.tobytes()) != digest:
                continue
            if any(rule[0] != key or rule[2] != "ocr-label" for rule in rules):
                raise ValueError("Unsupported standalone texture recipe")
            after = _apply_labels(before, rules, font,
                                  lambda sprite, warning: skipped.append(f"{name}: {sprite}: {warning}"))
            if after is None:
                continue
            write_texture(env.file, texture, before, after, {}, {}, {})
            originals[key] = digest
        except RECOVERABLE as error:
            raise_on_memory_error(error)
            skipped.append(f"{name}: {key}: {error}")
    if not originals:
        return None
    result = env.file.save(packer="lz4")
    rebuilt = standalone_textures(UnityPy.Environment(result, path=env.path))
    for key, digest in originals.items():
        if sha(rebuilt[key].read().image.convert("RGBA").tobytes()) == digest:
            raise ValueError(f"Texture changes did not survive round trip: {key}")
    return result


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
        if not is_image_resource(name) or Path(name).name != name:
            raise ValueError(f"Invalid atlas name: {name}")
        original = (original_root / name).read_bytes()
        bundle, sprites, entries = read_atlas(original)
        actual_lock[name] = {}
        edits = sprite_edits(sprites, entries, prefix, rules)
        for texture, changes in edits.values():
            actual_lock[name].update(patch_texture(bundle, texture, changes, args.font, sprites, entries))
        if lock is not None and any(lock.get(name, {}).get(sprite) != value
                                    for sprite, value in actual_lock[name].items()):
            raise ValueError(f"Source sprite pixels changed, review needed: {name}")
        result = bundle.save(packer="lz4") if edits else original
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
        atomic_bytes(destination / name, result)
    (destination / "activity-atlases.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    if args.review:
        (destination / "reviewed-pixels.json").write_text(
            json.dumps(actual_lock, indent=2, sort_keys=True) + "\n", encoding="utf-8"
        )


def reusable_sprites(config, baseline):
    rules_by_atlas = {}
    reusable = defaultdict(dict)
    for atlas, (prefix, rules) in config.items():
        first = defaultdict(list)
        for rule in rules:
            name = prefix + rule[0]
            first[name].append([name, *rule[1:]])
        rules_by_atlas[atlas] = first
        for name, recipes in first.items():
            expected = baseline.get(atlas, {}).get(name)
            if expected:
                recipes_key = json.dumps(recipes, sort_keys=True, ensure_ascii=False)
                reusable[name].setdefault(expected, {})[recipes_key] = recipes
    return rules_by_atlas, reusable


def choose_sprite_rules(name, fingerprint, assigned, baseline, reusable):
    if name in assigned:
        return assigned[name] if baseline.get(name) == fingerprint else []
    equivalents = reusable.get(name, {}).get(fingerprint, {})
    return next(iter(equivalents.values())) if len(equivalents) == 1 else []


def build_atlas_result(original, env, approved, automatic, font, skipped, name):
    bundle, sprites, entries = read_atlas(original, env)
    edits = {}
    groups = defaultdict(list)
    for rule in approved:
        groups[rule[0]].append(rule)
    for sprite, rules in automatic.items():
        groups.setdefault(sprite, rules)

    def reject(sprite, error):
        skipped.append(f"{name}: {sprite}: {error}")

    for sprite, rules in groups.items():
        try:
            for texture_name, (texture, changes) in sprite_edits(sprites, entries, "", rules).items():
                key = (texture_name, texture.object_reader.path_id)
                edits.setdefault(key, (texture, {}))[1].update(changes)
        except RECOVERABLE as error:
            raise_on_memory_error(error)
            reject(sprite, error)
    originals = {}
    for texture, changes in edits.values():
        try:
            originals.update(patch_texture(bundle, texture, changes, font, sprites, entries, reject))
        except RECOVERABLE as error:
            raise_on_memory_error(error)
            reject(texture.m_Name, error)
    if not originals:
        return None
    result = bundle.save(packer="lz4")
    _, rebuilt_sprites, _ = read_atlas(result, UnityPy.Environment(result, path=env.path))
    survived = 0
    for sprite, before in originals.items():
        if sha(rebuilt_sprites[sprite].image.convert("RGBA").tobytes()) == before:
            reject(sprite, "No visible replacement survived compression")
        else:
            survived += 1
    return result if survived else None


def build_partition(names, original_root, destination, font, base_scenes, scene_terms,
                    rules_by_atlas, baseline, reusable, automatic):
    """Worker processes own disjoint bundles; only manifests cross process boundaries."""
    def repacked_rules(atlas, sprite_name, image, cache):
        # Compare against the actual verified original, never a name or a
        # thumbnail alone. Keep the reader local to this one atlas job.
        matches = {}
        for source, known in rules_by_atlas.items():
            if source == atlas or sprite_name not in known or not (original_root/source).is_file():
                continue
            if source not in cache:
                env = UnityPy.load((original_root/source).read_bytes())
                cache[source] = (sprite_objects(env), local_packing(env))
            objects, packing = cache[source]
            if sprite_name not in objects:
                continue
            candidate = objects[sprite_name].read()
            if not bind_local(candidate, packing):
                continue
            template = candidate.image.convert("RGBA")
            if (sha(template.tobytes()) == baseline.get(source, {}).get(sprite_name)
                    and same_visible_art(template, image)):
                rule = known[sprite_name]
                matches[json.dumps(rule, sort_keys=True)] = rule
        return next(iter(matches.values())) if len(matches) == 1 else []

    def build_scene(name):
        path = original_root / name
        if not path.is_file():
            return name, None, 0, {}, None
        try:
            original = path.read_bytes()
            base = base_scenes / name if base_scenes else None
            source = base.read_bytes() if base and base.is_file() else original
            # Windows, popups and sublayers share the same verified text
            # layout. Keep ambiguity and placeholder checks for all of them.
            result, translated, pending = patch_scene_text(source, scene_terms)
            if result is None:
                return name, None, translated, pending, None
            atomic_bytes(destination / name, result)
            return name, {"originalSha256": sha(original), "patchedSha256": sha(result)}, translated, pending, None
        except (OSError, ValueError, RuntimeError, AttributeError) as error:
            raise_on_memory_error(error)
            return name, None, 0, {}, str(error)

    def build_image(name, auto_recipes):
        skipped = []
        try:
            original = (original_root / name).read_bytes()
            env = UnityPy.Environment(original, path=str(original_root))

            matched = {key: obj for key, obj in sprite_objects(env).items()
                       if key in reusable or key in auto_recipes}
            if not matched:
                if any(key.startswith("Texture2D@") for key in auto_recipes):
                    result = build_standalone(env, name, auto_recipes, font, skipped)
                    if result is not None:
                        atomic_bytes(destination / name, result)
                        return {"originalSha256": sha(original), "patchedSha256": sha(result)}, skipped
                return None, skipped
            approved = []
            verified_auto = {}
            assigned = rules_by_atlas.get(name, {})
            packing = None
            templates = {}
            for sprite_name in dict.fromkeys((*assigned, *matched)):
                obj = matched.get(sprite_name)
                if obj is None:
                    continue
                try:
                    sprite = obj.read()
                    if sprite.m_SpriteAtlas.m_FileID:
                        if packing is None:
                            packing = local_packing(env)
                        if not bind_local(sprite, packing):
                            continue
                    image = sprite.image.convert("RGBA")
                    fingerprint = sha(image.tobytes())
                    rules = choose_sprite_rules(sprite_name, fingerprint, assigned, baseline.get(name, {}), reusable)
                    if not rules and sprite_name in reusable and sprite_name not in assigned:
                        try:
                            rules = repacked_rules(name, sprite_name, image, templates)
                        except (OSError, RuntimeError, ValueError, KeyError, AttributeError, NotImplementedError) as error:
                            raise_on_memory_error(error)
                    approved.extend(rule for rule in rules if rule[2] != "preserve")
                    candidate = auto_recipes.get(sprite_name)
                    if not rules and candidate and candidate[0] == fingerprint:
                        verified_auto[sprite_name] = candidate[1]
                    elif not rules and sprite_name in assigned:
                        skipped.append(f"{name}: {sprite_name}")
                except (ValueError, RuntimeError, OSError, AttributeError) as error:
                    raise_on_memory_error(error)
                    skipped.append(f"{name}: {sprite_name}: {error}")
            if not approved and not verified_auto:
                return None, skipped
            try:
                result = build_atlas_result(original, env, approved, verified_auto, font, skipped, name)
            except (ValueError, RuntimeError, OSError, KeyError, AttributeError, NotImplementedError) as error:
                raise_on_memory_error(error)
                if not verified_auto:
                    raise
                skipped.append(f"{name}: OCR changes rejected: {error}")
                result = build_atlas_result(original, UnityPy.Environment(original, path=str(original_root)), approved, {}, font,
                                            skipped, name) if approved else None
            if result is None:
                return None, skipped
        except MemoryError:
            raise
        except Exception as error:
            raise_on_memory_error(error)
            skipped.append(f"{name}: {error}")
            return None, skipped
        atomic_bytes(destination / name, result)
        return {"originalSha256": sha(original), "patchedSha256": sha(result)}, skipped

    scenes = []
    images = {}
    for name in names:
        if is_ui_scene(name):
            scenes.append(build_scene(name))
        else:
            images[name] = build_image(name, automatic.get(name, {}))
    return scenes, images


def build_for_desktop(args):
    config = json.loads(args.rules.read_text(encoding="utf-8"))
    baseline = json.loads(args.baseline.read_text(encoding="utf-8"))
    if args.extra_rules and args.extra_baseline:
        config.update(json.loads(args.extra_rules.read_text(encoding="utf-8-sig")))
        baseline.update(json.loads(args.extra_baseline.read_text(encoding="utf-8-sig")))
    if any(rule[2] == "image" for _, rules in config.values() for rule in rules):
        raise ValueError("PNG replacement files are only supported in reviewed, offline atlas builds")
    game = args.game.resolve()
    original_root = game / "DNFM_Data/StreamingAssets/bundles"
    destination = args.output.resolve()
    if destination.is_relative_to(game):
        raise ValueError("Output directory must be outside the game directory")
    if not args.font.is_file():
        raise FileNotFoundError(args.font)
    destination.mkdir(exist_ok=bool(args.resume_key))
    manifest = {}
    skipped = []
    rules_by_atlas, reusable = reusable_sprites(config, baseline)
    sources = args.input_list
    if sources:
        names = sorted(set(json.loads(sources.read_text(encoding="utf-8-sig"))))
    else:
        names = sorted({*config, *(path.name for path in original_root.glob("*.npk")
                                  if is_search_image(path.name) or is_ui_scene(path.name))})
    for name in names:
        if Path(name).name != name or not (is_image_resource(name) or is_ui_scene(name)):
            raise ValueError(f"Invalid atlas name: {name}")
    try:
        extra_terms = translations(read_json(args.user_terms)) if args.user_terms else {}
    except (OSError, ValueError) as error:
        skipped.append(f"localization-terms.json: {error}")
        extra_terms = {}
    scene_names = {name for name in names if is_ui_scene(name)}
    # Deliver the menus and known event pages before the long OCR backlog.
    names.sort(key=lambda n: (n not in scene_names, n not in config, n))
    memory = args.translation_memory
    if args.memory_sha256:
        memory = args.event_text.parent.parent / "text" / "image-terms.sqlite"
        verify_index(memory, args.memory_sha256)
    if memory and Path(memory).suffix == ".sqlite":
        scene_terms = Lookup(memory, "scene")
        scene_terms.update(extra_terms)
        scene_terms.labels = Lookup(memory, "image")
        scene_terms.labels.update(extra_terms)
    else:
        scene_terms = scene_translations(args.event_text, args.ocr_glossary, memory, extra_terms) if scene_names else {}
    workers = 1 if args.serial else render_workers()
    reviewed = json.loads(args.reviewed_sprites.read_text(encoding="utf-8"))

    def assigned(name, sprite, fingerprint):
        known = reviewed.get(name, {}).get(sprite)
        return bool(known and known[0] == fingerprint or
                    choose_sprite_rules(sprite, fingerprint, rules_by_atlas.get(name, {}),
                                        baseline.get(name, {}), reusable))

    # Resolve OCR first. Each output then has a single writer, and one atomic
    # checkpoint covers both verified recipes and any OCR additions.
    automatic, ocr = {}, {}
    if args.ocr_cache:
        translator = OfflineTranslator(args.translation_model)
        try:
            if args.title_sources:
                translator.titles = {title.replace(r"\n", " ") for title in read_json(args.title_sources)
                                     if isinstance(title, str) and len(title) <= 80}
            snapshot = read_json(args.snapshot) if args.snapshot.is_file() and not extra_terms else None
            automatic, ocr = scan_new_images(original_root, [name for name in names if name not in scene_names],
                                              rules_by_atlas, assigned, args.font, args.ocr_cache,
                                              args.ocr_glossary, memory, extra_terms, rendering=lambda: True,
                                              serial=workers == 1, finish=args.finish_ocr,
                                              translator=translator, snapshot=snapshot,
                                              progress_path=destination / "recognition-count.txt",
                                              approved=reviewed_art(snapshot, rules_by_atlas, baseline, reviewed),
                                              defer=bool(args.serial and not args.finish_ocr and args.resume_key and
                                                         (destination / "render-progress.jsonl").exists()))
        except (OSError, ValueError, RuntimeError, MemoryError) as error:
            ocr = {"failure": str(error) or type(error).__name__, "pending": 1}
        finally:
            translator.close()

    # Keep reviewed translations available on the first run, even on PCs
    # without a Korean OCR language pack. Pixel verification in build_image
    # still applies, and a fresh scan of changed pixels takes precedence.
    for name, sprites in reviewed.items():
        if name in names:
            for sprite, recipe in sprites.items():
                automatic.setdefault(name, {}).setdefault(sprite, recipe)

    scene_status = {"translated": 0, "reviewItems": {}}
    render = partial(build_partition, original_root=original_root, destination=destination, font=args.font,
                     base_scenes=args.base_scenes, scene_terms=scene_terms,
                     rules_by_atlas=rules_by_atlas, baseline=baseline, reusable=reusable, automatic=automatic)
    # Account for memory committed by OCR since the initial estimate.
    scene_results, image_results, stats = run_batches(
        names, render, original_root, destination, args.resume_key, min(workers, render_workers()), automatic)

    for name, entry, translated, pending, error in sorted(scene_results, key=lambda item: item[0]):
        scene_status["translated"] += translated
        if pending:
            scene_status["reviewItems"][name] = pending
        if entry:
            manifest[name] = entry
        if error:
            skipped.append(f"{name}: {error}")
    for name, (entry, warnings) in sorted(image_results.items()):
        skipped.extend(warnings)
        if entry:
            manifest[name] = entry

    document = {"patches": manifest, "skipped": skipped, "ocr": ocr, "sceneText": scene_status}
    document["batches"] = stats
    atomic_bytes(destination / "activity-atlases.json", json.dumps(document, indent=2, ensure_ascii=False).encode("utf-8"))


if __name__ == "__main__":
    multiprocessing.freeze_support()
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    parser.add_argument("output", type=Path)
    config_dir = Path(getattr(sys, "_MEIPASS", Path(__file__).parent)) / "config/atlas"
    parser.add_argument("--rules", type=Path, default=config_dir / "activity-atlas-labels.json")
    parser.add_argument("--baseline", type=Path, default=config_dir / "activity-atlas-pixels.json")
    parser.add_argument("--reviewed-sprites", type=Path, default=config_dir / "reviewed-sprites.json")
    parser.add_argument("--font", type=Path, default=Path("C:/Windows/Fonts/msyhbd.ttc"))
    parser.add_argument("--review", action="store_true", help="Write previews and proposed pixel hashes for review")
    parser.add_argument("--desktop", action="store_true", help="Build only matching sprites for the desktop assistant")
    parser.add_argument("--extra-rules", type=Path, help="Replace selected desktop atlas rules")
    parser.add_argument("--extra-baseline", type=Path, help="Pixel fingerprints for the replacement rules")
    parser.add_argument("--input-list", type=Path, help="JSON list of local bundles selected by the desktop assistant")
    parser.add_argument("--ocr-cache", type=Path, help="Enable local OCR and cache scanned atlases")
    parser.add_argument("--translation-model", type=Path, help="Optional pinned offline translation model directory")
    parser.add_argument("--title-sources", type=Path, help="New Korean captions discovered in the current script")
    parser.add_argument("--snapshot", type=Path, default=config_dir / "image-snapshot.json",
                        help="Precomputed label proposals for identical bundles")
    parser.add_argument("--ocr-glossary", type=Path, default=config_dir.parent / "text/image-ui-glossary.json")
    parser.add_argument("--translation-memory", type=Path, help="Optional existing Korean to Chinese translations")
    parser.add_argument("--event-text", type=Path, default=config_dir.parent / "scene/event-window-text.json")
    parser.add_argument("--base-scenes", type=Path, help="Compatible bundled scene patches to extend")
    parser.add_argument("--user-terms", type=Path, help="Optional local Korean-to-Chinese terminology")
    parser.add_argument("--memory-sha256", help="Verify the published, disk-backed dictionary")
    parser.add_argument("--resume-key", help="Versioned input key for verified render checkpoints")
    parser.add_argument("--serial", action="store_true", help="Process batches without child rendering processes")
    parser.add_argument("--finish-ocr", action="store_true", help="Continue unscanned OCR batches while the game is idle")
    args = parser.parse_args()
    if args.desktop:
        build_for_desktop(args)
    else:
        build(args)
