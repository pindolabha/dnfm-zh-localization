"""Locate and translate complete UI labels, including art unseen at publish time."""
import json
from pathlib import Path
import re
from functools import lru_cache

from activity_titles import heading
from image_detector import find_lines
from image_localization import render
from korean_lines import compact, expanded
from offline_translation import HANGUL, eligible, lookup_label


@lru_cache(maxsize=1)
def ui_phrases():
    path = Path(__file__).with_name("config") / "text/image-line-terms.json"
    return {compact(k): (k, v) for k, v in json.loads(path.read_text("utf-8")).items()}


def _overlap(a, b):
    area = max(0, min(a[2], b[2])-max(a[0], b[0])) * max(0, min(a[3], b[3])-max(a[1], b[1]))
    return area / max(1, min((a[2]-a[0])*(a[3]-a[1]), (b[2]-b[0])*(b[3]-b[1])))


def _join(hits):
    """Join adjacent parts of a line. Never combine two rows or two controls."""
    lines = []
    for text, score, box in sorted(hits, key=lambda hit: hit[2][0]):
        if not HANGUL.search(text) and not re.fullmatch(r"\d{1,4}[+%]?", text):
            continue
        if score < .54:
            continue
        x, y, r, b = box
        for pos, (other, conf, rect) in enumerate(lines):
            l, t, u, v = rect
            height = min(b-y, v-t)
            if (-height*.45 <= x-u <= height*.58 and min(b, v)-max(y, t) >= .69*height
                    and max(b-y, v-t) <= height*1.8):
                lines[pos] = (other+" "+text, min(conf, score), [l, min(t,y), max(r,u), max(v,b)])
                break
        else:
            lines.append((text, score, list(box)))
    return sorted(lines, key=lambda line: (line[2][1], line[2][0]))


def _known(text, glossary):
    if getattr(glossary, "overrides", {}).get(text):
        return glossary.overrides[text]
    pair = ui_phrases().get(compact(text))
    if pair:
        return pair[1]
    return lookup_label(text, glossary, ui_phrases())


def _angled_tag(image, detector, reader, glossary):
    """Find a diagonal strip from its alpha silhouette, without an asset name."""
    import numpy as np
    from PIL import Image
    w, h = image.size
    if max(w, h) > 280 or min(w, h) < 27 or not .6 < w/h < 1.65:
        return None
    y, x = np.nonzero(np.asarray(image.getchannel("A")) > 175)
    if not .11 < len(x)/(w*h) < .69 or min(np.ptp(x), np.ptp(y)) < 18:
        return None
    correlation = np.corrcoef(x, y)[0, 1]
    if abs(correlation) < .57:
        return None
    angle = -45 if correlation < 0 else 45
    flat = image.rotate(angle, expand=True, resample=Image.Resampling.BICUBIC)
    choices = []
    for text, score, box in find_lines(flat, detector, reader):
        if score < .93 or not re.fullmatch(r"[가-힣 ]{2,12}", text) or box[2]-box[0] < box[3]-box[1]:
            continue
        target = _known(text, glossary)
        if target or eligible(text):
            choices.append(dict(source=text, translation=target, style="detected",
                                box=[0, 0, w, h], flatBox=box, angle=angle,
                                engine="detector-terms" if target else "detector-model"))
    return choices[0] if len(choices) == 1 else None


def _recognition(text, score, box, image, glossary, reader):
    key = compact(text)
    if len(key) < 2 or not HANGUL.search(key):
        return None, None
    if score >= .79 and (target := _known(text, glossary)):
        return text, target
    # On text joined from multiple detector kernels, reread the complete
    # image line before asking the translator to interpret it.
    if score < .95 or " " in text:
        other, confidence = reader.read_text(image.crop(tuple(box)), "#242424")
        if confidence >= .84 and len(compact(other)) >= max(2, len(key)-1):
            if target := _known(other, glossary):
                return other, target
            if confidence > score and HANGUL.search(other):
                text, score, key = other, confidence, compact(other)
    # Only allow an OCR substitution that is a close Hangul glyph variant
    # of a single curated word. Do not fuzzy-match names, digits or the
    # large general translation memory.
    if len(key) >= 4 and score >= .72 and re.fullmatch("[가-힣]+", key):
        candidates = []
        for term, pair in ui_phrases().items():
            if len(term) != len(key) or not re.fullmatch("[가-힣]+", term):
                continue
            diff = [(ord(a)-0xac00, ord(b)-0xac00) for a, b in zip(term, key) if a != b]
            # Compare the initial consonant, vowel and final consonant
            # separately. Graphic fonts frequently lose just one component.
            def close_syllable(a, b):
                return a//28 == b//28 or a%588 == b%588 or a//588 == b//588 and a%28 == b%28
            if (len(diff) == 1 and score >= .79 and (close_syllable(*diff[0]) or len(key) >= 6)
                    or len(diff) == 2 and len(key) >= 7 and all(close_syllable(*d) for d in diff)):
                candidates.append(pair)
        if len(candidates) == 1:
            return candidates[0]
    if score >= .935 and eligible(text):
        return text, None
    return None, None


def _rects(image, lines):
    """Leave a gutter between neighbouring labels when expanding for glow."""
    for pos, (_, _, box) in enumerate(lines):
        x, y, r, b = box
        pad = max(1, min(5, round((b-y)*.12)))
        l, t, u, v = expanded(box, image.size, pad)
        for other, (_, _, (a, c, d, e)) in enumerate(lines):
            if other == pos:
                continue
            if min(d, r)-max(a, x) > 0:
                if e <= y+pad:
                    t = max(t, (e+y)//2)
                elif c >= b-pad:
                    v = min(v, (b+c)//2)
            if min(e, b)-max(c, y) > 0:
                if d <= x+pad:
                    l = max(l, (x+d)//2)
                elif a >= r-pad:
                    u = min(u, (r+a)//2)
        yield [l, t, u, v]


def _logo_prefix(hits, box, text):
    """Some logotypes use a large Latin initial in place of a Hangul syllable."""
    key = compact(text)
    if len(key) < 4 or not re.fullmatch("[가-힣]+", key):
        return None
    x, y, r, b = box
    for char, conf, (l, t, u, v) in hits:
        if (not re.fullmatch("[A-Z]", char) or conf < .7 or l >= x or
                abs(x-u) > (b-y)*.3 or min(v,b)-max(t,y) < (b-y)*.55):
            continue
        choices = []
        for term, pair in ui_phrases().items():
            if len(term) != len(key)+1 or not re.fullmatch("[가-힣]+", term):
                continue
            if "GKNDTRMBBSS-JJCKTPH"[(ord(term[0])-0xac00)//588] != char:
                continue
            diffs = [(ord(a)-0xac00, ord(b)-0xac00) for a,b in zip(term[1:],key) if a != b]
            if not diffs or len(diffs) == 1 and diffs[0][0]//28 == diffs[0][1]//28:
                choices.append(pair)
        if len(choices) == 1:
            return (*choices[0], [l, min(y,t), r, max(b,v)])
    return None


def proposals(image, glossary, detector, reader, previous=(), hits=None, sprite=""):
    if hits is None:
        hits = find_lines(image, detector, reader)
    # Save the strongest reading before trying a different crop. A crisper
    # but truncated retry must not replace a valid complete phrase.
    hits = list(hits)
    if not previous and not any(HANGUL.search(t) and p >= .7 for t, p, _ in hits):
        if tag := _angled_tag(image, detector, reader, glossary):
            return [tag], []
    # Asset names are only hints. A large lettering component on a
    # transparent sheet also qualifies after a rename.
    if not previous and (re.search("title|logo", sprite, re.I) or any(
            HANGUL.search(t) and p >= .55 and b[3]-b[1] >= image.height*.28
            for t, p, b in hits)):
        models = getattr(glossary, "models", None)
        banner = heading(image, hits, detector, reader, ui_phrases(), models[2] if models else None)
        if banner:
            return [banner], []
    # Decorations beside text and stylized numerals can merge into the
    # first pass. Re-detect at a different scale, keeping the better label.
    if image.width <= 1400 and image.height <= 950 and any(
            HANGUL.search(t) and (re.search("[^가-힣0-9 ,.?!]", t) or .68 < score < .91)
            and not _known(t, glossary) for t, score, box in hits):
        retry = detector.regions(image, scale=.66 if image.width > 780 else min(3., 1152/image.width))
        for area in retry[:10]:
            other, conf = reader.read_text(image.crop(area), "#444444")
            if not HANGUL.search(other) or conf < .84:
                continue
            for idx, (text, score, box) in enumerate(hits):
                if _overlap(area, box) < .65 or _known(text, glossary):
                    continue
                if re.findall(r"\d+", text) and re.findall(r"\d+", text) != re.findall(r"\d+", other):
                    continue
                closer = _recognition(other, conf, area, image, glossary, reader)[1]
                if closer or (conf > score-.012 and len(compact(other)) >= len(compact(text))*.7):
                    hits[idx] = (other, conf, area)
                    break
    lines = _join(hits)
    known, uncertain = [], []
    for (text, score, box), area in zip(lines, _rects(image, lines)):
        if not HANGUL.search(text) or any(_overlap(area, item["box"]) > .20 for item in previous):
            continue
        if _overlap(area, box) < .75 or area[2]-area[0] < 13 or area[3]-area[1] < 9:
            continue
        if any(_overlap(area, p["box"]) > .15 for p in known):
            continue
        if re.fullmatch(r"\+[가-힣 ]+\+", text) and _known(text.strip("+"), glossary):
            text = text.strip("+")
        logo = _logo_prefix(hits, box, text)
        if logo:
            source, target, rect = logo
            area = list(expanded(rect, image.size, 3))
        else:
            source, target = _recognition(text, score, box, image, glossary, reader)
        if source:
            item = dict(source=source, box=area, translation=target, style="detected",
                        engine="detector-terms" if target else "detector-model")
            if logo:
                item["erase"] = "alpha"
            if area[3]-area[1] >= 45:
                for label, prob, (l, t, u, v) in hits:
                    if not (prob >= .89 and len(label) >= 3 and not HANGUL.search(label)
                            and t <= area[1] < v+3 and l < area[2] and u > area[0]):
                        continue
                    pad = round((v-t)*.76)
                    keep = [max(0,l-pad),max(0,t-5),min(image.width,u+pad),min(image.height,v+5)]
                    if area[3]-keep[3] >= 35:
                        item.setdefault("keep", []).append(keep)
                        item["draw"] = [area[0],keep[3],area[2],area[3]]
            known.append(item)
        elif len(HANGUL.findall(text)) >= 2 and score >= .65:
            uncertain.append(dict(text=text, box=list(box)))
    return known, uncertain


def recognize_batch(pending, outcomes, glossary, font):
    from desktop_batches import raise_on_memory_error
    detector, reader, translator = glossary.models
    plans, untranslated = [], []
    for name, sprite, fingerprint, image, row in pending:
        try:
            items, uncertain = proposals(image, glossary, detector, reader, sprite=sprite)
            plans.append((name, sprite, fingerprint, image, items, uncertain))
            untranslated.extend(p["source"] for p in items if not p["translation"])
        except Exception as error:
            raise_on_memory_error(error)
            outcomes[name]["errors"] += 1
            outcomes[name]["review"].append({"sprite": sprite, "reason": "detection-failed", "detail": str(error)[:140]})
    generated = translator.translate(untranslated)
    for name, sprite, fingerprint, image, items, uncertain in plans:
        outcome = outcomes[name]
        rules = []
        current = image
        for p in items:
            if not p["translation"]:
                p["translation"] = generated.get(p["source"])
                if not p["translation"] and translator.failure:
                    outcome["modelRetry"] = True
            if p["translation"]:
                try:
                    updated = render(current, p, font)
                except (OSError, ValueError, RuntimeError) as error:
                    raise_on_memory_error(error)
                    updated = None
                if updated is not None:
                    rules.append([sprite, p["translation"], "ocr-label", None, "#000000", "#ffffff", p])
                    current = updated
                    continue
            uncertain.append(dict(text=p["source"], box=p["box"]))
        if rules:
            outcome["sprites"][sprite] = [fingerprint, rules]
        if uncertain:
            outcome["review"].append({"sprite": sprite, "reason": "unresolved-korean", "regions": uncertain})
