"""Locate and translate complete UI labels, including art unseen at publish time."""
import json
from pathlib import Path
import re
from functools import lru_cache

from activity_titles import heading
from image_detector import find_lines
from image_checks import render_checked
from image_patterns import compound
from image_reuse import evidence
from korean_lines import compact, expanded
from ocr_consensus import read_dialogue_row, resolve
from offline_translation import HANGUL, complete_line, conversational_line, eligible, lookup_label
from ui_translation import compositional_label, translate_ui


@lru_cache(maxsize=1)
def ui_phrases():
    path = Path(__file__).with_name("config") / "text/image-line-terms.json"
    return {compact(k): (k, v) for k, v in json.loads(path.read_text("utf-8")).items()}


def _overlap(a, b):
    area = max(0, min(a[2], b[2])-max(a[0], b[0])) * max(0, min(a[3], b[3])-max(a[1], b[1]))
    return area / max(1, min((a[2]-a[0])*(a[3]-a[1]), (b[2]-b[0])*(b[3]-b[1])))


def _join(hits, known=None, reread=None):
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
            if (-height*.65 <= x-u <= height*.58 and min(b, v)-max(y, t) >= .69*height
                    and max(b-y, v-t) <= height*1.8):
                # Independent translations separated by a gutter often
                # belong to neighbouring controls in a dense menu. Keep a
                # verified complete phrase intact when one exists.
                if (known and x >= u-height*.10 and min(conf, score) >= .8
                        and min(len(compact(other)), len(compact(text))) >= 2
                        and known(other) and known(text) and not known(other+" "+text)):
                    continue
                area = [l, min(t,y), max(r,u), max(v,b)]
                combined = other+" "+text
                # Overlapping detection kernels sometimes read the next
                # word's initial twice. Confirm both ends on the whole line.
                if reread and x < u and (x < u-height*.4 or min(score, conf) < .9):
                    phrase, confidence = reread(area)
                    joined = compact(phrase)
                    if (confidence >= .91 and joined.startswith(compact(other)[:-1])
                            and joined.endswith(compact(text)[1:]) and
                            abs(len(joined)-len(compact(combined))) <= 1 and
                            re.findall(r"\d+", combined) == re.findall(r"\d+", phrase)):
                        lines[pos] = (phrase, confidence, area)
                        break
                if x < u-height*.45:
                    continue
                lines[pos] = (combined, min(conf, score), area)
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
    return resolve(text, score, box, image, reader,
                   lambda value: _known(value, glossary) or compositional_label(value, glossary),
                   ui_phrases())


def _stacked_phrases(lines, glossary):
    """A wrapped button may have an exact translation only as a whole."""
    taken = set()
    for pos, (text, conf, box) in enumerate(lines):
        if pos in taken:
            continue
        x, y, r, b = box
        for idx in range(pos+1, len(lines)):
            tail, score, (l, t, u, v) = lines[idx]
            h = min(b-y, v-t)
            if t-b > h*.4:
                break
            if (idx in taken or min(conf, score) < .85 or not -.1*h <= t-b <= .4*h
                    or abs(x+r-l-u) > h or max(b-y, v-t) > 1.35*h):
                continue
            joined = text + " " + tail
            target = glossary.get(joined)
            if target and len(target) <= max(r-x, u-l)/7 and _known(joined, glossary):
                taken.add(idx)
                text, conf, box = joined, min(conf, score), [min(x,l), y, max(r,u), v]
                break
        yield text, conf, box


def _read_beside_icon(text, box, image, glossary, reader):
    """A trailing help badge may have been detected as part of the label."""
    key = compact(text)
    if not re.fullmatch(r"[가-힣]{4,}[^가-힣A-Za-z0-9%+.-][.!]?", key):
        return None
    x, y, r, b = box
    height = b-y
    if r-x < height*3:
        return None
    expected = re.sub("[^가-힣]", "", key)
    rect = [x, y, r-round(height*1.16), b]
    value, confidence = reader.read_text(image.crop(rect), "#444444")
    if confidence < .75 or len(compact(value)) != len(expected):
        return None
    source, target = _recognition(value, confidence, rect, image, glossary, reader)
    if target and len(compact(source)) == len(expected):
        return source, target, rect
    return None


def _trailing_symbol(text, score, box, image, glossary, reader):
    """Separate sparse ornaments misread as a final syllable on bold labels."""
    import numpy as np
    key = compact(text)
    if (not .74 <= score < .94 or not re.fullmatch("[가-힣]{5,14}", key)
            or _known(text, glossary) or not (target := _known(key[:-1], glossary))):
        return None
    x, y, r, b = box
    h, w = b-y, r-x
    if h < 18 or not .65 <= w / (h*len(key)) <= 1.25:
        return None
    pixels = np.asarray(image.crop(box))
    ink = (np.max(pixels[:, :, :3], axis=2) > 145) & (pixels[:, :, 3] >= 140)
    columns = ink.mean(axis=0)
    dense = np.flatnonzero(columns > .30)
    if not len(dense):
        return None
    cut = int(dense[-1]) + 1
    if (not .48*h <= w-cut <= .98*h or columns[:cut].mean() < .38
            or columns[cut:].mean() >= columns[:cut].mean()*.50):
        return None
    # Insist on the full same word in two different crops. Only erase
    # the dense part so an unusual symbol is never silently removed.
    for margin in (0, round(h*.17)):
        value, confidence = reader.read_text(image.crop((x, y, x+cut+margin, b)), "#444444")
        if compact(value) != key[:-1] or confidence < .84:
            return None
    alpha = pixels[:, :cut, 3]
    isolated = np.mean(alpha[[0, -1]] < 176) > .78 and np.mean(alpha > 235) > .55
    return key[:-1], target, [x,y,x+cut,b], isolated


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


def _dialogue(image, hits, glossary, reader):
    """Handle two rows of plain transparent lettering as speech, not a panel."""
    w, h = image.size
    if not (30 <= h <= 142 and 1.5*h <= w <= 7*h and len(hits) >= 2):
        return None
    mid = h//2
    alpha = image.getchannel("A")
    if alpha.crop((0, mid-1, w, mid+1)).getextrema()[1] > 96:
        return None
    if sum(alpha.histogram()[:64]) < w*h*.56:
        return None
    if any(not re.fullmatch(r"[가-힣 ,.!?~]+", s) for s, _, _ in hits):
        return None
    if not any(HANGUL.search(s) and score >= .8 for s, score, _ in hits):
        return None
    # A reliable reading may replace the whole layer only if every visible
    # component is accounted for and the ink is a single foreground colour.
    import numpy as np
    pixels = np.asarray(image)
    solid = pixels[pixels[:, :, 3] >= 160, :3]
    if len(solid) < 24 or np.ptp(np.percentile(solid, [2,98], axis=0), axis=0).max() > 65:
        return None
    rows = []
    for y, b in ((0, mid), (mid, h)):
        pieces = [(s, c, box) for s, c, box in hits if y <= (box[1]+box[3])/2 < b]
        if not any(HANGUL.search(s) and c >= .8 for s, c, _ in pieces):
            return None
        if any(t < y-2 or v > b+2 for _, _, (_, t, _, v) in pieces):
            return None
        left = min(box[0] for _,_,box in pieces)
        right = max(box[2] for _,_,box in pieces)
        band = image.crop((0,y,w,b))
        visible = band.getchannel("A").point(lambda a: 255 if a >= 100 else 0).getbbox()
        # Permit one narrow glyph missed at the start/end, only on a row
        # confirmed in full by several independent recognition passes below.
        margin = max(7, round((b-y)*.70))
        if not visible or visible[0] < left-margin or visible[2] > right+margin:
            return None
        if abs(visible[0]+visible[2]-w) > w*.19 or visible[3]-visible[1] < (b-y)*.52:
            return None
        line = read_dialogue_row(band, reader, pieces)
        if not line or _known(line, glossary):
            return None
        rows.append(line)
    first, second = rows
    whole = first + " " + second
    if not (conversational_line(whole) or conversational_line(first) or conversational_line(second)):
        return None
    if complete_line(first) and complete_line(second):
        return [dict(source=text, translation=None, style="detected", erase="alpha",
                     engine="detector-model", box=box)
                for text, box in zip(rows, ([0,0,w,mid], [0,mid,w,h]))]
    # An unfinished first row needs the predicate on the second. Never join
    # distinct sentences or two independent controls into a single command.
    if (not re.search(r"(?:[을를은는이가도]|랑|하고|에서|으로|한테|처럼|보다)$", first)
            or not complete_line(whole)):
        return None
    return [dict(source=whole, translation=None, style="detected", erase="alpha",
                 engine="detector-model", wrap=True, box=[0,0,w,h])]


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
        banner = heading(image, hits, detector, reader, ui_phrases(), models[2] if models else None, glossary)
        if banner:
            subtitles = banner.pop("subtitleLabels", [])
            unresolved = banner.pop("unresolvedSubtitle", [])
            return [banner, *subtitles], unresolved
    if not previous and (dialogue := _dialogue(image, hits, glossary, reader)):
        return dialogue, []
    # Decorations beside text and stylized numerals can merge into the
    # first pass. Re-detect at a different scale, keeping the better label.
    small_print = any(b[3]-b[1] <= 17 and HANGUL.search(t) and score >= .6 for t, score, b in hits)
    unclear = any(HANGUL.search(t) and (re.search("[^가-힣0-9 ,.?!]", t) or .68 < score < .91)
                  and not _known(t, glossary) for t, score, box in hits)
    missed = not hits and image.width >= 140 and 1.6 <= image.width/image.height <= 12
    if (detector and image.width <= 1400 and image.height <= 950 and
            (unclear or small_print and image.height >= 80 or missed)):
        scale = min(3., 1152/max(image.size))
        if image.width > 780 and not small_print:
            scale = .66
        bg = "#eeeeee" if missed and image.getchannel("A").getextrema()[0] < 100 else "#444444"
        retry = detector.regions(image, background=bg, scale=scale)
        for area in dict.fromkeys(map(tuple, retry)):
            overlapping = [(idx, hit) for idx, hit in enumerate(hits) if _overlap(area, hit[2]) >= .35]
            if any(_known(hit[0], glossary) for _, hit in overlapping):
                continue
            other, conf = reader.read_text(image.crop(area), bg)
            if not HANGUL.search(other) or conf < .84:
                continue
            if not overlapping:
                # Only a complete known phrase or a corroborated new sentence
                # may be added at a location missed by the first detector.
                if conf >= .91 and (_known(other, glossary) or eligible(other)):
                    hits.append((other, conf, list(area)))
                continue
            if len(overlapping) > 1:
                # A large title can be split into neighbouring kernels.
                # Require a complete verified word and matching digits
                # before replacing the fragments with a wider detection.
                pieces = sorted((hit for _, hit in overlapping), key=lambda hit: hit[2][0])
                combined = " ".join(hit[0] for hit in pieces)
                if (_known(other, glossary) and len(compact(other)) >= len(compact(combined)) - 1
                        and re.findall(r"\d+", combined) == re.findall(r"\d+", other)
                        and all(_overlap(area, hit[2]) >= .67 for hit in pieces)):
                    for idx, _ in reversed(overlapping):
                        hits.pop(idx)
                    hits.append((other, conf, list(area)))
                continue
            for idx, (text, score, box) in overlapping:
                if _overlap(area, box) < .65:
                    continue
                if re.findall(r"\d+", text) and re.findall(r"\d+", text) != re.findall(r"\d+", other):
                    continue
                if len(compact(other)) < max(2, len(compact(text))-1):
                    continue
                closer = _known(other, glossary)
                if closer or (conf > score-.012 and len(compact(other)) >= len(compact(text))*.7):
                    hits[idx] = (other, conf, area)
                    break
    joined = _join(hits, lambda text: _known(text, glossary),
                   lambda area: reader.read_text(image.crop(area), "#444444"))
    lines = list(_stacked_phrases(joined, glossary))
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
        isolated = False
        if logo:
            source, target, rect = logo
            area = list(expanded(rect, image.size, 3))
        elif label := _read_beside_icon(text, box, image, glossary, reader):
            source, target, rect = label
            area[2] = rect[2]
        else:
            source, target = _recognition(text, score, box, image, glossary, reader)
            if not source and (label := _trailing_symbol(text, score, box, image, glossary, reader)):
                source, target, rect, isolated = label
                area = rect if isolated else [area[0], area[1], rect[2], area[3]]
        if source:
            if (target and target.startswith("第") and target[1:2].isdigit()
                    and (area[2]-area[0]-min(6,(area[3]-area[1])//10)) / len(target) < 6
                    and target.endswith(("天", "周", "阶段"))):
                target = target[1:]
            item = dict(source=source, box=area, translation=target, style="detected",
                        engine="detector-terms" if target else "detector-model")
            if not target and (suffix := re.fullmatch(r"([가-힣 ]{3,24})\(([가-힣 ]{3,12})\)", source)):
                # Constrain the model to the unknown attribute. It must never
                # shorten, transliterate or drop the already known item name.
                noun = _known(suffix[1], glossary) or compound(suffix[1], glossary)
                if not noun:
                    uncertain.append(dict(text=source, box=area))
                    continue
                modifier = _known(suffix[2], glossary)
                if modifier:
                    item.update(translation=f"{noun}（{modifier}）", engine="detector-terms")
                else:
                    item.update(noun=noun, modifier=suffix[2])
            if logo or isolated:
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
    # A second pass may have recovered a whole heading after a failed
    # fragment. Do not report the already covered fragment as still missing.
    return known, [item for item in uncertain
                   if not any(_overlap(item["box"], other["box"]) >= .85 for other in known)]


def recognize_batch(pending, outcomes, glossary, font):
    from desktop_batches import raise_on_memory_error
    from image_localization import render
    detector, reader, translator = glossary.models
    plans, untranslated = [], []
    for name, sprite, fingerprint, image, row in pending:
        try:
            retained = row.get("retained", [])
            if "waiting" in row:
                items, uncertain = row["waiting"], []
            else:
                before = getattr(translator, "failed_requests", 0)
                items, uncertain = proposals(image, glossary, detector, reader, previous=retained, sprite=sprite)
                if getattr(translator, "failed_requests", 0) != before:
                    outcomes[name].update(modelRetry=True, retryDetection=True)
            plans.append((name, sprite, fingerprint, image, retained + items, uncertain, len(retained)))
            untranslated.extend(p.get("modifier", p["source"]) for p in items if not p["translation"])
        except Exception as error:
            raise_on_memory_error(error)
            outcomes[name]["errors"] += 1
            outcomes[name]["review"].append({"sprite": sprite, "reason": "detection-failed", "detail": str(error)[:140]})
    modifiers = {p["modifier"] for _, _, _, _, items, _, _ in plans for p in items if "modifier" in p}
    generated = translate_ui(untranslated, translator, glossary, ui_phrases(), modifiers=modifiers)
    for name, sprite, fingerprint, image, items, uncertain, kept in plans:
        outcome = outcomes[name]
        rules = []
        current = image
        if outcome.get("retryOnly"):
            # Validation of a new box must see the same underlying layer it
            # will get during the final write. Keep prior successes intact.
            if previous := outcome["sprites"].get(sprite):
                rules = list(previous[1])
                for rule in rules:
                    current = render(current, rule[6], font)
                    if current is None:
                        raise ValueError("Could not replay the cached labels")
            outcome["waiting"].pop(sprite, None)
        for pos, p in enumerate(items):
            if not p["translation"]:
                query = p.get("modifier", p["source"])
                p["translation"] = generated.get(query)
                if p["translation"] and "modifier" in p:
                    p["translation"] = f'{p["noun"]}（{p["translation"]}）'
                if not p["translation"] and translator.failure and not getattr(translator, "retryable", True):
                    # The desktop cache key includes the model bytes. A repair
                    # will rescan these items without retrying corrupt data.
                    outcome["modelUnavailable"] = True
                    uncertain.append(dict(text=p["source"], box=p["box"]))
                    continue
                if not p["translation"] and translator.failure:
                    outcome["modelRetry"] = True
                    outcome.setdefault("waiting", {}).setdefault(sprite, [fingerprint, []])[1].append(p)
                    continue
            if p["translation"]:
                try:
                    updated = render_checked(current, p, font, reader, outcome)
                except (OSError, ValueError, RuntimeError, AttributeError, IndexError) as error:
                    raise_on_memory_error(error)
                    updated = None
                if updated is not None:
                    rules.append([sprite, p["translation"], "ocr-label", None, "#000000", "#ffffff", p])
                    if pos < kept:
                        outcome["reusedRegions"] = outcome.get("reusedRegions", 0) + 1
                    current = updated
                    continue
            uncertain.append(dict(text=p["source"], box=p["box"]))
        if rules:
            outcome["sprites"][sprite] = [fingerprint, rules]
            if proof := evidence(image, rules):
                outcome.setdefault("proofs", {})[sprite] = proof
            else:
                outcome.get("proofs", {}).pop(sprite, None)
        if uncertain:
            outcome["review"].append({"sprite": sprite, "reason": "unresolved-korean", "regions": uncertain})
