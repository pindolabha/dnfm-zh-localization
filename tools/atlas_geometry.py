"""Shared geometry helpers for atlas text replacement."""

from collections import Counter, defaultdict
import re

from PIL import Image


class LocalAtlas:
    """Use a parsed Unity atlas while keeping the serialized pointer intact."""
    m_FileID = 0

    def __init__(self, atlas):
        self.atlas = atlas

    def deref_parse_as_object(self):
        return self.atlas


def local_packing(env):
    """A shared Sprite can be packed in several bundles under the same render key.

    Resolve only unambiguous, locally backed layouts. Never follow a foreign
    pointer or route a write to an unrelated texture with the same name.
    """
    result = {}
    for obj in env.objects:
        if obj.type.name != "SpriteAtlas":
            continue
        holder = LocalAtlas(obj.read())
        for key, layout in holder.atlas.m_RenderDataMap:
            if not layout.texture or layout.texture.m_FileID:
                continue
            result[key] = None if key in result else (holder, layout)
    return {key: item for key, item in result.items() if item}


def bind_local(sprite, packing):
    if sprite.m_SpriteAtlas.m_FileID:
        match = packing.get(sprite.m_RenderDataKey)
        if not match:
            return False
        sprite.m_SpriteAtlas = match[0]
    return True


def same_visible_art(left, right):
    """Ignore invisible RGB garbage and small BC block quantization differences.

    A single changed digit must veto a match, even on a large background.
    """
    import numpy as np
    if left.size != right.size:
        return False

    def premultiplied(image):
        raw = np.array(image, dtype=np.float32)
        raw[:, :, :3] *= raw[:, :, 3:] / 255
        return raw

    delta = np.abs(premultiplied(left)-premultiplied(right))
    if not delta.any():
        return True
    if delta.mean() > 4 or delta.max() > 94 or (delta.max(axis=2) > 40).mean() > .008:
        return False
    # Check local contrast in addition to the global average.
    worst = delta.max(axis=2)
    for offset in (0, 4):
        values = np.pad(worst, ((offset, (-left.height-offset) % 8),
                                (offset, (-left.width-offset) % 8)))
        if values.reshape(values.shape[0]//8, 8, -1, 8).mean(axis=(1, 3)).max() > 24:
            return False
    return True


def sprite_objects(environment):
    """Keep unrelated same-name sprites visible to the neighboring-sprite checks."""
    objects = [(obj.peek_name(), obj) for obj in environment.objects if obj.type.name == "Sprite"]
    counts = Counter(name for name, _ in objects)
    indexed = {}
    for name, obj in objects:
        key = name if counts[name] == 1 else f"{name}@{obj.path_id}"
        if key in indexed:
            raise ValueError(f"Ambiguous sprite: {key}")
        indexed[key] = obj
    return indexed


def sprite_texture(sprite, entries):
    layout = entries.get(sprite.m_RenderDataKey, sprite.m_RD)
    if layout.settingsRaw not in (0, 3, 64, 65, 67, 69) or layout.alphaTexture or not layout.texture or layout.texture.m_FileID:
        return None
    texture = layout.texture.read()
    return (layout, texture) if supported_texture(texture) else None


def supported_texture(texture):
    if texture.m_TextureFormat not in (3, 4, 10, 12) or texture.m_MipCount != 1:
        return False
    stream = texture.m_StreamData
    width, height = texture.m_Width, texture.m_Height
    if not stream or not stream.path or stream.offset < 0 or width <= 0 or height <= 0:
        return False
    if texture.m_TextureFormat in (3, 4):  # RGB24, RGBA32, including odd dimensions.
        return stream.size == width * height * texture.m_TextureFormat
    block_size = 8 if texture.m_TextureFormat == 10 else 16
    return not (width % 4 or height % 4) and stream.size == width // 4 * (height // 4) * block_size


def standalone_textures(environment):
    """Return independent texture images, never atlas pages or frame sequences."""
    objects = list(environment.objects)
    if any(obj.type.name not in ("AssetBundle", "Texture2D") for obj in objects):
        return {}
    frames = defaultdict(list)
    textures = {}
    streams = defaultdict(list)
    for obj in objects:
        if obj.type.name != "Texture2D":
            continue
        texture = obj.read()
        key = f"Texture2D@{obj.path_id}"
        if key in textures:
            return {}  # Duplicate IDs across several serialized files.
        stream = texture.m_StreamData
        if stream.path:
            streams[stream.path.rsplit("/", 1)[-1]].append((stream.offset, stream.offset+stream.size, key))
        if supported_texture(texture):
            textures[key] = obj
            if match := re.fullmatch(r"(.*?)([0-9]{4,})", texture.m_Name):
                frames[match[1], texture.m_Width, texture.m_Height].append((int(match[2]), key))
    for sequence in frames.values():
        # A run of frames must be translated as a single animation, never
        # as independent text boxes which might flicker between frames.
        numbers = sorted(n for n, _ in sequence)
        if len(sequence) >= 8 and numbers[-1] - numbers[0] + 1 == len(sequence):
            for _, key in sequence:
                textures.pop(key, None)
    for ranges in streams.values():
        end = 0
        for left, right, _ in sorted(ranges):
            if left < end:
                return {}  # Do not rewrite shared storage.
            end = right
    return textures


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
