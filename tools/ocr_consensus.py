"""Resolve an uncertain reading using independent views of the same UI line."""
from collections import defaultdict
import re

from PIL import Image, ImageOps

from korean_lines import compact, expanded
from offline_translation import HANGUL, NUMERIC, complete_line, eligible


def _views(image, box):
    """Preserve geometry. Variants change OCR inputs only, never the artwork."""
    import cv2
    import numpy as np

    crop = image.crop(box)
    pad = max(2, round(crop.height * .13))
    yield crop, "#242424"
    yield image.crop(expanded(box, image.size, pad)), "#eeeeee"
    # Flatten alpha before increasing contrast. Many Unity textures carry
    # high-contrast unrelated colours beneath fully transparent pixels.
    gray = Image.new("L", crop.size, 24)
    gray.paste(crop.convert("L"), mask=crop.getchannel("A"))
    gray = ImageOps.autocontrast(gray, cutoff=4)
    yield gray.convert("RGBA"), "#222222"
    yield ImageOps.invert(gray).convert("RGBA"), "#ffffff"
    _, ink = cv2.threshold(np.array(gray), 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
    if ink.mean() < 128:
        ink = 255 - ink
    binary = Image.fromarray(ink)
    yield ImageOps.expand(binary, border=(pad, pad), fill=255).convert("RGBA"), "#ffffff"
    yield crop.resize((round(crop.width * 1.30), crop.height), Image.Resampling.BICUBIC), "#444444"


def read_dialogue_row(image, reader, fragments):
    """Re-read an entire line, including syllables between detector boxes."""
    readings = defaultdict(list)
    for crop, background in _views(image, (0, 0, *image.size)):
        text, score = reader.read_text(crop, background)
        if score < .78 or not re.fullmatch("[가-힣 ,.!?~]+", text):
            continue
        key = "".join(HANGUL.findall(text))
        if len(key) >= 3:
            readings[key].append((score, text))
    if not readings:
        return None
    key, votes = max(readings.items(), key=lambda pair: len(pair[1]))
    if len(votes) < 4 or max(votes)[0] < .90:
        return None
    # Recover a missing syllable, but never discard or change known letters
    # from a confident detached word. Enforce their original reading order.
    offset = 0
    for part, confidence, _ in sorted(fragments, key=lambda h: h[2][0]):
        word = "".join(HANGUL.findall(part))
        if confidence >= .80 and word:
            at = key.find(word, offset)
            if at < 0:
                return None
            offset = at + len(word)
    # Prefer a spaced version within the high-confidence readings.
    return max(votes, key=lambda pair: (pair[0] >= .89, pair[1].count(" "), pair[0]))[1]


def _close(a, b):
    # A Hangul syllable is an initial, a vowel and a final. Permit one
    # changed component per glyph, never a change to a number or symbol.
    if a == b:
        return True
    if not (HANGUL.fullmatch(a) and HANGUL.fullmatch(b)):
        return False
    a, b = ord(a) - 0xac00, ord(b) - 0xac00
    return a//28 == b//28 or a%588 == b%588 or a//588 == b//588 and a%28 == b%28


def _term_candidate(key, phrases):
    key = key.replace(",", "")
    if len(key) < 4:
        return None
    initial = key[0] if re.fullmatch("[A-Z][가-힣]{3,}", key) else ""
    if not initial and not re.fullmatch("[가-힣]+", key):
        return None
    candidates = []
    for term, pair in phrases.items():
        term = term.replace(",", "")
        if len(term) != len(key) or not re.fullmatch("[가-힣]+", term):
            continue
        if initial:
            # A logotype can use a Latin initial as its first syllable.
            # The rest of the label must be read literally in the same view.
            if key[1:] == term[1:] and "GKNDTRMBBSS-JJCKTPH"[(ord(term[0])-0xac00)//588] == initial:
                candidates.append(pair)
            continue
        diff = [(a, b) for a, b in zip(term, key) if a != b]
        if (len(diff) == 1 and (_close(*diff[0]) or len(key) >= 6)
                or len(diff) == 2 and len(key) >= 7 and all(_close(*d) for d in diff)):
            candidates.append(pair)
    return candidates[0] if len(candidates) == 1 else None


def resolve(text, score, box, image, reader, known, phrases):
    """Prefer corroborated full labels. A crisp sub-word cannot replace a line."""
    key = compact(text)
    if len(key) < 2 or not HANGUL.search(key):
        return None, None
    digits = NUMERIC.findall(text)
    if not digits and score >= .79 and (target := known(text)):
        return text, target
    if score < .57 or len(key) > 80:
        return None, None

    # Only spend extra recognition passes on uncertain, plausible text.
    readings = []
    alternatives = defaultdict(list)
    for view, (crop, background) in enumerate(_views(image, box)):
        if hasattr(type(reader), "read_options"):
            other, confidence, choices = reader.read_options(crop, background)
            # Allow a single ambiguous Hangul component only. Runner-up
            # evidence can restore an existing full phrase, never feed MT.
            if (confidence >= .72 and 4 <= len(key) <= 16 and re.fullmatch("[가-힣]+", key)
                    and len(compact(other)) == len(key)):
                for alternative, support in choices:
                    value = compact(alternative)
                    if (len(value) == len(key) and sum(a != b for a,b in zip(key,value)) == 1
                            and all(_close(a,b) for a,b in zip(key,value))
                            and all(_close(a,b) for a,b in zip(compact(other),value))
                            and (label := known(alternative))):
                        alternatives[(value, label)].append((view, confidence, support, alternative))
        else:
            other, confidence = reader.read_text(crop, background)
        if confidence >= .70 and len(HANGUL.findall(other)) >= (1 if digits else 2):
            readings.append((other, confidence))
    # A template can translate *either* quantity, so even an exact lookup
    # must be corroborated before using a new number from an image.
    if any(c >= .88 and NUMERIC.findall(s) != digits for s, c in readings):
        return None, None
    if digits and sum(c >= .76 and NUMERIC.findall(s) == digits for s, c in readings) < 2:
        return None, None
    # The detector can have used a different crop. Do not count an identical
    # reading of the identical pixels twice.
    if not any(t == text and abs(c-score) < .002 for t, c in readings):
        readings.append((text, score))

    evidence, exact, approximate = defaultdict(list), defaultdict(list), defaultdict(list)
    for observed, confidence in readings:
        word = compact(observed)
        if NUMERIC.findall(observed) != digits:
            continue
        if abs(len(word) - len(key)) > 1:
            continue
        if len(word) < len(key):
            # Only tolerate a single decorative glyph at one end. The new
            # reading must be corroborated by another view below.
            if len(word) < 4 or word not in (key[1:], key[:-1]):
                continue
        evidence[word].append((confidence, observed))
        if confidence >= .73 and (target := known(observed)):
            exact[target].append((confidence, observed))
        elif confidence >= .72 and (pair := _term_candidate(word, phrases)):
            approximate[pair[1]].append((confidence, pair[0]))

    if len(exact) == 1:
        target, votes = next(iter(exact.items()))
        best, source = max(votes)
        value = compact(source)
        if len(votes) >= 2 and (best >= .83 or value == key and len(key) >= 4 and best >= .76):
            return source, target
        if best >= .88 and value.replace(",", "") == key.replace(",", ""):
            return source, target
        if (best >= .81 and len(value) >= 4 and len(key) == len(value)
                and sum(a != b for a, b in zip(key, value)) <= 2
                and all(_close(a, b) for a, b in zip(key, value))):
            return source, target
    if exact:
        return None, None
    if len(approximate) == 1:
        target, votes = next(iter(approximate.items()))
        best, source = max(votes)
        observed = key.replace(",", "")
        expected = compact(source).replace(",", "")
        if (best >= .85 and len(observed) == len(expected)
                and sum(a != b for a, b in zip(observed, expected)) == 1
                and all(_close(a, b) for a, b in zip(observed, expected))):
            return source, target
        if (len(votes) >= 2 and len(compact(source)) == len(key)
                and (best >= .8 or len(key) >= 7 and best >= .75)):
            return source, target
        # Require the leading Latin letter on multiple views as well as a
        # high confidence literal reading of the entire remaining word.
        label = compact(source)
        if len(label) == len(key) and best >= .91:
            initial = "GKNDTRMBBSS-JJCKTPH"[(ord(label[0])-0xac00)//588]
            mixed = [w for w, c in readings if c >= .8 and compact(w).startswith(initial)]
            if len(mixed) >= 2 and any(compact(w)[1:] == label[1:] for w in mixed):
                return source, target

    if not approximate and len(alternatives) == 1:
        (_, label), options = next(iter(alternatives.items()))
        if (len({v[0] for v in options}) >= 2 and max(v[1] for v in options) >= .79
                and max(v[2] for v in options) >= .05 and sum(v[2] for v in options) >= .14
                and not any(score >= .96 and compact(value) == key for value, score in readings)):
            return max(options, key=lambda v: v[2])[3], label
    if not evidence:
        return None, None
    ranked = sorted(evidence.items(), key=lambda item: (len(item[1]), max(item[1])[0]), reverse=True)
    word, votes = ranked[0]
    best, source = max(votes)
    if (len(votes) < 3 or len(word) < len(key) or best < .935
            or len(ranked) > 1 and len(votes) <= len(ranked[1][1]) + 1):
        return None, None
    if eligible(source):
        # Preserve natural spacing for translation even if an unspaced
        # variant has a slightly higher recognition score.
        if word == key and score >= .89 and eligible(text) and " " in text:
            source = text
        if complete_line(source) or re.fullmatch(r"[가-힣 ]{3,24}\([가-힣 ]{3,12}\)", source):
            return source, None
    return None, None
