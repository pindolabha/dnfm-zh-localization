"""Deterministic retouching and layered lettering for authored sprite rules."""
from PIL import Image, ImageChops, ImageColor, ImageDraw, ImageFilter, ImageFont


def retouch(image, box, colors, tolerance, grow):
    """Erase keyed glyphs with interpolation from nearby unmasked source pixels."""
    crop = image.crop(box)
    keys = [(ImageColor.getrgb(key[0]), key[1]) if isinstance(key, list)
            else (ImageColor.getrgb(key), tolerance) for key in colors]
    src = crop.load()
    mask = Image.new("L", crop.size)
    ink = mask.load()
    for y in range(crop.height):
        for x in range(crop.width):
            color = src[x, y]
            if color[3] and any(sum(abs(a - b) for a, b in zip(color, key)) <= limit for key, limit in keys):
                ink[x, y] = 255
    if not mask.getbbox():
        raise ValueError(f"No original glyphs found by the color mask in {box}")
    if grow:
        mask = mask.filter(ImageFilter.MaxFilter(grow * 2 + 1))
    ink = mask.load()
    result = crop.copy()
    dst = result.load()
    # Look one pixel beyond the text crop whenever a glyph touches its edge.
    # The crop stays the only write region.
    original = image.load()
    for y in range(crop.height):
        for x in range(crop.width):
            if not ink[x, y]:
                continue
            donors = []
            for dx, dy in ((-1, 0), (1, 0), (0, -1), (0, 1)):
                ix, iy = x + dx, y + dy
                distance = 1
                while 0 <= ix < crop.width and 0 <= iy < crop.height and ink[ix, iy]:
                    ix, iy = ix + dx, iy + dy
                    distance += 1
                px, py = box[0] + ix, box[1] + iy
                if 0 <= px < image.width and 0 <= py < image.height:
                    donors.append((original[px, py], 1 / (distance * distance)))
            if donors:
                total = sum(weight for _, weight in donors)
                dst[x, y] = tuple(round(sum(color[i] * w for color, w in donors) / total) for i in range(4))
    image.paste(result, box)


def lettering(original, recipe, font_path):
    """Render a Chinese title or its matching FX, preserving approved decoration crops."""
    plate = recipe.get("plate")
    retouches = recipe.get("retouches", [])
    result = original.copy() if plate or retouches else Image.new("RGBA", original.size)
    for area in retouches:
        retouch(result, tuple(area["box"]), area["colors"], area["tolerance"], area.get("grow", 1))
    if plate:
        left, top, right, bottom = plate["box"]
        bounds = (left, top, right - 1, bottom - 1)
        draw = ImageDraw.Draw(result)
        draw.rounded_rectangle(bounds, radius=plate.get("radius", 0),
                               fill=plate["fill"], outline=plate["outline"], width=2)
    for box in recipe.get("keep", []):
        result.paste(original.crop(box), box[:2])
    for shape in recipe.get("keep_polygons", []):
        mask = Image.new("L", original.size)
        ImageDraw.Draw(mask).polygon([tuple(point) for point in shape], fill=255)
        result.paste(original, (0, 0), mask)
    for box in recipe.get("keep_teal_ink", []):
        crop = original.crop(box)
        mask = Image.new("L", crop.size)
        mask.putdata([255 if a > 40 and g > 95 and g > r + 12 and b > r - 5 else 0
                      for r, g, b, a in crop.get_flattened_data()])
        result.paste(crop, box[:2], mask)
    for section in recipe["sections"]:
        text, box, palette = section["text"], section["box"], section["colors"]
        x0, y0, x1, y1 = box
        w, h = x1 - x0, y1 - y0
        font = ImageFont.truetype(font_path, 220)
        left, top, right, bottom = font.getbbox(text, stroke_width=3)
        mask = Image.new("L", (right - left, bottom - top))
        ImageDraw.Draw(mask).text((-left, -top), text, font=font, fill=255, stroke_width=3, stroke_fill=255)
        mask = mask.crop(mask.getbbox())
        if section.get("fit"):
            # Preserve the glyph proportions for longer names and compact tabs.
            mask.thumbnail((w - 10, h - 13), Image.Resampling.LANCZOS)
        else:
            mask = mask.resize((w - 10, h - 13), Image.Resampling.LANCZOS)
        glyph = Image.new("L", (w, h))
        glyph.paste(mask, ((w - mask.width) // 2, (h - mask.height) // 2 - 2) if section.get("fit") else (5, 4))

        def layer(color, alpha, shift=(0, 0)):
            rgba = Image.new("RGBA", (w, h), color)
            rgba.putalpha(alpha)
            result.alpha_composite(rgba, (x0 + shift[0], y0 + shift[1]))

        if section.get("solid"):
            layer(section["solid"], glyph)
            continue
        edge = glyph.filter(ImageFilter.MaxFilter(5))
        if recipe.get("glow_only"):
            fade = edge.filter(ImageFilter.GaussianBlur(4)).point(lambda a: a * 2 // 5)
            layer(palette[0], fade)
            continue
        layer(palette[0], glyph.filter(ImageFilter.GaussianBlur(4)).point(lambda a: a // 2))
        layer(palette[1], edge, (2, 3))
        layer(palette[2], edge)
        top_color, bottom_color = [ImageColor.getrgb(color) for color in palette[3:]]
        gradient = Image.new("RGBA", (w, h))
        draw = ImageDraw.Draw(gradient)
        for y in range(h):
            mix = y / max(1, h - 1)
            shade = tuple(round(a + (b - a) * mix) for a, b in zip(top_color, bottom_color))
            draw.line((0, y, w - 1, y), fill=shade)
        gradient.putalpha(glyph)
        result.alpha_composite(gradient, (x0, y0))
        # A short top edge highlight adds the bevel without a flat title plate.
        lower = ImageChops.offset(glyph, 0, 1)
        shine = ImageChops.subtract(glyph, lower).point(lambda a: a * 3 // 4)
        layer("#ffffff", shine)

    return result
