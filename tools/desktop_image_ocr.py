"""Incremental, offline OCR for the desktop image builder."""

from collections import Counter
from copy import deepcopy
from concurrent.futures import ThreadPoolExecutor
import gc
import hashlib
import json
import os
from pathlib import Path
import re
import sys
from subprocess import CalledProcessError, SubprocessError, TimeoutExpired
import tempfile
from threading import Lock
import time

import UnityPy

from activity_titles import captions, title_key
from atlas_geometry import bind_local, local_packing, LocalAtlas as _ParsedAtlas, sprite_objects, standalone_textures
from atlas_discovery import PAGE_TYPES, is_search_image
from desktop_batches import atomic_bytes, memory_error, raise_on_memory_error
from desktop_lookup import Lookup
from image_localization import HAN, normalize, plan_isolated_text, plan_regions, render, translations
from image_ocr import ART_NAME, HANGUL_WORD, queue_image, read_json, recognize, write_json
from image_detector import local_detector
from image_patterns import phrase_patterns, productive_actions, productive_parts, templates
from image_reuse import RecipeIndex, evidence
from korean_lines import index_terms, local_reader, plan_lines
from offline_translation import conversational_line
from smart_image_ocr import recognize_batch
from title_variants import recover_titles


RECENT_SECONDS = 14 * 86400
BATCH_SIZE = 160
RETRY_JOBS = 48
OCR_WORKERS = min(4, os.cpu_count() or 1)
REVIEW_VERSION = 1


def sprite_pixels(sprite, atlases):
    # UnityPy keeps every decompressed texture in the serialized file until
    # the entire bundle is freed. A RawImage bundle may hold 1,000+ separate
    # textures, only one of which is needed for this crop. Keep atlas pages
    # shared, and discard old decoded pictures without discarding metadata.
    cache = getattr(getattr(sprite, "assets_file", None), "_cache", None)
    if cache and len(cache) > 6:
        pages = [key for key, value in cache.items() if hasattr(value, "getchannel")]
        for key in pages[:-5]:
            cache.pop(key, None)
    pointer = sprite.m_SpriteAtlas
    if isinstance(pointer, _ParsedAtlas):
        return sprite.image.convert("RGBA")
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


def read_title_sprite(root, name, sprite):
    """Load an original only when two OCR fragments suggest the same heading."""
    try:
        env = UnityPy.load(str(root/name))
        obj = sprite_objects(env).get(sprite)
        if obj is not None:
            definition = obj.read()
            if bind_local(definition, local_packing(env)):
                return sprite_pixels(definition, {})
    except (ValueError, OSError, KeyError, AttributeError, RuntimeError, IndexError, NotImplementedError) as error:
        raise_on_memory_error(error)
    return None


class ImageTerms(dict):
    def __init__(self, memory, curated):
        super().__init__(memory)
        self.update(curated)
        self.lines = index_terms(memory)
        # Image-only terminology never changes scene text or the original OCR pass.
        terms_file = Path(__file__).with_name("config") / "text/image-line-terms.json"
        self.lines.update(index_terms(translations(read_json(terms_file))))
        self.lines.update(index_terms(curated))


def load_glossary(path, translation_memory, *, learn=True):
    if translation_memory and Path(translation_memory).suffix == ".sqlite":
        return Lookup(translation_memory, "image")
    base = translations(read_json(path))
    if not translation_memory:
        return ImageTerms({}, base)
    memory = {}
    tables = read_json(translation_memory)
    for table in tables.values():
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
    terms = ImageTerms(memory, base)
    if not learn:
        return terms
    def pairs():
        return (pair for table in tables.values() for pair in table.values()
                if isinstance(pair, list) and len(pair) == 2 and all(isinstance(t, str) for t in pair))

    terms.patterns = templates(pairs())
    terms.patterns.update(productive_parts(terms.lines))
    terms.patterns.update(phrase_patterns(terms.lines))
    terms.patterns.update(productive_actions(pairs(), terms.lines, terms.patterns))
    return terms


def scan_batch(root, names, assigned, glossary, font, timeout, workers_limit=OCR_WORKERS,
               finish=False, partials=None, checkpoint=None, chunk_limit=None):
    """Limit live pixels even when one atlas alone has thousands of sprites."""
    deadline = time.monotonic() + timeout
    outcomes = {}
    partials = partials or {}
    cap = max(1, BATCH_SIZE // (4 if workers_limit == 1 else 2))
    if chunk_limit:
        cap = min(cap, chunk_limit)
    with tempfile.TemporaryDirectory(prefix="dnfm-ocr-") as temporary, ThreadPoolExecutor(max_workers=workers_limit) as workers:
        directory = Path(temporary)
        queued = []
        pixels = 0

        def prepare_image(image, row, prefix):
            if getattr(glossary, "models", None):
                return []
            variants = []
            queue_image(image, row, variants, directory, id_prefix=prefix)
            return variants

        def flush():
            nonlocal pixels
            jobs, pending = [], []
            for name, future, sprite, fingerprint, image, row in queued:
                try:
                    jobs.extend(future.result())
                    pending.append((name, sprite, fingerprint, image, row))
                except (ValueError, RuntimeError, OSError, AttributeError, NotImplementedError) as error:
                    raise_on_memory_error(error)
                    outcomes[name]["errors"] += 1
            queued.clear()
            pixels = 0
            if pending:
                end = time.monotonic() + timeout if finish else deadline
                _recognize_batch(jobs, pending, directory, outcomes, glossary, font, end, workers_limit)

        for name in names:
            saved = deepcopy(partials.get(name, {}))
            outcome = outcomes[name] = saved.get("data", {"sprites": {}, "review": [], "errors": 0})
            retry_only = outcome.get("retryOnly")
            recheck = {entry["sprite"] for entry in saved.get("recheck", [])}
            if (retry_only or recheck) and not getattr(glossary, "models", None):
                continue
            atlases = {}
            try:
                env = UnityPy.load(str(root / name))
                objects = sprite_objects(env)
                standalone = not objects
                if standalone:
                    objects = standalone_textures(env)
                packing = None
            except (ValueError, RuntimeError, OSError, AttributeError, IndexError, NotImplementedError) as error:
                raise_on_memory_error(error)
                outcome["errors"] += 1
                continue
            for index, (sprite, obj) in enumerate(objects.items()):
                if index < saved.get("next", 0):
                    continue
                if recheck and sprite not in recheck:
                    continue
                if retry_only and sprite not in outcome.get("waiting", {}):
                    continue
                try:
                    definition = obj.read()
                    if hasattr(definition, "m_Rect"):
                        rect = definition.m_Rect
                        if (rect.width < 22 or rect.height < 11 or rect.width > 2048 or
                                rect.height > 2048 or rect.width < rect.height * .45):
                            continue
                    if standalone and max(definition.m_Width, definition.m_Height) > 2048:
                        continue
                    if not standalone and definition.m_SpriteAtlas.m_FileID:
                        if packing is None:
                            packing = local_packing(env)
                        if not bind_local(definition, packing):
                            continue
                    image = definition.image.convert("RGBA") if standalone else sprite_pixels(definition, atlases)
                    w, h = image.size
                    if w < 22 or h < 11 or w > 2048 or h > 2048 or w < h * .45:
                        continue
                    fingerprint = hashlib.sha256(image.tobytes()).hexdigest()
                    if assigned(name, sprite, fingerprint):
                        continue
                    row = {"size": [w, h], "reviewPriority": bool(ART_NAME.search(sprite))}
                    if retry_only:
                        digest, items = outcome["waiting"][sprite]
                        if digest != fingerprint:
                            raise ValueError("Source changed during a model retry")
                        row["waiting"] = items
                    elif getattr(glossary, "reuse", None):
                        exact, retained = glossary.reuse.lookup(sprite, fingerprint, image)
                        if standalone and any(rule[2] != "ocr-label" for rule in exact):
                            exact = []
                        if exact:
                            outcome["sprites"][sprite] = [fingerprint, exact]
                            if proof := evidence(image, exact):
                                outcome.setdefault("proofs", {})[sprite] = proof
                            outcome["reusedSprites"] = outcome.get("reusedSprites", 0) + 1
                            continue
                        if retained:
                            row["retained"] = retained
                    prefix = f"{len(outcomes)}-{index}-"
                    future = workers.submit(prepare_image, image, row, prefix)
                    queued.append((name, future, sprite, fingerprint, image, row))
                    pixels += w * h
                except (ValueError, RuntimeError, OSError, AttributeError, IndexError, NotImplementedError) as error:
                    raise_on_memory_error(error)
                    outcome["errors"] += 1
                if len(queued) >= cap or pixels >= (1_500_000 if workers_limit == 1 else 4_000_000):
                    flush()
                    if checkpoint:
                        checkpoint(name, index + 1, outcome)
                    if not finish and time.monotonic() >= deadline:
                        raise TimeoutExpired("OCR time slice", timeout)
            if len(queued) >= max(1, cap // 2) or len(outcomes) >= 24:
                break
        flush()
    for outcome in outcomes.values():
        if outcome.pop("retryOnly", False) and not outcome.get("waiting"):
            outcome.pop("waiting", None)
            outcome.pop("modelRetry", None)
    return outcomes


def _recognize_batch(jobs, pending, directory, outcomes, glossary, font, deadline, workers_limit):
    if getattr(glossary, "models", None):
        recognize_batch(pending, outcomes, glossary, font)
        return
    if jobs:
        recognize(jobs, directory, timeout=max(1, deadline - time.monotonic()), workers=workers_limit)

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
            recognize(additional, directory, timeout=max(1, deadline - time.monotonic()), workers=workers_limit)
        except (SubprocessError, OSError, ValueError):
            pass  # Use the full-image results if the optional second pass runs out of time.
        else:
            for job in additional:
                retry = job["row"]
                primary = retry.pop("primary", None)
                if primary is not None and retry.get("ocrSucceeded"):
                    for key in ("hits", "regions"):
                        primary.setdefault(key, []).extend(retry.get(key, []))
    secondary = local_reader() if pending and hasattr(glossary, "lines") else None
    for name, sprite, fingerprint, original, row in pending:
        outcome = outcomes[name]
        if not row.get("ocrSucceeded") or row.get("ocrErrors"):
            outcome["errors"] += 1
            continue
        if not row.get("hits") and not row["reviewPriority"]:
            continue
        try:
            current = original
            rules = []
            proposals = plan_regions(row, original, glossary) if row.get("hits") else []
            if not proposals and row.get("hits"):
                isolated = plan_isolated_text(row, original, glossary)
                if isolated is not None:
                    proposals = [isolated]
            if not proposals and secondary is not None:
                try:
                    missing = set()
                    proposals = plan_lines(row, original, glossary.lines, secondary, deadline, missing)
                    if missing and not proposals:
                        outcome.setdefault("missingTerms", []).extend(sorted(missing))
                except Exception as exc:
                    raise_on_memory_error(exc)
                    outcome["errors"] += 1
                    print(f"Secondary OCR failed: {exc}", file=sys.stderr)
                    secondary = None
                for proposal in proposals:
                    proposal["engine"] = "korean-line"
            for proposal in proposals:
                updated = render(current, proposal, font)
                if updated is None:
                    if proposal.get("stacked"):
                        rules.clear()  # Do not mix Chinese and Korean on a two-row label.
                        break
                    continue
                current = updated
                rules.append([sprite, proposal["translation"], "ocr-label", None, "#000000", "#ffffff", proposal])
        except (OSError, ValueError, RuntimeError, AttributeError, NotImplementedError) as error:
            raise_on_memory_error(error)
            outcome["errors"] += 1
            continue
        if rules:
            outcome["sprites"][sprite] = [fingerprint, rules]
        elif not row.get("hits") and row["reviewPriority"] and row["size"][0] >= 240:
            outcome["review"].append({"sprite": sprite, "reason": "no-korean-detected", "regions": []})
        applied = {rule[6]["source"] for rule in rules}
        corrected = [rule[6]["box"] for rule in rules if rule[6].get("engine") == "korean-line"]
        unresolved = [{"text": hit["text"], "box": hit["box"]} for hit in row.get("hits", [])
                      if normalize(hit["text"]) not in applied and
                      not any(left <= hit["box"][0] and top <= hit["box"][1] and
                              right >= hit["box"][2] and bottom >= hit["box"][3]
                              for left, top, right, bottom in corrected)]
        if unresolved:
            outcome["review"].append({"sprite": sprite, "reason": "unresolved-korean", "regions": unresolved})


def _valid_record(record):
    """Drop only an interrupted or malformed cache entry, never adjacent work."""
    if not isinstance(record, dict) or not isinstance(record.get("stamp"), list) or len(record["stamp"]) != 3:
        return False
    value = record.get("outcome")
    if value is None:
        if "resume" not in record:
            return True
        resume = record["resume"]
        if (not isinstance(resume, dict) or type(resume.get("next")) is not int or
                resume["next"] < 0):
            return False
        value = resume.get("data")
    if not isinstance(value, dict):
        return False
    for state in (record.get("resume") or {}, value):
        if not isinstance(state, dict):
            return False
        if "recheck" in state and (not isinstance(state["recheck"], list) or not state["recheck"]
                or not all(isinstance(row, dict) and isinstance(row.get("sprite"), str)
                           for row in state["recheck"])):
            return False
    if not all(isinstance(value.get(k, {}), dict) for k in ("sprites", "proofs", "waiting")):
        return False
    for pending in value.get("waiting", {}).values():
        if (not isinstance(pending, list) or len(pending) != 2 or not isinstance(pending[0], str)
                or not isinstance(pending[1], list) or not pending[1]):
            return False
        for plan in pending[1]:
            if (not isinstance(plan, dict) or not isinstance(plan.get("source"), str)
                    or not isinstance(plan.get("box"), list) or len(plan["box"]) != 4
                    or plan.get("translation", "") is not None):
                return False
    if (not isinstance(value.get("review", []), list)
            or not all(isinstance(row, dict) for row in value.get("review", []))
            or not isinstance(value.get("missingTerms", []), list)
            or not all(isinstance(word, str) for word in value.get("missingTerms", []))):
        return False
    for field in ("errors", "reusedSprites", "reusedRegions", "verifiedLabels", "redrawnLabels", "residualLabels",
                  "resizedTitles"):
        if type(value.get(field, 0)) is not int or value.get(field, 0) < 0:
            return False
    for pair in value.get("sprites", {}).values():
        if (not isinstance(pair, list) or len(pair) != 2 or not isinstance(pair[0], str)
                or not isinstance(pair[1], list)):
            return False
        for rule in pair[1]:
            if (not isinstance(rule, list) or len(rule) < 6
                    or (len(rule) > 6 and not isinstance(rule[6], dict))):
                return False
    return True


def _needs_retry(data):
    return bool(data and (data.get("modelRetry") or data.get("scanRetry")))


def _review_resume(data, titles):
    """Reopen only old misses that the new phrase recognizer can handle.

    Review text is a scheduling hint. Re-read the original pixels through
    normal detection and translation checks, never paint from those hints.
    """
    if data.get("reviewVersion") == REVIEW_VERSION or not data.get("review"):
        return None
    sprites = data.get("sprites", {})
    by_sprite = {}
    for row in data["review"]:
        name = row.get("sprite")
        if (not isinstance(name, str) or name in sprites or
                row.get("reason") not in ("unresolved-korean", "ambiguous-model-output") or
                not isinstance(row.get("regions"), list)):
            continue
        by_sprite.setdefault(name, []).extend(
            region["text"] for region in row["regions"]
            if isinstance(region, dict) and isinstance(region.get("text"), str))
    wanted = set()
    for name, lines in by_sprite.items():
        if any(map(conversational_line, lines)):
            wanted.add(name)
        elif 2 <= len(lines) <= 4 and (conversational_line(" ".join(lines)) or
                                       any(title_key(line) in titles for line in lines)):
            wanted.add(name)
    if not wanted:
        return None
    recheck, keep = [], []
    for row in data["review"]:
        (recheck if row.get("sprite") in wanted else keep).append(row)
    return {"next": 0, "recheck": recheck, "data": {**data, "sprites": sprites, "errors": 0, "review": keep}}


def _finish_scan(data, previous):
    """Retry a failed read once. Stable unsupported formats remain in the audit."""
    if data.get("errors"):
        if not previous.get("scanRetry"):
            data["scanRetry"] = True
        # A second failure on a different sprite must not drop earlier
        # successful work. The caller has already compared the file digest.
        for key, pair in previous.get("sprites", {}).items():
            if key not in data.get("sprites", {}):
                data.setdefault("sprites", {})[key] = pair
                if key in previous.get("proofs", {}):
                    data.setdefault("proofs", {})[key] = previous["proofs"][key]


def scan_new_images(root, names, known_atlases, assigned, font, cache_path, glossary_path, memory_path,
                    extra_terms=None, rendering=None, serial=False, finish=False, defer=False,
                    translator=None, snapshot=None, approved=None, progress_path=None):
    """Return per-atlas rules and an OCR status suitable for the build manifest."""
    try:
        old = read_json(cache_path)
        if not isinstance(old, dict):
            old = {}
    except (ValueError, OSError):
        old = {}
    cache_path.parent.mkdir(parents=True, exist_ok=True)
    progress = cache_path.with_suffix(".progress.jsonl")
    if progress.is_symlink():
        raise ValueError("Unexpected OCR checkpoint link")
    if progress.is_file():
        with progress.open("rb") as stream:
            for line in stream:
                try:
                    rows = json.loads(line)
                    if isinstance(rows, dict):
                        old.update({k: v for k, v in rows.items() if _valid_record(v)})
                except ValueError:
                    continue
    old = {k: v for k, v in old.items() if _valid_record(v)}
    stamps = {}
    for name in names:
        if not is_search_image(name):
            continue
        stat = (root / name).stat()
        # On Windows an updater can preserve creation time, last-write time
        # and byte count while replacing a label. Check the actual file once.
        stamps[name] = [stat.st_size, stat.st_mtime_ns, _file_hash(root / name)]
    latest = max((stamp[1] for stamp in stamps.values()), default=0)
    records = {}
    partials = {}
    pending = []
    priority = set()
    changed_inputs = set()
    titles = {title_key(text) for text in captions()} if translator else set()
    titles.update(title_key(text) for text in getattr(translator, "titles", ()) if len(title_key(text)) >= 4)
    for name, stamp in stamps.items():
        previous = old.get(name, {})
        recent = latest - stamp[1] <= RECENT_SECONDS * 10**9
        same = previous.get("stamp", [None])[-1:] == stamp[-1:]
        cached = None
        if same:
            # A local checkpoint or model retry supersedes the shipped seed.
            if not _needs_retry(previous.get("outcome")):
                cached = previous.get("outcome")
            elif previous["outcome"].get("recheck"):
                # A read or heading-model failure needs fresh pixels, but
                # must never turn a selective retry into a full atlas scan.
                data = dict(previous["outcome"])
                retry = data.pop("recheck")
                selected = {row["sprite"] for row in retry}
                data["review"] = [row for row in data.get("review", []) if row.get("sprite") not in selected]
                for key in ("modelRetry", "retryDetection", "scanRetry", "waiting", "reviewVersion"):
                    data.pop(key, None)
                partials[name] = {"next": 0, "recheck": retry, "data": dict(data, errors=0)}
        elif snapshot and (prebuilt := snapshot.get(name)) and prebuilt["size"] == stamp[0] and (
                stamp[-1] == prebuilt["sha256"]):
            cached = prebuilt["outcome"]
        if cached is not None:
            resume = _review_resume(cached, titles) if translator else None
            if not resume:
                records[name] = {"stamp": stamp, "outcome": cached}
                continue
            partials[name] = resume
        if translator or old or known_atlases.get(name) or PAGE_TYPES.search(name) or recent:
            pending.append(name)
            if same and previous.get("outcome") is None and previous.get("resume"):
                partials[name] = previous["resume"]
            changed = bool(old or snapshot) and not same and cached is None
            if changed:
                changed_inputs.add(name)
            if rendering is None or changed or name in partials or previous.get("priority") or (not old and (known_atlases.get(name) or recent)):
                priority.add(name)
        else:
            records[name] = {"stamp": stamp, "outcome": {}}
    pending.sort(key=lambda name: (name not in changed_inputs, "event" not in name,
                                  not (known_atlases.get(name) or PAGE_TYPES.search(name)), -stamps[name][1], name))
    deadline = time.monotonic() + 65
    failure = ""
    progress_lock = Lock()
    if pending and not defer:
        done = len(records)
        last_report = None

        def report(cursor=0):
            nonlocal last_report
            if progress_path is None:
                return
            now = time.monotonic()
            if last_report is not None and now-last_report < .5 and done < len(stamps):
                return
            try:
                atomic_bytes(progress_path, f"{done}/{len(stamps)}/{cursor}".encode("ascii"))
                last_report = now
            except OSError:
                pass  # The journal, not the cosmetic counter, controls resume.

        report()
        glossary = load_glossary(glossary_path, memory_path)
        glossary.update(extra_terms or {})
        if not hasattr(glossary, "overrides"):
            glossary.overrides = extra_terms or {}
        glossary.lines.update(index_terms(extra_terms or {}))
        glossary.reuse = RecipeIndex(snapshot, old, approved=approved)
        if translator:
            try:
                reader = local_reader()
                detector = local_detector()
                if reader and detector:
                    glossary.models = (detector, reader, translator)
                    for name in pending:
                        previous = old.get(name, {})
                        data = previous.get("outcome") or {}
                        if (name not in partials and data.get("waiting") and data.get("modelRetry")
                                and not data.get("errors") and not data.get("retryDetection")
                                and previous["stamp"][-1] == stamps[name][-1]):
                            # Recover only the already read boxes in the same
                            # source. Other sprites do not need another OCR pass.
                            partials[name] = {"next": 0, "data": {**data, "retryOnly": True}}
            except Exception as exc:
                raise_on_memory_error(exc)
                print(f"Local detector unavailable, using Windows OCR: {exc}", file=sys.stderr)

        def save_partial(name, index, outcome):
            saved = {**partials.get(name, {}), "next": index, "data": deepcopy(outcome)}
            record = {name: {"stamp": stamps[name], "outcome": None, "priority": True, "resume": saved}}
            with progress_lock, progress.open("ab") as output:
                output.write(b"\n" + json.dumps(record, ensure_ascii=False).encode("utf-8"))
                partials[name] = saved
                report(index)

        def scan_queue(queue, *, backfill=False):
            nonlocal done
            found = {}
            # scan_batch processes at most 24 atlases. Back off from the
            # actual batch size, not the number of entries left on disk.
            limit = min(8 if serial else 24, len(queue))
            lanes = 1 if serial else OCR_WORKERS
            chunk = max(1, BATCH_SIZE // (4 if serial else 2))
            blocked = 0
            while queue and (finish or deadline - time.monotonic() > 10):
                if backfill and not rendering():
                    break
                try:
                    budget = 90 if finish else deadline - time.monotonic()
                    scanned = scan_batch(root, queue[:limit], assigned, glossary, font, budget, lanes,
                                         finish, partials, save_partial, chunk)
                except (MemoryError, OSError, CalledProcessError) as error:
                    if not memory_error(error):
                        if isinstance(error, CalledProcessError):
                            return found, (error.stderr or b"").decode("utf-8", "replace").strip() or str(error)
                        return found, str(error)
                    if chunk == 1 and limit == 1 and lanes == 1:
                        # Retain this atlas and its sprite cursor for a later
                        # pass, but still scan smaller atlases in this pass.
                        blocked += 1
                        if blocked >= 3 or len(queue) == 1:
                            return found, "OCR memory exhausted; batch saved for retry"
                        queue = queue[1:]
                    limit, lanes, chunk = max(1, limit // 2), 1, max(1, chunk // 2)
                    gc.collect()
                    continue
                except TimeoutExpired:
                    if finish and (limit > 1 or chunk > 1):
                        limit, lanes, chunk = max(1, limit // 2), 1, max(1, chunk // 2)
                        continue
                    break
                except (SubprocessError, ValueError) as error:
                    return found, str(error)
                if not scanned:
                    break
                blocked = 0
                for name, data in scanned.items():
                    if retry := partials.get(name, {}).get("recheck"):
                        # If detection failed or returned nothing, retain the
                        # original review entry for a future recognizer.
                        updated = set(data.get("sprites", {})) | set(data.get("waiting", {}))
                        updated.update(row["sprite"] for row in data.get("review", []) if "sprite" in row)
                        data.setdefault("review", []).extend(row for row in retry if row["sprite"] not in updated)
                    if data.get("review") and getattr(glossary, "models", None):
                        data["reviewVersion"] = REVIEW_VERSION
                    previous = old.get(name, {})
                    prior = previous.get("outcome") if previous.get("stamp", [])[-1:] == stamps[name][-1:] else None
                    _finish_scan(data, prior or {})
                    if retry and (data.get("scanRetry") or data.get("retryDetection")):
                        data["recheck"] = retry
                checkpoint = {name: {"stamp": stamps[name], "outcome": data} for name, data in scanned.items()}
                with progress_lock, progress.open("ab") as output:
                    output.write(b"\n" + json.dumps(checkpoint, ensure_ascii=False).encode("utf-8"))
                    done += len(scanned)
                    report()
                found.update(scanned)
                queue = queue[len(scanned):]
                if serial:
                    gc.collect()
            return found, ""

        # A large atlas can contain thousands of variants. Give the largest
        # its own lane so it cannot block all the smaller event atlases.
        current = [name for name in pending if name in priority]
        backlog = [name for name in pending if name not in priority]
        if not serial and len(current) > 2 and (os.cpu_count() or 1) >= 8:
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
        refreshed = set()
        for scanned, error in batches:
            failure = failure or error
            for name, outcome in scanned.items():
                records[name] = {"stamp": stamps[name], "outcome": outcome}
                refreshed.add(name)
        if refreshed and not failure:
            try:
                recover_titles(records, sorted(refreshed),
                               lambda name, sprite: read_title_sprite(root, name, sprite), font)
            except (ValueError, OSError, KeyError, AttributeError, RuntimeError, IndexError, NotImplementedError) as error:
                raise_on_memory_error(error)
                print(f"Could not compare alternate title sizes: {error}", file=sys.stderr)
        pending = [name for name in pending if name not in records]
    for name in pending:
        records[name] = {"stamp": stamps[name], "outcome": None, "priority": name in priority}
        if name in partials:
            records[name]["resume"] = partials[name]
        elif old.get(name, {}).get("stamp", [])[-1:] == stamps[name][-1:] and _needs_retry(old[name].get("outcome")):
            # A deferred retry must keep translations that already succeeded.
            records[name] = old[name]
    with tempfile.NamedTemporaryFile(dir=cache_path.parent, suffix=".json", delete=False) as temporary:
        staged = Path(temporary.name)
    try:
        write_json(staged, records)
        staged.replace(cache_path)
        progress.unlink(missing_ok=True)
    finally:
        staged.unlink(missing_ok=True)
    outcomes = {name: record["outcome"] or record.get("resume", {}).get("data", {})
                for name, record in records.items()}
    counts = Counter()
    review_items = {}
    missing_terms = set()
    for name, outcome in outcomes.items():
        missing_terms.update(outcome.get("missingTerms", []))
        counts["sprites"] += len(outcome.get("sprites", {}))
        for metric in ("reusedSprites", "reusedRegions", "verifiedLabels", "redrawnLabels", "residualLabels", "resizedTitles"):
            counts[metric] += outcome.get(metric, 0)
        counts["waitingLabels"] += sum(len(plans) for _, plans in outcome.get("waiting", {}).values())
        counts["secondarySprites"] += sum(
            any(len(rule)>6 and rule[6].get("engine") == "korean-line" for rule in rules)
            for _, rules in outcome.get("sprites", {}).values())
        review = outcome.get("review", [])
        if review:
            review_items[name] = review
        counts["review"] += len(review)
        counts["errors"] += outcome.get("errors", 0)
    waiting = set(pending)
    retry = sum(_needs_retry(outcome) for name, outcome in outcomes.items() if name not in waiting)
    counts["modelLabels"] = sum(len(rule)>6 and rule[6].get("engine") == "detector-model"
                                 for value in outcomes.values() for _, rules in value.get("sprites", {}).values()
                                 for rule in rules)
    return {name: value["sprites"] for name, value in outcomes.items() if value.get("sprites")}, {
        **counts, "pending": len(pending)+retry, "failure": failure or (translator.failure if translator else ""),
        "reviewItems": review_items,
        "missingTerms": sorted(missing_terms),
    }


def _file_hash(file):
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()
