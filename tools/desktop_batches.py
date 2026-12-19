"""Bounded rendering with verified checkpoints and a serial recovery path."""

from concurrent.futures import ProcessPoolExecutor, as_completed
from concurrent.futures.process import BrokenProcessPool
import ctypes
import gc
import hashlib
import json
import os
from pathlib import Path
import tempfile
import time


def render_workers():
    limit = min(4, os.cpu_count() or 1)
    if os.name != "nt":
        return limit
    # MEMORYSTATUSEX has two DWORDs and seven unsigned 64-bit values. Physical
    # free RAM alone does not tell us whether a new process can commit memory.
    class Memory(ctypes.Structure):
        _fields_ = [("size", ctypes.c_uint32), ("load", ctypes.c_uint32),
                    ("physical", ctypes.c_uint64), ("free", ctypes.c_uint64),
                    ("commit", ctypes.c_uint64), ("available", ctypes.c_uint64),
                    ("virtual", ctypes.c_uint64), ("virtual_free", ctypes.c_uint64),
                    ("reserved", ctypes.c_uint64)]
    status = Memory()
    status.size = ctypes.sizeof(status)
    if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
        return 1
    # Leave room for the interpreter, OCR runtime and other desktop apps.
    available = min(status.free, status.available) - 512 * (1024 ** 2)
    return min(limit, max(1, available // (1024 ** 3)))


def atomic_bytes(path, data):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as f:
        temp = Path(f.name)
        try:
            f.write(data)
        except BaseException:
            f.close()
            temp.unlink(missing_ok=True)
            raise
    try:
        for attempt in range(6):
            try:
                temp.replace(path)
                break
            except PermissionError:
                if attempt == 5:
                    raise
                time.sleep(.025 * (2 ** attempt))
    finally:
        temp.unlink(missing_ok=True)


def _digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def memory_error(error):
    # ONNX Runtime, OpenCV, CTranslate2 and NumPy can surface native
    # allocation errors without a Python MemoryError or an errno.
    detail = str(error).lower()
    return (isinstance(error, MemoryError) or any(message in detail for message in
            ("bad allocation", "bad_alloc", "failed to allocate", "unable to allocate",
             "out of memory", "outofmemory", "cannot allocate memory", "not enough memory"))
            or getattr(error, "winerror", None) in (8, 14, 1450, 1455)
            or isinstance(error, OSError) and error.errno == 12
            or ((getattr(error, "returncode", 0) or 0) & 0xffffffff) in (0xc0000017, 0xc000009a, 0xc000012d, 0x8007000e))


def raise_on_memory_error(error):
    if memory_error(error):
        raise MemoryError("Allocation failed while processing a bundle") from error


def _resume(journal, key, root, names, recipes):
    ready = {}
    if not key or not journal.is_file():
        return ready
    if journal.is_symlink():
        raise ValueError("Unexpected checkpoint link")
    with journal.open("rb") as file:
        for line in file:
            try:
                record = json.loads(line)
                if record["key"] != key or not isinstance(record["items"], list):
                    continue
            except (ValueError, KeyError, TypeError):
                continue  # Interrupted final line.
            for item in record["items"]:
                try:
                    name, recipe, scene, result = item
                    if name not in names or recipe != recipes.get(name):
                        continue
                    if (not isinstance(scene, bool) or not isinstance(result, list)
                            or len(result) != (5 if scene else 2) or (scene and result[0] != name)):
                        continue
                    patch = result[1] if scene else result[0]
                    if patch:
                        path = journal.parent / name
                        if (path.is_symlink() or _digest(path) != patch["patchedSha256"] or
                                _digest(root / name) != patch["originalSha256"]):
                            continue
                    ready[name] = (scene, result)
                except (OSError, ValueError, KeyError, IndexError, TypeError):
                    # One missing output must not invalidate the rest of its batch.
                    continue
    return ready


def run_batches(names, build, root, directory, key, workers, automatic):
    """Run every input. Smaller batches affect scheduling only, never matching."""
    journal = directory / "render-progress.jsonl"
    recipes = {name: hashlib.sha256(json.dumps(value, sort_keys=True).encode()).hexdigest()
               for name, value in automatic.items() if value}
    ready = _resume(journal, key, root, set(names), recipes)
    resumed = len(ready)
    retries = 0

    def accept(batch, response):
        scenes, images = response
        results = {row[0]: (True, row) for row in scenes}
        results.update({name: (False, row) for name, row in images.items()})
        if set(results) != set(batch):
            raise RuntimeError("Incomplete render batch")
        if key:
            rows = [(name, recipes.get(name), scene, result) for name, (scene, result) in results.items()]
            data = json.dumps({"key": key, "items": rows}, ensure_ascii=False).encode("utf-8")
            if journal.is_symlink():
                raise ValueError("Unexpected checkpoint link")
            with journal.open("ab") as file:
                file.write(b"\n" + data)
        ready.update(results)
        if key:
            # A child may stop again after a successful restart. Keep the
            # verified translations usable even if no final manifest is written.
            patches = {name: result[1] if scene else result[0] for name, (scene, result) in ready.items()}
            interim = {"patches": {k: v for k, v in patches.items() if v}, "skipped": [], "ocr": {"pending": 1}}
            try:
                atomic_bytes(directory / "partial-atlases.json", json.dumps(interim).encode())
                atomic_bytes(directory / "render-count.txt", f"{len(ready)}/{len(names)}".encode("ascii"))
            except OSError:
                # Only the journal is authoritative for resumption.
                pass

    count = min(workers, max(1, len(names)))
    size = 24
    while len(ready) < len(names):
        remaining = [name for name in names if name not in ready]
        batches = [remaining[i:i + size] for i in range(0, len(remaining), size)]
        try:
            if count > 1:
                with ProcessPoolExecutor(max_workers=count) as pool:
                    jobs = {pool.submit(build, batch): batch for batch in batches}
                    for job in as_completed(jobs):
                        accept(jobs[job], job.result())
            else:
                # No child interpreter or cross-process copies on a tight system.
                deferred = []
                for i, batch in enumerate(batches):
                    try:
                        response = build(batch)
                    except (MemoryError, OSError) as error:
                        if size != 1 or not memory_error(error):
                            raise
                        # A large atlas must not block every smaller one behind it.
                        # Leave it out of the journal until it actually succeeds.
                        deferred.append(batch)
                        continue
                    accept(batch, response)
                    if (i + 1) * size % 24 == 0:
                        gc.collect()
                if deferred:
                    retries += 1
                    gc.collect()
                    for batch in deferred:
                        accept(batch, build(batch))
        except (BrokenProcessPool, MemoryError, OSError) as exc:
            if isinstance(exc, OSError) and not memory_error(exc):
                raise
            if count == 1 and size == 1:
                raise
            count = max(1, count // 2)
            size = max(1, size // 2)
            retries += 1
            gc.collect()
    scenes = [ready[name][1] for name in names if ready[name][0]]
    images = {name: ready[name][1] for name in names if not ready[name][0]}
    return scenes, images, {"resumed": resumed, "retries": retries, "workers": count, "completed": len(ready)}
