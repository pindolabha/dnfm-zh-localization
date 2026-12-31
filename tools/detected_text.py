"""Fit translated UI lines into the original alpha mask or surrounding artwork."""
from functools import lru_cache
import re
from PIL import Image, ImageColor, ImageDraw, ImageFont


@lru_cache(maxsize=64)
def _font(path, size):
    return ImageFont.truetype(path, size)


def _number_layout(text, font_path, tw, max_h, scale, stroke):
    """Budget by actual glyph advances on small mixed CJK/digit badges."""
    if not (re.fullmatch(r"[0-9一-鿿]{2,20}", text) and re.search("[0-9]", text)):
        return None
    han = set(re.findall("[一-鿿]", text))
    if not han or max_h < 8 * scale:
        return None
    # Allow narrow digits to give their spare width to the Chinese glyphs.
    # Keep the original box and the full string, including ordinal prefixes.
    font = _font(str(font_path), round(max_h * 1.15))
    l, t, r, b = font.getbbox(text, stroke_width=stroke)
    w, h = r-l, b-t
    if min(w, h) <= 0:
        return None
    fit = min(1., max_h/h, tw*scale*1.30/w)
    dw = min(tw, round(w*fit/scale))
    dh = round(h*fit/scale)
    if dh < 8 or round(min(font.getlength(c) for c in han)*dw/w) < 6:
        return None
    return font, l, t, w, h, (dw, dh)


def _ink_color(region, transparent):
    import numpy as np
    values = region[region[:, :, 3] >= 160, :3].astype("float32")
    if len(values) < 12:
        return None
    border = np.concatenate([region[0], region[-1], region[:, 0], region[:, -1]])
    solid = border[border[:, 3] >= 160, :3]
    if transparent or not len(solid):
        # Ignore semi-transparent antialiasing. Prefer the main glyph face.
        # A white/yellow face surrounded by a dark outline often has
        # roughly equal pixel counts. Avoid averaging the two inks.
        lum = values.mean(axis=1)
        if np.percentile(lum, 83)-np.percentile(lum, 17) > 85:
            values = values[lum >= np.percentile(lum, 70)]
        color = np.median(values, axis=0)
        return tuple(map(int, color))
    base = np.median(solid, axis=0)
    delta = np.linalg.norm(values-base, axis=1)
    if np.percentile(delta, 95) < 29:
        return None
    return tuple(map(int, np.median(values[delta >= np.percentile(delta, 83)], axis=0)))


def _main_color(samples):
    import numpy as np
    # Use the dominant cluster, not an average of the ink and background.
    buckets = (samples.astype(np.int32)//24) @ np.array([121, 11, 1])
    return np.median(samples[buckets == np.bincount(buckets).argmax()], axis=0)


def _plain_background(region, rails):
    """Check both sides before borrowing pixels from above or below a row."""
    import numpy as np
    if np.min(rails[:, :, 3]) < 245 or np.min(region[:, :, 3]) < 240:
        return False
    base = np.median(rails[:, :, :3].reshape(-1, 3), axis=0)
    return (np.mean(np.max(np.abs(rails[:, :, :3]-base), axis=2) < 14) >= .94
            and np.mean(np.max(np.abs(region[:, :, :3]-base), axis=2) < 20) >= .51)


def _translucent_panel(region):
    """Reconstruct ink over a translucent panel without punching holes in it.

    Only use donors from the line itself. A neighbouring icon or another row
    can be much brighter than the panel and must never bleed into the fill.
    """
    import cv2
    import numpy as np

    alpha = region[:, :, 3]
    if min(alpha.shape) < 10 or np.mean(alpha < 32) > .12:
        return None
    sides = (alpha[0], alpha[-1], alpha[:, 0], alpha[:, -1])
    edge = np.concatenate(sides)
    donors = edge[(edge >= 32) & (edge <= 175)]
    if len(donors) < len(edge) * .52 or sum(np.mean(s < 176) > .50 for s in sides) < 2:
        return None
    low, high = np.percentile(donors, [10, 90])
    if high - low > 82 or np.mean(alpha > high + 45) < .11:
        return None
    # Donor pixels must agree in both opacity and colour. Strong chromatic
    # variation suggests overlapping artwork, not a uniform translucent UI.
    panel = (alpha >= low-10) & (alpha <= high+10)
    # Some backing strips fade out around an opaque middle. Do not
    # reconstruct that middle from the low-alpha outside border alone.
    faded = np.mean(alpha < 32) > .015 or panel.mean() < .19
    if faded:
        h, w = alpha.shape
        if (np.mean(edge < 176) < .85 or panel.mean() < .12 or
                np.mean(alpha[h//6:-h//6, w//10:-w//10] < 32) > .01):
            return None
        background = np.median(region[panel, :3], axis=0)
        similar = np.max(np.abs(region[:, :, :3]-background), axis=2) <= 32
        panel |= similar | (alpha < 32)
        if panel.mean() < .28 or np.mean(~panel) < .1:
            return None
    if panel.mean() < .19:
        return None
    # Colour differences on translucent (BC3) pixels are only visible in
    # proportion to their alpha. Compare them after compositing on mid-grey.
    sample = panel & (alpha >= 32)
    colors = (region[sample, :3].astype(np.float32) - 128) * (alpha[sample, None] / 255.)
    base = np.median(colors, axis=0)
    if np.percentile(np.max(np.abs(colors-base), axis=1), 85) > 43:
        return None
    mask = np.uint8(~panel) * 255
    rgb = cv2.inpaint(region[:, :, :3], mask, 3, cv2.INPAINT_NS)
    opacity = cv2.inpaint(alpha, mask, 3, cv2.INPAINT_NS)
    return Image.fromarray(np.dstack((rgb, opacity)))


def _outlined_text(region):
    """Find bright faces with a dark outline on small illustrated labels."""
    import cv2
    import numpy as np
    h, w = region.shape[:2]
    if not (14 <= h <= 48 and w >= 2*h and np.mean(region[:, :, 3] >= 220) >= .97):
        return None
    core = (np.min(region[:, :, :3], axis=2) >= 188).astype(np.uint8)
    if not .055 <= core.mean() <= .36:
        return None
    dark = np.max(region[:, :, :3], axis=2) <= 78
    band = cv2.dilate(core, np.ones((5,5), np.uint8)) > core
    if not np.any(band) or np.mean(dark[band]) < .36:
        return None
    # Keep the edges of the illustration. Letters must occupy most of
    # the row with a common dark backing, not just a bright corner.
    y, x = np.nonzero(core)
    if np.ptp(x) < w*.60 or np.mean(core.max(axis=0)) < .53:
        return None
    radius = min(4, max(2, round(h*.11)))
    mask = cv2.dilate(core, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2*radius+1,)*2))
    return mask, max(0, int(y.min())-radius), min(h, int(y.max())+radius+1)


def _restore(image, box, mode, strokes=None):
    """Replace only pixels in the verified rectangle. The halo supplies donors."""
    import cv2
    import numpy as np
    x, y, r, b = box
    w, h = r-x, b-y
    if mode == "alpha":
        return Image.new("RGBA", (w, h))
    if mode == "translucent":
        return _translucent_panel(np.asarray(image.crop(box)))
    if mode.startswith("#"):
        return Image.new("RGBA", (w, h), mode)
    if mode == "rails" and x > 0 and r < image.width:
        rails = Image.new("RGBA", (2, h))
        for i, q in enumerate((x-1, r)):
            rails.paste(image.crop((q, y, q+1, b)), (i, 0))
        return rails.resize((w, h), Image.Resampling.BILINEAR)
    halo = max(4, min(18, h//3))
    left, top = max(0, x-halo), max(0, y-halo)
    part = np.array(image.crop((left, top, min(image.width, r+halo), min(image.height, b+halo))))
    mask = np.zeros(part.shape[:2], np.uint8)
    area = np.s_[y-top:b-top, x-left:r-left]
    mask[area] = 255 if strokes is None else strokes*255
    if not np.any(mask == 0):
        return None
    # Fill from the background above/below the line. A button typically
    # has a vertical gradient, so sample its left/right edges when available.
    if mode in ("sky", "surface") and b < image.height:
        # For large lettering on artwork, direct inpainting propagates
        # high-contrast objects from the sides into visible horizontal bands.
        # Interpolate blurred colour samples across the heading instead.
        from PIL import ImageFilter
        bottom = np.array(image.crop((x, b, r, min(image.height,b+7))).convert("RGB"))
        top = np.array(image.crop((x, max(0,y-6), r, max(1,y))).convert("RGB"))
        up, down = (np.median(a, axis=0) for a in (top, bottom))
        alpha = np.full((h,w), 255, dtype=np.uint8)
        if mode == "sky":
            surface = np.asarray(image.crop((0, y, image.width, b)))[:,:,3]
            sides = np.concatenate((surface[:, :x],surface[:, r:]), axis=1)
            if sides.size:
                alpha[:] = np.median(sides, axis=1).astype(np.uint8)[:,None]
            up = down*.62
        mix = np.linspace(0., 1., h).reshape((-1,1,1))
        layer = Image.fromarray(((1-mix)*up+mix*down).astype(np.uint8))
        layer = layer.filter(ImageFilter.GaussianBlur(max(3,h//12)))
        # Fade into the surrounding sky using donors outside the lettering.
        # Never blend in the erased glyphs from the source rectangle.
        rgb = np.array(layer, dtype=float)
        width = min(w//4, max(5, h//6))
        fade = np.linspace(.96, 0, width)[None,:,None]
        for edge, reverse in ((x-1, False), (r, True)):
            if not 0 <= edge < image.width:
                continue
            donor = np.asarray(image.crop((edge,y,edge+1,b)),dtype=float)
            weight = fade * (donor[:,:,3:] > 175)
            strip = rgb[:,::-1][:,:width] if reverse else rgb[:,:width]
            strip[:] = strip*(1-weight)+donor[:,:,:3]*weight
        layer = Image.fromarray(rgb.astype(np.uint8))
        layer.putalpha(Image.fromarray(alpha))
        return layer
    if mode == "ribbon":
        # On a tilted strip, transparent neighbours are not background
        # donors. Rebuild the colour underneath the text but keep the alpha.
        original = part[area].copy()
        samples = original[original[:,:,3] > 195,:3].astype(float)
        if len(samples) < 12:
            return None
        base = _main_color(samples)
        original[:,:,:3] = np.uint8(base)
        return Image.fromarray(original)
    rgb = cv2.inpaint(part[:, :, :3], mask, min(8, max(2, h//7)), cv2.INPAINT_NS)
    alpha = part[:, :, 3]
    if alpha.min() < 250 and alpha[area].min() < 250:
        alpha = cv2.inpaint(alpha, mask, 3, cv2.INPAINT_NS)
    return Image.fromarray(np.dstack((rgb[area], alpha[area])))


def _render_angled(image, proposal, font_path):
    """Render on a straight baseline, rotating back only the label patch."""
    angle = proposal["angle"]
    flat = image.rotate(angle, expand=True, resample=Image.Resampling.BICUBIC)
    x, y, r, b = proposal["flatBox"]
    if not (0 <= x < r <= flat.width and 0 <= y < b <= flat.height):
        return None
    inset = max(2, (b-y)//8)
    label = dict(box=[x,y,r,b], translation=proposal["translation"], erase="ribbon", stroke=0,
                 draw=[x+1,y+inset,r-1,b-inset])
    rendered = render_line(flat, label, font_path)
    if rendered is None:
        return None
    layer = Image.new("RGBA", flat.size)
    layer.paste(rendered.crop((x,y,r,b)), (x,y))
    layer = layer.rotate(-angle, resample=Image.Resampling.BICUBIC)
    left, top = (layer.width-image.width)//2, (layer.height-image.height)//2
    patch = layer.crop((left,top,left+image.width,top+image.height))
    result = Image.alpha_composite(image, patch)
    result.putalpha(image.getchannel("A"))
    return result


def render_line(image, proposal, font_path):
    import numpy as np
    if not font_path:
        return None
    if proposal.get("angle") in (45, -45):
        return _render_angled(image, proposal, font_path)
    x, y, r, b = box = tuple(proposal["box"])
    if not (0 <= x < r <= image.width and 0 <= y < b <= image.height):
        return None
    w, h = r-x, b-y
    if proposal.get("wrap"):
        text = proposal["translation"]
        if len(text) < 4 or proposal.get("erase") != "alpha":
            return None
        cuts = [i for i in range(2, len(text)-1)
                if text[i] not in "，。？！,.!?…、”）" and text[i-1] not in "“（"]
        if not cuts:
            return None
        split = min(cuts, key=lambda i: abs(i-len(text)/2) - (2 if text[i-1] in "，。？！,.!?" else 0))
        mid = y+h//2
        for row, box in ((text[:split], [x,y,r,mid]), (text[split:], [x,mid,r,b])):
            image = render_line(image, dict(proposal, wrap=False, box=box, translation=row), font_path)
            if image is None:
                return None
        return image
    region = np.array(image.crop(box))
    mode = proposal.get("erase")
    plain = False
    outlined = None
    if not mode:
        a = region[:, :, 3]
        edge = np.concatenate((a[0], a[-1], a[:, 0], a[:, -1]))
        isolated = np.mean(a < 65) > .13 and np.mean(edge < 96) > .40 and np.mean(a > 180) < .83
        mode = "alpha" if isolated else "inpaint"
        if np.mean(a < 96) > .09:
            # Mixed transparent artwork with no reliable backing.
            if (y < h*.16 and b < image.height*.48 and w > image.width*.38 and
                    np.mean(a[-1] > 195) > .81):
                mode = "sky"
            elif not isolated and np.mean(a > 170) < .70:
                mode = "translucent"
        if (mode == "inpaint" and h <= 68 and w > h*1.3 and np.mean(a > 180) >= .78
                and np.mean(edge < 114) >= .08 and np.mean(a[h//2] > 195) > .92):
            mode = "ribbon"
        if mode == "inpaint" and x > 0 and r < image.width:
            rails = np.array(image.crop((x-1, y, r+1, b)))[:, [0, -1], :]
            plain = _plain_background(region, rails)
            if plain:
                mode = "rails"
            elif not (h >= 58 and w >= 190 and image.height > h*2) and (
                    np.abs(rails[:, 0].astype(float)-rails[:, 1]).mean() < 22
                    and np.mean(rails[:, :, 3] >= 105) > .95):
                mode = "rails"
        if mode == "inpaint" and h >= 58 and w >= 190 and image.height > h*2:
            mode = "surface"
        if mode in ("inpaint", "rails") and not plain and "draw" not in proposal:
            outlined = _outlined_text(region)
            if outlined:
                mode = "outlined"
    ink = proposal.get("ink") or ((255,255,255) if outlined else _ink_color(region, mode in ("alpha", "translucent")))
    if not ink:
        return None
    if isinstance(ink, str):
        ink = ImageColor.getrgb(ink)
    panel = None
    if mode == "inpaint" and h < 55 and "erase" not in proposal:
        # Flat speech balloons and circular badges are often narrower
        # at the last row. Avoid pulling dark corners through the lettering.
        rgb = region[:,:, :3].astype(float)
        base = _main_color(rgb.reshape(-1,3))
        distance = np.linalg.norm(rgb-base, axis=2)
        if (np.mean(distance < 32) >= .51 and np.linalg.norm(np.array(ink)-base) > 65
                and np.mean(region[:,:,3] > 200) > .96):
            import cv2
            # Keep the curved edges. Only paint where a neighbourhood
            # actually belongs to the flat panel or its antialiased ink.
            core = cv2.blur((distance < 45).astype(np.float32), (7,7))
            panel = region.copy()
            panel[core >= .07,:3] = np.uint8(base)
    original = Image.fromarray(panel) if panel is not None else _restore(
        image, box, mode, outlined[0] if outlined else None)
    if original is None:
        return None
    # Draw at 3x for clean CJK strokes even at the smallest badge size.
    text = proposal["translation"]
    if not text or "\n" in text or len(text) > 100:
        return None
    tx, ty, tr, tb = proposal.get("draw", box)
    if outlined:
        ty, tb = y+outlined[1], y+outlined[2]
    if "draw" not in proposal and mode == "ribbon" and h >= 19:
        inset = max(2, h//7)
        ty, tb = y+inset, b-inset
    if panel is not None and w < h*2.15 and h >= 24 and "draw" not in proposal:
        inset = h//8
        tx, ty, tr, tb = x+inset,y+inset,r-inset,b-inset
    if not (0 <= tx < tr <= image.width and 0 <= ty < tb <= image.height):
        return None
    tw, th = tr-tx, tb-ty
    target = image.copy()
    target.paste(original, (x, y))
    for keep in proposal.get("keep", []):
        target.paste(image.crop(keep), keep[:2])
    if not plain and th >= 52 and tw >= 150 and len(text) <= 16 and tw/len(text) >= 22:
        from activity_titles import _palette
        from atlas_lettering import lettering
        palette = _palette(image.crop(box))
        art = lettering(Image.new("RGBA", (tw,th)), {"sections": [
            {"box": [0,0,tw,th], "text": text, "colors": palette, "fit": True}
        ]}, str(font_path))
        target.alpha_composite(art, (tx,ty))
        return target
    scale = 3
    bright = sum(ink) > 430
    if "stroke" in proposal:
        stroke = proposal["stroke"]
    elif outlined:
        stroke = min(2.2, max(1.25, th*.075))
    elif plain:
        stroke = 0
    elif mode in ("alpha", "translucent") or th >= 48:
        stroke = min(2.6, th*.038)
    else:
        stroke = .42 if bright else 0
    edge = proposal.get("edge", "#090609" if outlined else ("#45251b" if bright else "#fff2da"))
    sw = round(stroke*scale)
    margin = min(6, max(0, th//10)) if mode != "alpha" else min(2, th//15)
    max_w, max_h = scale*(tw-margin), scale*(th-margin*2)
    size = max(1, round(min(th*1.15, (tw*1.3)/len(text))*scale))
    font = _font(str(font_path), size)
    l, t, rr, bb = font.getbbox(text, stroke_width=sw)
    height, width = bb-t, rr-l
    if height <= 0 or width <= 0:
        return None
    fit = min(1., max_h/height, max_w*1.18/width)
    if fit*height/scale < 8 or max_w/scale/max(1, len(text)) < 6:
        layout = _number_layout(text, font_path, tw, max_h, scale, sw)
        if layout is None:
            return None
        font, l, t, width, height, dims = layout
    else:
        dims = min(tw, round(width*fit/scale)), min(th, round(height*fit/scale))
    layer = Image.new("RGBA", (width, height))
    ImageDraw.Draw(layer).text((-l, -t), text, fill=tuple(ink), font=font, stroke_width=sw, stroke_fill=edge)
    if min(dims) < 1:
        return None
    layer = layer.resize(dims, Image.Resampling.LANCZOS)
    target.alpha_composite(layer, (tx+(tw-layer.width)//2, ty+(th-layer.height)//2))
    return target
