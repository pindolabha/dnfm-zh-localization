"""Validate a publisher's OCR cache against original bundles and add reuse proofs.

Players never run this command. Their own incremental cache is sufficient
after an update. The shipped seed only saves work on the first installation.
"""
import argparse
from copy import deepcopy
import gc
import hashlib
import json
from pathlib import Path

import UnityPy

from atlas_discovery import is_search_image
from atlas_geometry import bind_local, local_packing, sprite_objects, standalone_textures
from desktop_batches import atomic_bytes
from desktop_image_ocr import sprite_pixels
from image_reuse import RecipeIndex, evidence


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def identity(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def verified_record(path, record, baseline, reviewed):
    """Reject stale or incomplete entries instead of pinning them in a release."""
    if not isinstance(record, dict):
        raise ValueError(f"Invalid record: {path.name}")
    stamp = record.get("stamp") or []
    expected = stamp[-1] if len(stamp) == 3 else record.get("sha256")
    size = path.stat().st_size
    if (stamp[0] if stamp else record.get("size")) != size or identity(path) != expected:
        raise ValueError(f"Bundle has changed: {path.name}")
    outcome = record.get("outcome")
    if (not isinstance(outcome, dict) or record.get("resume") or
            any(outcome.get(field) for field in ("errors", "modelRetry", "scanRetry", "waiting",
                                                  "retryOnly", "retryDetection", "modelUnavailable", "failure"))):
        raise ValueError(f"Incomplete scan: {path.name}")
    data = {k: deepcopy(outcome[k]) for k in ("sprites", "review", "missingTerms") if outcome.get(k)}
    result = {"size": size, "sha256": expected, "outcome": data}
    automatic = data.get("sprites", {})
    if not (automatic or baseline or reviewed):
        return result
    env = UnityPy.load(str(path))
    sprites, packing, atlases = sprite_objects(env), local_packing(env), {}
    standalone = {} if sprites else standalone_textures(env)
    for name in sorted(set(automatic) | set(baseline) | set(reviewed)):
        image = None
        if name in sprites:
            sprite = sprites[name].read()
            if bind_local(sprite, packing):
                image = sprite_pixels(sprite, atlases)
        elif name in standalone:
            image = standalone[name].read().image.convert("RGBA")
        if image is None:
            if name in automatic:
                raise ValueError(f"Missing sprite: {path.name}/{name}")
            continue
        digest = hashlib.sha256(image.tobytes()).hexdigest()
        if baseline.get(name) == digest or (name in reviewed and reviewed[name][0] == digest):
            result.setdefault("approved", {})[name] = [*image.size, digest]
        if name in automatic:
            original, rules = automatic[name]
            if digest != original or not rules or any(row[0] != name for row in rules):
                raise ValueError(f"Sprite has changed: {path.name}/{name}")
            if proof := evidence(image, rules):
                data.setdefault("proofs", {})[name] = proof
    return result


def build(game, source, output):
    root = (game / "DNFM_Data/StreamingAssets/bundles").resolve()
    if not root.is_dir() or output.resolve().is_relative_to(game.resolve()):
        raise ValueError("Expected original game directory and a separate output path")
    config = Path(__file__).resolve().parent / "config/atlas"
    baseline = read(config/"activity-atlas-pixels.json")
    reviewed = read(config/"reviewed-sprites.json")
    records = read(source)
    if not isinstance(records, dict) or not records:
        raise ValueError("No OCR records")
    snapshot = {}
    for name, record in sorted(records.items()):
        if (name != Path(name).name or not name.endswith(".npk") or not is_search_image(name)
                or (root/name).is_symlink()):
            raise ValueError(f"Unexpected image name: {name}")
        snapshot[name] = verified_record(root/name, record, baseline.get(name, {}), reviewed.get(name, {}))
        if len(snapshot) % 48 == 0:
            gc.collect()
    index = RecipeIndex(snapshot)
    entries = [json.dumps({key: value}, ensure_ascii=False, separators=(",", ":"))[1:-1]
               for key, value in snapshot.items()]
    output.parent.mkdir(parents=True, exist_ok=True)
    atomic_bytes(output, ("{\n" + ",\n".join(entries) + "\n}\n").encode("utf8"))
    print("Inputs", len(snapshot), "approved", sum(len(x.get("approved", {})) for x in snapshot.values()),
          "unique", sum(bool(rules) for rules in index.whole.values()),
          "conflicts", sum(not rules for rules in index.whole.values()))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    parser.add_argument("source", type=Path, help="Complete OCR cache or previously reviewed snapshot JSON")
    parser.add_argument("output", type=Path, help="Staged snapshot, for review before publication")
    arguments = parser.parse_args()
    build(arguments.game, arguments.source, arguments.output)
