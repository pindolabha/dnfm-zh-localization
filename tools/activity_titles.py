"""Resolve decorated headings against text captions, independent of atlas IDs."""
import colorsys
from difflib import SequenceMatcher
from functools import lru_cache
import json
from pathlib import Path
import re

from atlas_lettering import lettering
from image_localization import HAN
from korean_lines import compact
from offline_translation import lookup_label
from ui_translation import compositional_label, translate_ui

KOREAN = re.compile("[가-힣]")


def title_key(text):
    return "".join(re.findall(r"[가-힣0-9]", text.replace(r"\n", " ")))


@lru_cache(maxsize=1)
def captions():
    path = Path(__file__).with_name("config") / "text/reviewed-ui.json"
    result = {}
    if path.is_file():
        for table in json.loads(path.read_text("utf-8")).values():
            for key, pair in table.items():
                if not key.lower().endswith("_title") or len(pair) != 2:
                    continue
                source, target = [item.replace(r"\n", "\n") for item in pair]
                if (re.search(r"[<>{}%\\]", source+target) or KOREAN.search(target) or
                        not HAN.search(target) or not 4 <= len(title_key(source)) <= 28):
                    continue
                if result.setdefault(source, target) != target:
                    result[source] = None
    return {k: v for k, v in result.items() if v}


def match_caption(texts, catalog):
    """Require a unique full-heading match. Never guess numbers or dates."""
    best = {}
    for text in texts:
        observed = title_key(text)
        if len(observed) < 4:
            continue
        for source, target in catalog.items():
            key = title_key(source)
            if abs(len(key)-len(observed)) > 2 or re.findall(r"\d+", observed) != re.findall(r"\d+", key):
                continue
            score = SequenceMatcher(None, key, observed, autojunk=False).ratio()
            if score < .81 or (len(key) < 6 and score < 1):
                continue
            normalized = target.replace("\n", "")
            if normalized not in best or score > best[normalized][0]:
                best[normalized] = score, source, target
    ranked = sorted(best.values(), reverse=True)
    if not ranked or (len(ranked) > 1 and ranked[0][0] < ranked[1][0]+.065):
        return None
    return ranked[0][1:]


def _reading_order(hits):
    result = []
    for text, conf, box in sorted(hits, key=lambda t: t[2][1]):
        if not KOREAN.search(text) or conf < .4:
            continue
        x, y, r, b = box
        for line in result:
            top, bottom = line[0][2][1], line[0][2][3]
            if min(bottom, b)-max(y, top) >= min(b-y, bottom-top)*.5:
                line.append((text, conf, box))
                break
        else:
            result.append([(text, conf, box)])
    return [sorted(line, key=lambda v: v[2][0]) for line in result]


def _readings(groups):
    # In some passes one end of the line is missed. Join observations only
    # when they occupy different parts of the same heading.
    pieces = []
    values = set()
    for hits in groups:
        lines = _reading_order(hits)
        if lines:
            values.add(" ".join(p[0] for line in lines for p in line))
        for text, score, box in hits:
            if not KOREAN.search(text) or score < .59:
                continue
            for i, (other, prior, old) in enumerate(pieces):
                x, y, r, b = box
                a, t, c, d = old
                if (min(r,c)-max(x,a) > .52*min(r-x,c-a)
                        and min(b,d)-max(y,t) > .5*min(b-y,d-t)):
                    if score+.024*len(title_key(text)) > prior+.024*len(title_key(other)):
                        pieces[i] = text, score, box
                    break
            else:
                pieces.append((text, score, box))
    values.add(" ".join(p[0] for line in _reading_order(pieces) for p in line))
    return sorted(values)


def _palette(image):
    """Derive the bevel and face colors from the saturated pixels of the art."""
    import numpy as np
    pixels = np.array(image.convert("RGBA"))
    rgb = pixels[:, :, :3].astype(float) / 255
    good = (pixels[:, :, 3] > 100) & (rgb.max(axis=2)-rgb.min(axis=2) > .19)
    if good.sum() < 12:
        hue = .085
    else:
        sample = rgb[good]
        sample = sample[::max(1, len(sample)//3000)]
        hues = [colorsys.rgb_to_hsv(*pixel)[0] for pixel in sample]
        hue = (np.histogram(hues, bins=24, range=(0., 1.))[0].argmax()+.5)/24
    def color(saturation, value):
        return "#%02x%02x%02x" % tuple(round(c*255) for c in colorsys.hsv_to_rgb(hue, saturation, value))
    return [color(.54, 1.), color(.67, .28), color(.83, .52), "#ffffff", color(.37, 1.)]


def _footer(image):
    """Keep a separate date ribbon underneath a transparent title."""
    import numpy as np
    a = np.asarray(image.getchannel("A"))
    rows = (a > 112).mean(axis=1)
    start = int(image.height*.79)
    for i in range(start, image.height-10):
        if rows[i-1] < .69 and rows[i:i+9].min() > .80:
            return i
    return image.height


def translate_caption(label, glossary, terms, translator):
    """A title from a new script supplies the spelling, not a trusted translation."""
    label = " ".join(label.replace(r"\n", " ").split())
    if pair := terms.get(compact(label)):
        return pair[1], False
    if glossary is None:
        return None, False
    known = lookup_label(label, glossary, terms) or compositional_label(label, glossary)
    if known:
        return known, False
    return translate_ui([label], translator, glossary, terms).get(label), True


def heading(image, hits, detector, reader, terms, translator=None, glossary=None):
    """On a standalone title sheet use all rows to disambiguate artistic text."""
    w, h = image.size
    if w < 184 or h < 60 or w/h < 1.12:
        return None
    if image.getchannel("A").histogram()[0] < w*h*.12:
        return None
    groups = [hits]
    catalog = captions()
    for scale in (.66, 1.84, .64):
        if scale*w > 1344:
            continue
        other = []
        for box in detector.regions(image, scale=scale)[:15]:
            if box[3]-box[1] >= 12:
                other.append((*reader.read_text(image.crop(box), "#444444"), box))
        groups.append(other)
    all_hits = [t for group in groups for t in group if KOREAN.search(t[0]) and t[1] >= .40]
    if not all_hits:
        return None
    tallest = max(b[3]-b[1] for _, _, b in all_hits)
    if tallest < h*.20:
        return None
    major, secondary = [], []
    for group in groups:
        major.append([t for t in group if t[2][3]-t[2][1] >= tallest*.47])
        secondary.append([t for t in group if t[2][3]-t[2][1] < tallest*.47])
    readings = _readings(major)
    # Fresh game builds carry the original spelling of new event names.
    # Compare both catalogs together so that independent near matches
    # cannot silently displace a better or already translated caption.
    candidates = dict(catalog)
    if translator and translator.titles:
        known = {title_key(source) for source in catalog}
        for source in sorted(translator.titles):
            key = title_key(source)
            if len(key) >= 4 and key not in known:
                candidates[source] = source
    primary = match_caption(readings, candidates)
    inferred = False
    if primary and primary[0] not in catalog:
        label = primary[0]
        result, inferred = translate_caption(label, glossary, terms, translator)
        primary = (label, result) if result else None
    if not primary:
        return None
    source, target = primary
    subtitle = None
    if any(t[1] > .8 and len(title_key(t[0])) >= 2 for line in secondary for t in line):
        for observation in sorted(_readings(secondary), key=len, reverse=True):
            if pair := terms.get(re.sub(r"[\s:·：]+", "", observation)):
                subtitle = pair[1]
                break
        if not subtitle:
            return None  # Don't erase a secondary caption just to replace the first line.
    bottom = _footer(image)
    if bottom == h:
        visible = image.getchannel("A").point(lambda a: 255 if a > 64 else 0).getbbox()
        if visible:
            bottom = min(h, visible[3]+2)
    art = image.crop((0, 0, w, bottom))
    labels = target.splitlines()
    if len(labels) > 3:
        return None
    if len(labels) == 1 and bottom > w*.55 and len(target) >= 6:
        labels = [target[:len(target)//2], target[len(target)//2:]]
    end = int(bottom*.73) if subtitle else bottom
    sections = []
    for idx, label in enumerate(labels):
        a, b = round(end*idx/len(labels)), round(end*(idx+1)/len(labels))
        if b-a < 27 or w/max(1,len(label)) < 12:
            return None
        sections.append(dict(text=label, box=[4, a, w-4, b], fit=True,
                             colors=_palette(art.crop((0, a, w, b)))))
    if subtitle:
        if bottom-end < 26:
            return None
        sections.append(dict(text=subtitle, box=[w//8, end, 7*w//8, bottom], fit=True, colors=_palette(art)))
    return dict(source=source, translation=target, box=[0,0,w,bottom], style="heading",
                engine="detector-model" if inferred else "detector-caption", sections=sections,
                keep=[[0,bottom,w,h]] if bottom < h and _footer(image) < h else [])


def paint_heading(image, proposal, font_path):
    return lettering(image, proposal, str(font_path))
