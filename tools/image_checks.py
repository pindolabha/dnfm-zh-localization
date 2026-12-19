"""Bounded visual checks for OCR-generated labels, before storing a recipe."""
from difflib import SequenceMatcher

from PIL import Image, ImageChops

from image_localization import render
from offline_translation import HANGUL


def _matches(source, reading):
    """Chinese glyphs can be decoded as Hangul. Require original syllables."""
    left, right = ("".join(HANGUL.findall(label)) for label in (source, reading))
    if min(len(left), len(right)) < 2:
        return False
    if left == right:
        return True
    return (min(len(left), len(right)) >= 3 and
            SequenceMatcher(None, left, right, autojunk=False).find_longest_match().size >= max(3, len(left)*.6))


def _visible_change(before, after):
    for color in ("black", "white"):
        base = Image.new("RGBA", before.size, color)
        a = Image.alpha_composite(base, before)
        b = Image.alpha_composite(base, after)
        if ImageChops.difference(a, b).getbbox(alpha_only=False):
            return True
    return False


def _legible(before, after, label, reader):
    if after is None or before.size != after.size:
        return False
    box = label["box"]
    patch = after.crop(box)
    if not _visible_change(before.crop(box), patch):
        return False
    if label.get("style") != "detected" or label.get("angle") or not reader:
        return True
    # Two backgrounds protect against false positives from Chinese strokes
    # or decorative outlines. Never use Korean OCR to grade Chinese fluency.
    reading, confidence = reader.read_text(patch, "#333333")
    if confidence < .87 or not _matches(label["source"], reading):
        return True
    other, confidence = reader.read_text(patch, "#eeeeee")
    return confidence < .83 or not _matches(label["source"], other)


def render_checked(image, label, font, reader, status):
    """A detected residual gets one local retry, never a larger erase area."""
    updated = render(image, label, font)
    if updated is None:
        return None
    if _legible(image, updated, label, reader):
        status["verifiedLabels"] = status.get("verifiedLabels", 0) + 1
        return updated
    if label.get("style") == "detected" and not any(k in label for k in ("angle", "keep", "erase", "draw")):
        area = image.crop(label["box"])
        if area.getchannel("A").getextrema()[0] >= 235:
            alternative = dict(label, erase="inpaint")
            updated = render(image, alternative, font)
            if _legible(image, updated, alternative, reader):
                label.update(alternative)
                status["redrawnLabels"] = status.get("redrawnLabels", 0) + 1
                status["verifiedLabels"] = status.get("verifiedLabels", 0) + 1
                return updated
    status["residualLabels"] = status.get("residualLabels", 0) + 1
    return None
