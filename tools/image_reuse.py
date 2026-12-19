"""Content-addressed reuse across renamed, repacked and partially redrawn sprites."""
from copy import deepcopy
import hashlib

from korean_lines import expanded


def _eligible(rule):
    return (isinstance(rule, list) and len(rule) == 7 and rule[2] == "ocr-label"
            and isinstance(rule[6], dict) and rule[6].get("engine") != "detector-model"
            and isinstance(rule[6].get("box"), list) and len(rule[6]["box"]) == 4
            and all(type(n) is int for n in rule[6]["box"])
            and rule[1] == rule[6].get("translation"))


def _region(image, rule):
    options = rule[6]
    if (options.get("style") != "detected" or options.get("angle") or options.get("keep")
            or options.get("draw") or options.get("erase") or not options.get("source")):
        return None
    x, y, r, b = options["box"]
    if not (0 <= x < r <= image.width and 0 <= y < b <= image.height):
        return None
    # Include a full character of context to invalidate a changed quantity,
    # a new suffix or a word which now extends beyond the old line.
    return expanded((x, y, r, b), image.size, max(12, b-y))


def _fingerprint(image, rule):
    area = _region(image, rule)
    if not area or area == (0, 0, *image.size):
        return None
    return hashlib.sha256(image.crop(area).tobytes()).hexdigest()


def evidence(image, rules):
    """Save a size and optional neighbourhood digests, never the source pixels."""
    if not rules or not all(_eligible(rule) for rule in rules):
        return None
    return [*image.size, [_fingerprint(image, rule) for rule in rules]]


def reviewed_art(snapshot, assignments, baselines, reviewed):
    """Match approved artwork even if a future build renames the sprite.

    Read only sizes and pixel hashes from the shipped snapshot. An external
    rule without a matching pixel lock can never acquire a new target here.
    """
    result = {}
    for atlas, record in (snapshot or {}).items():
        for name, (width, height, digest) in record.get("approved", {}).items():
            group = assignments.get(atlas, {}).get(name)
            known = reviewed.get(atlas, {}).get(name)
            if not group or baselines.get(atlas, {}).get(name) != digest:
                group = known[1] if known and known[0] == digest else None
            if not group:
                continue
            # A clear operation may be one layer of a larger composition.
            # It is only safe in the layout in which it was reviewed.
            if any(rule[2] in ("clear", "preserve", "image") for rule in group):
                continue
            key = ((width, height), digest)
            value = [rule[1:] for rule in group]
            if result.setdefault(key, value) != value:
                result[key] = None
    return result


class RecipeIndex:
    def __init__(self, *sources, approved=None):
        self.whole = {}
        self.regions = {}
        for rows in sources:
            for record in (rows or {}).values():
                if not isinstance(record, dict):
                    continue
                outcome = record.get("outcome") or {}
                if not isinstance(outcome, dict):
                    continue
                unresolved = {entry.get("sprite") for entry in outcome.get("review", [])}
                unresolved.update(outcome.get("waiting", {}))
                for name, value in outcome.get("proofs", {}).items():
                    item = outcome.get("sprites", {}).get(name)
                    if (not item or not isinstance(value, list) or len(value) != 3
                            or not all(type(n) is int and 0 < n <= 2048 for n in value[:2])
                            or not isinstance(value[2], list)):
                        continue
                    digest, rules = item
                    if (not rules or not all(_eligible(rule) for rule in rules)
                            or len(value[2]) != len(rules)):
                        continue
                    size = tuple(value[:2])
                    if name not in unresolved:
                        self._add(self.whole, (size, digest), [rule[1:] for rule in rules])
                    for proof, rule in zip(value[2], rules):
                        if not isinstance(proof, str) or len(proof) != 64:
                            continue
                        # Limit regional searches to the same logical sprite.
                        # A renamed sprite needs an exact full image match.
                        key = (size, name)
                        index = self.regions.setdefault(key, {})
                        self._add(index, (tuple(rule[6]["box"]), proof), rule[1:])
        self.whole.update(approved or {})

    @staticmethod
    def _add(index, key, value):
        # Discard ambiguous pixels irrespective of insertion order.
        if index.setdefault(key, value) != value:
            index[key] = None

    def lookup(self, name, digest, image):
        whole = self.whole.get((image.size, digest))
        if whole:
            return [[name, *deepcopy(rule)] for rule in whole], []
        if (image.size, digest) in self.whole:
            return [], []  # Conflicting full-image recipes invalidate the regions too.
        labels = []
        for (_, proof), tail in self.regions.get((image.size, name), {}).items():
            if tail and _fingerprint(image, [name, *tail]) == proof:
                labels.append(deepcopy(tail[5]))
        return [], labels
