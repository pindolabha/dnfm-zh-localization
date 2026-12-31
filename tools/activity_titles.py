"""Resolve decorated headings against text captions, independent of atlas IDs."""
import colorsys
from difflib import SequenceMatcher
from functools import lru_cache
import json
from pathlib import Path
import re

from atlas_lettering import lettering
from image_localization import HAN, same_region
from korean_lines import compact, expanded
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


def translate_caption(label, glossary, terms, translator, *, title=False):
    """A title from a new script supplies the spelling, not a trusted translation."""
    label = " ".join(label.replace(r"\n", " ").split())
    if pair := terms.get(compact(label)):
        return pair[1], False
    if glossary is None:
        return None, False
    known = lookup_label(label, glossary, terms) or compositional_label(label, glossary)
    if known:
        return known, False
    if translator is None:
        return None, False
    # Confirmed titles can be noun phrases without a sentence ending. Keep
    # all translation checks, including the decoder's reverse score.
    plain = label.rstrip("~!?. ")
    noun = (title and re.fullmatch(r"[가-힣]{2,10}(?: [가-힣]{1,10}){1,4}", plain)
            and len(plain.split()[-1]) >= 2 and not plain.endswith(("의", "에서", "위한", "하는", "있는")))
    return translate_ui([label], translator, glossary, terms, modifiers=(label,) if noun else ()).get(label), True


def _isolated_title(image, groups, terms, glossary, translator):
    """Only a single, large, self-contained line may stand in for a missing caption."""
    reads = []
    for group in groups:
        lines = [hit for hit in group if hit[0] and hit[1] >= .8]
        if len(lines) > 1:
            return None
        reads.extend(lines)
    if len(reads) < 3:
        return None
    text, score, rect = max(reads, key=lambda hit: hit[1])
    if (score < .97 or not re.fullmatch("[가-힣 ]{4,24}", text)
            or any(compact(s) != compact(text) or not same_region(b, rect) for s, _, b in reads)
            or len({tuple(b) for _, p, b in reads if p >= .93}) < 2):
        return None
    x, y, r, b = rect
    w, h = image.size
    if (b-y < max(36, .5*h) or r-x < .62*w or abs(x+r-w) > .2*w
            or not .45 <= (r-x)/((b-y)*len(compact(text))) <= 1.5):
        return None
    box = expanded(rect, image.size, max(3, round((b-y)*.08)))
    alpha = image.getchannel("A").crop(box)
    iw, ih = alpha.size
    if not .12 <= sum(alpha.histogram()[128:])/(iw*ih) <= .72:
        return None
    for edge in ((0,0,iw,2), (0,ih-2,iw,ih), (0,0,2,ih), (iw-2,0,iw,ih)):
        if alpha.crop(edge).getextrema()[1] > 96:
            return None
    target, inferred = translate_caption(text, glossary, terms, translator, title=True)
    if target:
        return dict(source=text, translation=target, style="detected", box=list(box), erase="alpha",
                    engine="detector-model" if inferred else "detector-terms")


def _banner_reading(image, major):
    """Compare a joined line to independent word boxes above a subtitle."""
    w, h = image.size
    reads = []
    for group in major:
        words = sorted((hit for hit in group if hit[1] >= .90), key=lambda hit: hit[2][0])
        # Dropping a weak word creates a truncated line. Discard that
        # entire view instead of voting with the remaining fragment.
        if not words or len(words) != len(group):
            continue
        if len(words) > 4 or any(not re.fullmatch(r"[가-힣 ]+[~!?.]*", s) for s, _, _ in words):
            return None
        x, y, r, b = zip(*(box for _, _, box in words))
        if (min(b)-max(y) < h*.32 or max(b) > h*.82 or max(r)-min(x) < w*.60
                or abs(min(x)+max(r)-w) > w*.22
                or any(not -.04*w <= left-right <= .10*w for left, right in zip(x[1:], r))):
            return None
        reads.append((" ".join(s for s, _, _ in words), min(p for _, p, _ in words), len(words)))
    # A second zoom showing the same split is not independent evidence.
    if (not any(n == 1 for _, _, n in reads) or not any(n > 1 for _, _, n in reads)
            or len({title_key(s) for s, _, _ in reads}) != 1):
        return None
    text, score, _ = max(reads, key=lambda item: item[1])
    if score >= .97 and 4 <= len(title_key(text)) <= 20:
        return text


def _separate_caption(image, major, secondary, terms, glossary, translator):
    """Keep a lower panel intact and translate its text as a separate label."""
    import numpy as np
    titles = [b for group in major for text, score, b in group if score >= .4 and KOREAN.search(text)]
    small = [(text, score, b) for group in secondary for text, score, b in group
             if score > .8 and len(title_key(text)) >= 2]
    # OCR boxes may include some of the halo. Find the nearly transparent
    # gap between the two rows instead of assuming a fixed layout.
    end = max(b[3] for b in titles)
    start = min(b[1] for _, _, b in small)
    if start <= end:
        return None
    top = max(27, end - round(max(b[3]-b[1] for b in titles)*.14))
    if top >= start-1:
        return None
    alpha = np.asarray(image.getchannel("A"))[top:start-1]
    coverage = (alpha > 112).mean(axis=1)
    cut = top + int(coverage.argmin())
    if coverage.min() > .08:
        return None
    # Each independent crop gets one vote. Preserve natural spaces in the
    # selected phrase, and never combine unrelated lines or different numbers.
    text, score, box = max(small, key=lambda hit: hit[1])
    regions = []
    for other, _, rect in small:
        if not any(same_region(rect, row["box"]) for row in regions):
            regions.append(dict(text=other, box=list(rect)))
    votes = {tuple(rect) for other, prob, rect in small
             if prob >= .90 and compact(other) == compact(text) and same_region(rect, box)}
    if (len(regions) != 1 or len(votes) < 2 or score < .94 or
            any(prob >= .94 and compact(other) != compact(text) for other, prob, _ in small)):
        return cut, {"unresolvedSubtitle": regions}
    translated, inferred = translate_caption(text, glossary, terms, translator)
    if not translated:
        return cut, {"unresolvedSubtitle": regions}
    area = list(expanded(box, image.size, max(2, round((box[3]-box[1])*.12))))
    area[1] = max(cut, area[1])
    label = dict(source=text, translation=translated, box=area, style="detected",
                 engine="detector-model" if inferred else "detector-terms")
    return cut, {"subtitleLabels": [label]}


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
    separate = None
    if not primary and translator and any(t[1] > .8 and len(title_key(t[0])) >= 2
                                          for line in secondary for t in line):
        # No script hint: only reconstruct a banner with independently
        # confirmed lettering, a clear boundary and a readable subtitle.
        if label := _banner_reading(image, major):
            separate = _separate_caption(image, major, secondary, terms, glossary, translator)
            if separate and separate[1].get("subtitleLabels"):
                primary = (label, catalog.get(label))
    if not primary:
        return _isolated_title(image, groups, terms, glossary, translator)
    inferred = False
    if primary[0] not in catalog:
        label = primary[0]
        result, inferred = translate_caption(label, glossary, terms, translator,
                                             title=any(title_key(s) == title_key(label) for s in readings))
        primary = (label, result) if result else None
    if not primary:
        return None
    source, target = primary
    subtitle = None
    if not separate and any(t[1] > .8 and len(title_key(t[0])) >= 2 for line in secondary for t in line):
        for observation in sorted(_readings(secondary), key=len, reverse=True):
            if pair := terms.get(re.sub(r"[\s:·：]+", "", observation)):
                subtitle = pair[1]
                break
        if not subtitle:
            separate = _separate_caption(image, major, secondary, terms, glossary, translator)
            if not separate:
                return None  # No safe boundary for preserving the original caption.
    bottom = separate[0] if separate else _footer(image)
    keep = [[0, bottom, w, h]] if bottom < h else []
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
                keep=keep, **(separate[1] if separate else {}))


def paint_heading(image, proposal, font_path):
    return lettering(image, proposal, str(font_path))
