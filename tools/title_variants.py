"""Recover a small version of an already translated, single-line event logo."""
from difflib import SequenceMatcher
import hashlib
import re

from PIL import Image, ImageChops, ImageFilter, ImageStat

from activity_titles import captions, title_key
from image_checks import render_checked
from image_reuse import evidence


def _signature(image):
    """Ignore transparent padding, not the colours of this particular edition."""
    alpha = image.getchannel("A")
    if image.width < 120 or image.height < 36 or alpha.histogram()[0] < image.width*image.height*.12:
        return None
    bounds = alpha.point(lambda a: 255 if a > 16 else 0).getbbox()
    if not bounds:
        return None
    ink = image.crop(bounds)
    ratio = ink.width / ink.height
    if not 1.5 < ratio < 7:
        return None
    sample = ink.resize((120, 40), Image.Resampling.LANCZOS).convert("RGBa")
    return ink.width, ratio, Image.frombytes("RGBA", sample.size, sample.tobytes())


def _same_art(large, small):
    if (not large or not small or large[0] < 1.22*small[0]
            or abs(large[1]/small[1]-1) > .05):
        return False
    delta = ImageChops.difference(large[2], small[2])
    if max(ImageStat.Stat(delta).mean) > 14:
        return False
    r, g, b, a = delta.split()
    peak = ImageChops.lighter(ImageChops.lighter(r, g), ImageChops.lighter(b, a))
    # A different season, subtitle or icon must fail even on a wide banner.
    return (peak.getextrema()[1] <= 155 and ImageStat.Stat(peak).mean[0] <= 16
            and peak.filter(ImageFilter.BoxBlur(3)).getextrema()[1] <= 63)


def _titles(records):
    """Use only complete headings with a confirmed translation, never guesses."""
    catalog = captions()
    for bundle, record in records.items():
        result = record.get("outcome") or {}
        for sprite, (digest, rows) in result.get("sprites", {}).items():
            if len(rows) != 1 or len(rows[0]) != 7 or rows[0][2] != "ocr-label":
                continue
            p = rows[0][6]
            source, translated = p.get("source"), p.get("translation")
            if (p.get("engine") != "detector-caption" or p.get("style") != "heading"
                    or p.get("keep") or p.get("resized") or len(p.get("sections", [])) != 1
                    or not source or not translated or catalog.get(source) != translated
                    or re.search(r"[\d\n]", source + translated)):
                continue
            yield (bundle, sprite, digest), (source, translated), p["sections"][0].get("colors")


def _fragments(outcome, review):
    if review.get("reason") != "unresolved-korean":
        return None
    pieces = [(x.get("box"), x.get("text")) for x in review.get("regions", []) if isinstance(x, dict)]
    old = outcome.get("sprites", {}).get(review.get("sprite"))
    if old:
        for row in old[1]:
            if len(row) != 7 or row[2] != "ocr-label" or row[6].get("style") != "detected":
                return None
            pieces.append((row[6].get("box"), row[6].get("source")))
    if not 1 <= len(pieces) <= 4 or any(
            not isinstance(t, str) or not isinstance(b, list) or len(b) != 4
            or not all(type(i) is int for i in b) or re.search(r"\d", t) for b, t in pieces):
        return None
    text = title_key("".join(t for b,t in sorted(pieces, key=lambda v: v[0][0])))
    return text if 4 <= len(text) <= 20 else None


def recover_titles(records, changed, load, font):
    """Run after detection, so an update can ship both sizes in either order.

    load reads the current local sprite. No reference image, thumbnail or
    machine translation is stored beside the persisted OCR recipes.
    """
    references, signatures = list(_titles(records)), {}
    if not references:
        return
    # A larger sibling can arrive in a later idle batch, after the smaller
    # one was cached. Search recorded text first and only open plausible pairs.
    targets = sorted(records) if any(ref[0] in changed for ref, _, _ in references) else changed
    for name in targets:
        outcome = records[name].get("outcome") or {}
        if outcome.get("errors") or outcome.get("modelRetry"):
            continue
        for review in list(outcome.get("review", [])):
            observed = _fragments(outcome, review)
            if not observed:
                continue
            choices = []
            for ref, pair, colors in references:
                match = SequenceMatcher(None, observed, title_key(pair[0]), autojunk=False)
                if match.ratio() >= .64 and match.find_longest_match().size >= 2:
                    choices.append((ref, pair, colors))
            if not choices:
                continue
            sprite = review["sprite"]
            image = load(name, sprite)
            if image is None or not (sample := _signature(image)):
                continue
            matches = {}
            for ref, pair, colors in choices:
                if ref not in signatures:
                    big = load(*ref[:2])
                    signatures[ref] = (_signature(big) if big is not None and
                                       hashlib.sha256(big.tobytes()).hexdigest() == ref[2] else None)
                if _same_art(signatures[ref], sample):
                    matches[pair] = colors
            if len(matches) != 1:
                continue
            (source, target), colors = next(iter(matches.items()))
            w, h = image.size
            if not colors or w-8 < 12*len(target):
                continue
            plan = dict(source=source, translation=target, engine="detector-caption",
                        style="heading", box=[0,0,w,h], resized=True,
                        sections=[dict(box=[4,0,w-4,h], text=target, fit=True, colors=colors)])
            row = [sprite, target, "ocr-label", None, "#000000", "#ffffff", plan]
            proof = evidence(image, [row])
            if not proof:
                continue
            try:
                if render_checked(image, plan, font, None, outcome) is None:
                    continue
            except (OSError, ValueError, IndexError) as error:
                from desktop_batches import raise_on_memory_error
                raise_on_memory_error(error)
                continue
            if old := outcome.get("sprites", {}).get(sprite):
                outcome["verifiedLabels"] = max(1, outcome.get("verifiedLabels", 0)-len(old[1]))
            outcome.setdefault("sprites", {})[sprite] = [hashlib.sha256(image.tobytes()).hexdigest(), [row]]
            outcome.setdefault("proofs", {})[sprite] = proof
            outcome["review"].remove(review)
            outcome["resizedTitles"] = outcome.get("resizedTitles", 0) + 1
