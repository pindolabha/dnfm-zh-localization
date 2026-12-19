"""Shared geometry helpers for atlas text replacement."""

from PIL import Image


def sprite_texture(sprite, entries):
    layout = entries.get(sprite.m_RenderDataKey, sprite.m_RD)
    if layout.settingsRaw not in (3, 64, 67) or layout.alphaTexture or not layout.texture:
        return None
    texture = layout.texture.read()
    if texture.m_TextureFormat not in (10, 12) or texture.m_MipCount != 1:
        return None
    stream = texture.m_StreamData
    width, height = texture.m_Width, texture.m_Height
    block_size = 8 if texture.m_TextureFormat == 10 else 16
    if not stream.path or width % 4 or height % 4 or stream.size != width // 4 * (height // 4) * block_size:
        return None
    return layout, texture


def glyph_bbox(image, tolerance=120):
    """Bounding box of pixels that differ from the area border colour."""
    width, height = image.size
    if width < 3 or height < 3:
        return None
    ring = []
    for x in range(width):
        for y in (0, 1, height - 2, height - 1):
            pixel = image.getpixel((x, y))
            if pixel[3] > 128:
                ring.append(pixel[:3])
    for y in range(height):
        for x in (0, 1, width - 2, width - 1):
            pixel = image.getpixel((x, y))
            if pixel[3] > 128:
                ring.append(pixel[:3])
    if not ring:
        return None
    background = tuple(sorted(channel)[len(channel) // 2] for channel in zip(*ring))
    left = top = width
    right = bottom = 0
    for y in range(height):
        for x in range(width):
            pixel = image.getpixel((x, y))
            if pixel[3] <= 64:
                continue
            if abs(pixel[0] - background[0]) + abs(pixel[1] - background[1]) + abs(pixel[2] - background[2]) > tolerance:
                left = min(left, x)
                top = min(top, y)
                right = max(right, x)
                bottom = max(bottom, y)
    if right <= left or bottom <= top:
        return None
    return (left, top, right + 1, bottom + 1)


def clamped_area(area, glyph, padding=2, shrink=0.85):
    """Shrink a panel area to the original glyph box when it is much larger."""
    x0, y0, x1, y1 = area
    if not glyph:
        return area
    gx0, gy0, gx1, gy1 = glyph
    if (gx1 - gx0) <= (x1 - x0) * shrink or (gy1 - gy0) <= (y1 - y0) * shrink:
        return (max(x0, gx0 - padding), max(y0, gy0 - padding),
                min(x1, gx1 + padding), min(y1, gy1 + padding))
    return area



def edit_area(image, rule):
    _, _, style, area = rule[:4]
    if style == "image":
        if (not isinstance(area, list) or len(area) != 4 or any(type(value) is not int for value in area)
                or not (0 <= area[0] < area[2] <= image.width and 0 <= area[1] < area[3] <= image.height)):
            raise ValueError(f"Invalid pixel bounds for {rule[0]}: {area}")
        return tuple(area)
    if style == "clear" and area is None:
        original = image.getchannel("A").getbbox()
        if original is None:
            raise ValueError(f"Empty source glyph sprite: {rule[0]}")
        return original
    if area is None:
        area = [0, 0, 1000, 1000]
    if len(area) != 4 or not (0 <= area[0] < area[2] <= 1000 and 0 <= area[1] < area[3] <= 1000):
        raise ValueError(f"Invalid area for {rule[0]}: {area}")
    box = tuple(round(value * size / 1000) for value, size in zip(area, image.size * 2))
    x0, y0, x1, y1 = box
    if x0 == x1 or y0 == y1:
        raise ValueError(f"Area is smaller than one pixel: {rule[0]}")
    if style in {"panel", "banner"}:
        glyphs = glyph_bbox(image.crop(box))
        if glyphs:
            glyphs = (glyphs[0] + x0, glyphs[1] + y0, glyphs[2] + x0, glyphs[3] + y0)
        return clamped_area(box, glyphs)
    return box
