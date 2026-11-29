"""Shared geometry helpers for atlas text replacement."""

from PIL import Image


def glyph_bbox(image, tolerance=120):
    """Bounding box of pixels that differ from the area border colour."""
    width, height = image.size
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
    return (left, top, right, bottom)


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
