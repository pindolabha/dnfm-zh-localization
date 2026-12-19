"""Find Korean text baked into new or changed DNFM activity sprites using Windows OCR."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

from PIL import Image, ImageOps
import UnityPy

from image_localization import export_previews, memory_labels, normalize, translations


FORMAT = "dnfm-activity-sprite-baseline-v1"
HANGUL = re.compile(r"[\u1100-\u11ff\u3131-\u318e\uac00-\ud7a3]")
ART_NAME = re.compile(r"_(?:.*(?:title|label|text|txt|btn|button|bubble|banner|badge|tag|mission|ongoing|weekly|bg))", re.I)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write_json(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def sources(args):
    names = set(args.atlas)
    if args.inventory:
        inventory = read_json(args.inventory)
        if inventory.get("format") != "dnfm-ui-resource-inventory-v1":
            raise ValueError("Unsupported UI inventory")
        changes = inventory.get("changes")
        candidates = None if args.snapshot or changes is None else set(changes["added"] + changes["changed"])
        names.update(name for name, item in inventory["files"].items()
                     if item["kind"] == "event-or-pass-image" and (candidates is None or name in candidates))
    elif not names:
        names.update(read_json(Path(__file__).parent / "config/atlas/activity-atlas-labels.json"))
    if any(Path(name).name != name or not name.startswith(("ui_atlas_", "ui_rawimage_", "sprite_item_"))
           or not name.endswith(".npk") for name in names):
        raise ValueError("Expected file names of Windows UI atlases or raw images")
    return sorted(names)


def image_variants(image, extended=False):
    width, height = image.size
    # Keep small UI glyphs large enough for OCR without resizing full-size backgrounds unnecessarily.
    scale = min(3, max(1, 80 / height), 2048 / max(width, height))
    size = (max(1, round(width * scale)), max(1, round(height * scale)))
    rgba = image.resize(size, Image.Resampling.LANCZOS) if size != image.size else image
    backgrounds = ("dark", "light") if rgba.getchannel("A").getextrema()[0] < 255 else ("source",)
    for variant in backgrounds:
        if variant == "source":
            yield variant, rgba.convert("RGB")
        else:
            base = Image.new("RGBA", rgba.size, "#252525" if variant == "dark" else "#eeeeee")
            yield variant, Image.alpha_composite(base, rgba).convert("RGB")
    if extended and backgrounds == ("source",):
        yield "contrast", ImageOps.autocontrast(rgba.convert("L")).convert("RGB")


def sprites(root, names, prior, current, scan_directory, snapshot, extended=False):
    rows, jobs = [], []
    for name in names:
        print(f"Reading {name}", flush=True)
        old = prior.get(name, {})
        observed = {}
        complete = True
        try:
            env = UnityPy.load(str(root / name))
            objects = [obj for obj in env.objects if obj.type.name == "Sprite"]
            if not objects:
                objects = [obj for obj in env.objects if obj.type.name == "Texture2D"]
            if not objects:
                rows.append({"atlas": name, "status": "no-images"})
            for obj in objects:
                sprite_name = obj.peek_name() or str(obj.path_id)
                row = {"atlas": name, "sprite": sprite_name, "kind": obj.type.name,
                       "reviewPriority": bool(ART_NAME.search(sprite_name))}
                rows.append(row)
                try:
                    if sprite_name in observed:
                        raise ValueError("Duplicate image name")
                    image = obj.read().image.convert("RGBA")
                    fingerprint = hashlib.sha256(image.tobytes()).hexdigest()
                    record = {"sha256": fingerprint, "size": list(image.size)}
                    observed[sprite_name] = record
                    row.update(record)
                    if snapshot or record == old.get(sprite_name):
                        row["status"] = "snapshot" if snapshot else "unchanged"
                        continue
                    row["status"] = "pending"
                    row["change"] = "changed" if sprite_name in old else "new"
                    for variant, prepared in image_variants(image, extended):
                        job_id = f"{len(jobs):06d}"
                        path = scan_directory / (job_id + ".png")
                        prepared.save(path)
                        jobs.append({"id": job_id, "path": str(path), "row": row,
                                     "variant": variant, "size": prepared.size})
                except Exception as error:
                    complete = False
                    row.update(status="error", error=str(error))
        except Exception as error:
            complete = False
            rows.append({"atlas": name, "status": "error", "error": str(error)})
        if complete:
            current[name] = observed
    return rows, jobs


def recognize(jobs, directory, output):
    if not jobs:
        return
    request = directory / "jobs.json"
    response = directory / "results.json"
    write_json(request, [{key: job[key] for key in ("id", "path")} for job in jobs])
    worker = Path(__file__).with_name("Read-KoreanImageText.ps1")
    subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned",
                    "-File", str(worker), "-InputFile", str(request), "-OutputFile", str(response)], check=True)
    results = {item["id"]: item for item in read_json(response)}
    preview = output / "candidates"
    preview.mkdir()
    for job in jobs:
        row = job["row"]
        result = results[job["id"]]
        if "error" in result:
            row.setdefault("ocrErrors", []).append(result["error"])
            continue
        row["ocrSucceeded"] = True
        width, height = row["size"]
        scan_width, scan_height = job["size"]
        for line in result["lines"]:
            if not HANGUL.search(line["text"]):
                if line["text"].strip():
                    row["otherTextDetected"] = True
                continue
            box = [round(value * size / scan_size) for value, size, scan_size in
                   zip(line["box"], (width, height, width, height), (scan_width, scan_height) * 2)]
            hits = row.setdefault("hits", [])
            hit = next((h for h in hits if h["text"] == line["text"] and h["box"] == box), None)
            if hit is None:
                hit = {"text": line["text"], "box": box, "variants": []}
                hits.append(hit)
            if job["variant"] not in hit["variants"]:
                hit["variants"].append(job["variant"])
        if "hits" in row and "preview" not in row:
            save_preview(job, output)
    for job in jobs:
        row = job["row"]
        if row["reviewPriority"] and "preview" not in row:
            save_preview(job, output)


def save_preview(job, output):
    row = job["row"]
    image = output / "candidates" / Path(job["path"]).name
    shutil.copyfile(job["path"], image)
    row["preview"] = image.relative_to(output).as_posix()
    row["previewSize"] = list(job["size"])


def run(args):
    game = args.game.resolve(strict=True)
    output = args.output.resolve()
    if output.is_relative_to(game):
        raise ValueError("Write the report outside the game directory")
    prior = {}
    if args.baseline:
        baseline = read_json(args.baseline)
        if baseline.get("format") != FORMAT:
            raise ValueError("Unsupported Sprite baseline")
        prior = baseline["files"]
    names = sources(args)
    glossary = translations(read_json(args.propose)) if args.propose else None
    if (args.cover or args.translation_memory) and not args.propose:
        raise ValueError("--cover and --translation-memory require --propose with a translation glossary")
    if args.propose and (args.snapshot or not args.font.is_file()):
        raise ValueError("Image proposals require an OCR scan and an available font")
    output.mkdir()
    current = dict(prior)
    with tempfile.TemporaryDirectory(prefix="dnfm-ocr-") as temporary:
        directory = Path(temporary)
        bundles = (args.bundles_directory or game / "DNFM_Data/StreamingAssets/bundles").resolve(strict=True)
        rows, jobs = sprites(bundles, names, prior, current,
                             directory, args.snapshot, extended=bool(args.propose))
        if not args.snapshot:
            recognize(jobs, directory, output)
    for row in rows:
        if row["status"] == "pending":
            succeeded = row.pop("ocrSucceeded", False)
            if "hits" in row:
                row["status"] = "korean"
            elif not succeeded or "ocrErrors" in row:
                row["status"] = "error"
            else:
                row["status"] = "no-korean-detected"
        if row["status"] == "error" and not args.snapshot:
            # Keep the prior baseline for failed atlases so their candidates are retried next time.
            name = row["atlas"]
            if name in prior:
                current[name] = prior[name]
            else:
                current.pop(name, None)
    counts = {status: sum(row["status"] == status for row in rows)
              for status in sorted({row["status"] for row in rows})}
    write_json(output / "sprite-baseline.json", {"format": FORMAT, "files": current})
    write_json(output / "activity-ocr.json", {"atlases": names, "counts": counts, "sprites": rows})
    print(json.dumps(counts, ensure_ascii=False))
    if glossary is not None:
        if args.translation_memory:
            requested = {normalize(hit["text"]) for row in rows for hit in row.get("hits", [])} - glossary.keys()
            glossary.update(memory_labels(read_json(args.translation_memory), requested))
        report = export_previews(rows, bundles, output, glossary, args.font, UnityPy.load, cover=args.cover)
        write_json(output / "image-localization.json", report)
        print(json.dumps(report["decisions"], ensure_ascii=False))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--inventory", type=Path, help="UI inventory or its version-diff report")
    parser.add_argument("--bundles-directory", type=Path, help="Scan rebuilt bundles in this directory")
    parser.add_argument("--atlas", action="append", default=[], help="Add a named atlas to the scan")
    parser.add_argument("--baseline", type=Path, help="Previously saved sprite-baseline.json")
    parser.add_argument("--snapshot", action="store_true", help="Record hashes for every atlas selected by the inventory")
    parser.add_argument("--propose", type=Path, help="Generate offline Chinese previews using this exact-match glossary")
    parser.add_argument("--translation-memory", type=Path, help="Reuse unique, exact, short translations from the local text memory")
    parser.add_argument("--cover", action="store_true", help="Erase detected ink and match the original glyph height in previews")
    parser.add_argument("--font", type=Path, default=Path("C:/Windows/Fonts/msyhbd.ttc"), help="Font for Chinese previews")
    run(parser.parse_args())
