"""Incremental, offline OCR for the desktop image builder."""

from collections import Counter
import hashlib
import os
from pathlib import Path
import re
from subprocess import CalledProcessError, SubprocessError, TimeoutExpired
import tempfile
import time

import UnityPy

from atlas_geometry import sprite_objects
from atlas_discovery import PAGE_TYPES, is_search_image
from image_localization import HAN, normalize, plan_isolated_text, plan_regions, render, translations
from image_ocr import ART_NAME, HANGUL_WORD, queue_image, read_json, recognize, write_json


RECENT_SECONDS = 14 * 86400
BATCH_SIZE = 160
RETRY_JOBS = 48
OCR_WORKERS = min(4, os.cpu_count() or 1)


def load_glossary(path, translation_memory):
    base = translations(read_json(path))
    if not translation_memory:
        return base
    memory = {}
    for table in read_json(translation_memory).values():
        for pair in table.values():
            if not isinstance(pair, list) or len(pair) != 2 or not all(isinstance(v, str) for v in pair):
                continue
            source, target = pair
            source, target = normalize(source), target.strip()
            if (not 2 <= len(source) <= 32 or not 1 <= len(target) <= 32 or not HAN.search(target)
                    or re.search(r"[\r\n<>\\{}%]", target)
                    or not all(HANGUL_WORD.fullmatch(word) for word in source.split())):
                continue
            memory[source] = target if source not in memory or memory[source] == target else None
    memory = {key: value for key, value in memory.items() if value}
    memory.update(base)
    return memory


def scan_batch(root, names, assigned, glossary, font, timeout):
    deadline = time.monotonic() + timeout
    outcomes = {name: {"sprites": {}, "review": [], "errors": 0} for name in names}
    with tempfile.TemporaryDirectory(prefix="dnfm-ocr-") as temporary:
        directory = Path(temporary)
        jobs, pending = [], []
        for name in names:
            outcome = outcomes[name]
            try:
                objects = sprite_objects(UnityPy.load(str(root / name)))
                for sprite, obj in objects.items():
                    try:
                        definition = obj.read()
                        # The physical atlas also exposes its local sprites; patch the owning bundle.
                        if definition.m_SpriteAtlas.m_FileID:
                            continue
                        image = definition.image.convert("RGBA")
                        w, h = image.size
                        if w < 28 or h < 14 or w > 2048 or h > 1200 or w < h * .8:
                            continue
                        fingerprint = hashlib.sha256(image.tobytes()).hexdigest()
                        if assigned(name, sprite, fingerprint):
                            continue
                        row = {"size": [w, h], "reviewPriority": bool(ART_NAME.search(sprite))}
                        queue_image(image, row, jobs, directory)
                        pending.append((name, sprite, fingerprint, obj, row))
                    except (ValueError, RuntimeError, OSError, AttributeError, NotImplementedError):
                        outcome["errors"] += 1
            except (ValueError, RuntimeError, OSError, AttributeError, IndexError, NotImplementedError):
                outcome["errors"] += 1
            if len(jobs) >= BATCH_SIZE:
                break
        used = list(outcomes)[:list(outcomes).index(name) + 1]
        if jobs:
            remaining = deadline - time.monotonic()
            if remaining < 3:
                raise TimeoutExpired("local image batch", timeout=timeout)
            recognize(jobs, directory, timeout=remaining, workers=OCR_WORKERS)
        additional = []
        for _, _, _, obj, row in sorted(pending, key=lambda item: not item[4]["reviewPriority"]):
            w, h = row["size"]
            if len(additional) >= RETRY_JOBS or deadline - time.monotonic() <= 4:
                break
            if w < 240 or h < 90 or any(normalize(hit["text"]) in glossary for hit in row.get("hits", [])):
                continue
            try:
                image = obj.read().image.convert("RGBA")
            except (ValueError, RuntimeError, OSError, AttributeError, NotImplementedError):
                continue
            retry = {"size": row["size"], "primary": row}
            for box in ((0, 11 * h // 20, w, 9 * h // 10), (0, 0, w, 3 * h // 5), (0, 2 * h // 5, w, h)):
                queue_image(image, retry, additional, directory, region=box)
        if additional:
            try:
                recognize(additional, directory, timeout=max(1, deadline - time.monotonic()), workers=OCR_WORKERS)
            except (SubprocessError, OSError, ValueError):
                pass  # Use the full-image results if the optional second pass runs out of time.
            else:
                for job in additional:
                    retry = job["row"]
                    primary = retry.pop("primary", None)
                    if primary is not None and retry.get("ocrSucceeded"):
                        for key in ("hits", "regions"):
                            primary.setdefault(key, []).extend(retry.get(key, []))
        for name, sprite, fingerprint, obj, row in pending:
            outcome = outcomes[name]
            if not row.get("ocrSucceeded") or row.get("ocrErrors"):
                outcome["errors"] += 1
                continue
            if not row.get("hits"):
                if row["reviewPriority"] and row["size"][0] >= 240:
                    outcome["review"].append({"sprite": sprite, "reason": "no-korean-detected", "regions": []})
                continue
            try:
                original = obj.read().image.convert("RGBA")
                current = original
                rules = []
                proposals = plan_regions(row, original, glossary)
                if not proposals:
                    isolated = plan_isolated_text(row, original, glossary)
                    if isolated is not None:
                        proposals = [isolated]
                for proposal in proposals:
                    updated = render(current, proposal, font)
                    if updated is not None:
                        current = updated
                        rules.append([sprite, proposal["translation"], "ocr-label", None, "#000000", "#ffffff", proposal])
            except (OSError, ValueError, RuntimeError, AttributeError, NotImplementedError):
                outcome["errors"] += 1
                continue
            if rules:
                outcome["sprites"][sprite] = [fingerprint, rules]
            applied = {rule[6]["source"] for rule in rules}
            unresolved = [{"text": hit["text"], "box": hit["box"]} for hit in row["hits"]
                          if normalize(hit["text"]) not in applied]
            if unresolved:
                outcome["review"].append({"sprite": sprite, "reason": "unresolved-korean", "regions": unresolved})
    return {name: outcomes[name] for name in used}


def scan_new_images(root, names, known_atlases, assigned, font, cache_path, glossary_path, memory_path, extra_terms=None):
    """Return per-atlas rules and an OCR status suitable for the build manifest."""
    try:
        old = read_json(cache_path)
        if not isinstance(old, dict):
            old = {}
    except (ValueError, OSError):
        old = {}
    stamps = {}
    for name in names:
        if not is_search_image(name):
            continue
        stat = (root / name).stat()
        stamps[name] = [stat.st_size, stat.st_mtime_ns, stat.st_ctime_ns]
    latest = max((stamp[1] for stamp in stamps.values()), default=0)
    records = {}
    pending = []
    for name, stamp in stamps.items():
        previous = old.get(name, {})
        if previous.get("stamp") == stamp and previous.get("outcome") is not None:
            records[name] = previous
        elif old or known_atlases.get(name) or PAGE_TYPES.search(name) or latest - stamp[1] <= RECENT_SECONDS * 10**9:
            pending.append(name)
        else:
            records[name] = {"stamp": stamp, "outcome": {}}
    pending.sort(key=lambda name: (not (known_atlases.get(name) or PAGE_TYPES.search(name)), -stamps[name][1], name))
    deadline = time.monotonic() + 65
    failure = ""
    if pending:
        glossary = load_glossary(glossary_path, memory_path)
        glossary.update(extra_terms or {})
        while pending and deadline - time.monotonic() > 10:
            try:
                scanned = scan_batch(root, pending, assigned, glossary, font,
                                     min(27, deadline - time.monotonic()))
            except CalledProcessError as error:
                failure = (error.stderr or b"").decode("utf-8", "replace").strip() or str(error)
                break
            except TimeoutExpired:
                break  # Keep this batch pending for the next changed input set.
            except (SubprocessError, OSError, ValueError) as error:
                failure = str(error)
                break
            for name, outcome in scanned.items():
                records[name] = {"stamp": stamps[name], "outcome": outcome}
            del pending[:len(scanned)]
    for name in pending:
        records[name] = {"stamp": stamps[name], "outcome": None}
    cache_path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=cache_path.parent, suffix=".json", delete=False) as temporary:
        staged = Path(temporary.name)
    try:
        write_json(staged, records)
        staged.replace(cache_path)
    finally:
        staged.unlink(missing_ok=True)
    outcomes = {name: record["outcome"] or {} for name, record in records.items()}
    counts = Counter()
    review_items = {}
    for name, outcome in outcomes.items():
        counts["sprites"] += len(outcome.get("sprites", {}))
        review = outcome.get("review", [])
        if review:
            review_items[name] = review
        counts["review"] += len(review)
        counts["errors"] += outcome.get("errors", 0)
    return {name: value["sprites"] for name, value in outcomes.items() if value.get("sprites")}, {
        **counts, "pending": len(pending), "failure": failure, "reviewItems": review_items,
    }
