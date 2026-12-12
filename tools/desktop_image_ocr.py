"""Incremental, offline OCR for the desktop image builder."""

from collections import Counter
from concurrent.futures import ThreadPoolExecutor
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


class _ParsedAtlas:
    """Local, read-only stand-in for UnityPy's repeatedly parsed atlas pointer."""
    def __init__(self, atlas):
        self.atlas = atlas

    def deref_parse_as_object(self):
        return self.atlas


def sprite_pixels(sprite, atlases):
    pointer = sprite.m_SpriteAtlas
    # Unity also stores tag-only links. Follow UnityPy's first matching local
    # SpriteAtlas in that case, once per serialized file and tag.
    if pointer:
        key = (id(sprite.assets_file), pointer.m_FileID, pointer.m_PathID)
        if key not in atlases:
            atlases[key] = _ParsedAtlas(pointer.deref_parse_as_object())
    elif sprite.m_AtlasTags:
        tag = sprite.m_AtlasTags[0]
        key = (id(sprite.assets_file), tag)
        if key not in atlases:
            atlases[key] = next((_ParsedAtlas(obj.parse_as_object()) for obj in sprite.assets_file.objects.values()
                                 if obj.type.name == "SpriteAtlas" and obj.peek_name() == tag), None)
    else:
        return sprite.image.convert("RGBA")
    if atlases[key] is not None:
        # This freshly decoded sprite belongs to the reader thread only. Keep
        # UnityPy's packing, mesh masks and rotation handling unchanged.
        sprite.m_SpriteAtlas = atlases[key]
        try:
            return sprite.image.convert("RGBA")
        finally:
            sprite.m_SpriteAtlas = pointer
    return sprite.image.convert("RGBA")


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
    outcomes = {}
    with tempfile.TemporaryDirectory(prefix="dnfm-ocr-") as temporary, ThreadPoolExecutor(max_workers=OCR_WORKERS) as workers:
        directory = Path(temporary)
        jobs, pending = [], []

        def prepare_image(image, row, prefix):
            variants = []
            queue_image(image, row, variants, directory, id_prefix=prefix)
            return variants

        for name in names:
            outcome = outcomes[name] = {"sprites": {}, "review": [], "errors": 0}
            queued = []
            try:
                atlases = {}
                objects = sprite_objects(UnityPy.load(str(root / name)))
                for sprite, obj in objects.items():
                    try:
                        definition = obj.read()
                        # Unity objects share the bundle reader. Decode on this thread;
                        # each task receives independent pixels for resizing and PNG encoding.
                        if definition.m_SpriteAtlas.m_FileID:
                            continue
                        image = sprite_pixels(definition, atlases)
                        w, h = image.size
                        if w < 28 or h < 14 or w > 2048 or h > 1200 or w < h * .8:
                            continue
                        fingerprint = hashlib.sha256(image.tobytes()).hexdigest()
                        if assigned(name, sprite, fingerprint):
                            continue
                        row = {"size": [w, h], "reviewPriority": bool(ART_NAME.search(sprite))}
                        prefix = f"{len(outcomes)}-{len(queued)}-"
                        future = workers.submit(prepare_image, image, row, prefix)
                        queued.append((future, sprite, fingerprint, image, row))
                    except (ValueError, RuntimeError, OSError, AttributeError, NotImplementedError):
                        outcome["errors"] += 1
            except (ValueError, RuntimeError, OSError, AttributeError, IndexError, NotImplementedError):
                outcome["errors"] += 1
            for future, sprite, fingerprint, image, row in queued:
                try:
                    jobs.extend(future.result())
                    pending.append((name, sprite, fingerprint, image, row))
                except (ValueError, RuntimeError, OSError, AttributeError, NotImplementedError):
                    outcome["errors"] += 1
            if len(jobs) >= BATCH_SIZE:
                break
        if jobs:
            recognize(jobs, directory, timeout=max(1, deadline - time.monotonic()), workers=OCR_WORKERS)

        additional = []
        for _, _, _, image, row in sorted(pending, key=lambda item: not item[4]["reviewPriority"]):
            w, h = row["size"]
            if len(additional) >= RETRY_JOBS or deadline - time.monotonic() <= 4:
                break
            if w < 240 or h < 90 or any(normalize(hit["text"]) in glossary for hit in row.get("hits", [])):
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
        for name, sprite, fingerprint, original, row in pending:
            outcome = outcomes[name]
            if not row.get("ocrSucceeded") or row.get("ocrErrors"):
                outcome["errors"] += 1
                continue
            if not row.get("hits"):
                if row["reviewPriority"] and row["size"][0] >= 240:
                    outcome["review"].append({"sprite": sprite, "reason": "no-korean-detected", "regions": []})
                continue
            try:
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
    return outcomes


def scan_new_images(root, names, known_atlases, assigned, font, cache_path, glossary_path, memory_path,
                    extra_terms=None, rendering=None):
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
    priority = set()
    for name, stamp in stamps.items():
        previous = old.get(name, {})
        recent = latest - stamp[1] <= RECENT_SECONDS * 10**9
        if previous.get("stamp") == stamp and previous.get("outcome") is not None:
            records[name] = previous
        elif old or known_atlases.get(name) or PAGE_TYPES.search(name) or recent:
            pending.append(name)
            changed = old and previous.get("stamp") != stamp
            if rendering is None or changed or previous.get("priority") or (not old and (known_atlases.get(name) or recent)):
                priority.add(name)
        else:
            records[name] = {"stamp": stamp, "outcome": {}}
    pending.sort(key=lambda name: (not (known_atlases.get(name) or PAGE_TYPES.search(name)), -stamps[name][1], name))
    deadline = time.monotonic() + 65
    failure = ""
    if pending:
        glossary = load_glossary(glossary_path, memory_path)
        glossary.update(extra_terms or {})

        def scan_queue(queue, *, backfill=False):
            found = {}
            while queue and deadline - time.monotonic() > 10:
                if backfill and not rendering():
                    break
                try:
                    scanned = scan_batch(root, queue, assigned, glossary, font, deadline - time.monotonic())
                except CalledProcessError as error:
                    return found, (error.stderr or b"").decode("utf-8", "replace").strip() or str(error)
                except TimeoutExpired:
                    break
                except (SubprocessError, OSError, ValueError) as error:
                    return found, str(error)
                found.update(scanned)
                queue = queue[len(scanned):]
            return found, ""

        # A large atlas can contain thousands of variants. Give the largest
        # its own lane so it cannot block all the smaller event atlases.
        current = [name for name in pending if name in priority]
        backlog = [name for name in pending if name not in priority]
        if len(current) > 2 and (os.cpu_count() or 1) >= 8:
            largest = max(current, key=lambda name: stamps[name][0])
            current.remove(largest)
            with ThreadPoolExecutor(max_workers=1) as worker:
                large = worker.submit(scan_queue, [largest])
                batches = [scan_queue(current), large.result()]
        else:
            batches = [scan_queue(current)]
        # Previously unseen historic pages can use spare rendering time. Never
        # mark deferred work as scanned, or delay a changed atlas behind it.
        if backlog and not any(error for _, error in batches):
            batches.append(scan_queue(backlog, backfill=True))
        for scanned, error in batches:
            failure = failure or error
            for name, outcome in scanned.items():
                records[name] = {"stamp": stamps[name], "outcome": outcome}
        pending = [name for name in pending if name not in records]
    for name in pending:
        records[name] = {"stamp": stamps[name], "outcome": None, "priority": name in priority}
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
