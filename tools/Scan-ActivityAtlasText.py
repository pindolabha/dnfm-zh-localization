"""Find Korean text baked into new or changed DNFM activity sprites using Windows OCR."""
import argparse
import hashlib
from itertools import groupby
import json
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

from PIL import Image, ImageOps
import UnityPy

from image_localization import export_previews, translations
from atlas_discovery import ATLAS_PREFIXES, discover_ui_images


FORMAT = "dnfm-activity-sprite-baseline-v1"
HANGUL = re.compile(r"[\u1100-\u11ff\u3131-\u318e\uac00-\ud7a3]")
HANGUL_WORD = re.compile(HANGUL.pattern + "+")
ART_NAME = re.compile(r"_(?:.*(?:title|label|text|txt|btn|button|bubble|banner|badge|tag|mission|ongoing|weekly|bg))", re.I)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write_json(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def sources(args, discovered):
    names = set(args.atlas)
    if args.inventory:
        inventory = read_json(args.inventory)
        if inventory.get("format") != "dnfm-ui-resource-inventory-v1":
            raise ValueError("Unsupported UI inventory")
        changes = inventory.get("changes")
        candidates = None if args.snapshot or changes is None else set(changes["added"] + changes["changed"])
        names.update(name for name, item in inventory["files"].items()
                     if item["kind"] == "event-or-pass-image" and (candidates is None or name in candidates))
    elif not names and not args.discover_ui:
        names.update(read_json(Path(__file__).parent / "config/atlas/activity-atlas-labels.json"))
    pattern = re.compile(args.match, re.IGNORECASE) if args.match else None
    names.update(name for name in discovered if pattern is None or pattern.search(name))
    if any(Path(name).name != name or not name.startswith(ATLAS_PREFIXES + ("ui_rawimage_",))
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
            if line.get("words"):
                for korean, words in groupby(line["words"], lambda word: bool(HANGUL_WORD.fullmatch(word["text"]))):
                    words = list(words)
                    bounds = [word["box"] for word in words]
                    box = [round(value * size / scan_size) for value, size, scan_size in zip(
                        (min(b[0] for b in bounds), min(b[1] for b in bounds),
                         max(b[2] for b in bounds), max(b[3] for b in bounds)),
                        (width, height, width, height), (scan_width, scan_height) * 2)]
                    row.setdefault("regions", []).append({
                        "text": " ".join(word["text"] for word in words), "box": box,
                        "variant": job["variant"], "korean": korean,
                    })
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


def export_rules(report, output):
    """Write compatible local rules for reviewed, addressable Sprite previews."""
    config_dir = Path(__file__).parent / "config/atlas"
    built_in = read_json(config_dir / "activity-atlas-labels.json")
    baseline = read_json(config_dir / "activity-atlas-pixels.json")
    rules, pixels = {}, {}
    for row in report["images"]:
        name, sprite = row["atlas"], row["sprite"]
        if row["decision"] != "preview" or row["kind"] != "Sprite" or not name.startswith(ATLAS_PREFIXES):
            continue
        prefix, existing = built_in.get(name, ("", []))
        if any(prefix + rule[0] == sprite for rule in existing):
            continue
        selected = rules.setdefault(name, ["", [[prefix + entry[0], *entry[1:]] for entry in existing]])
        if any(rule[0] == sprite for rule in selected[1]):
            continue
        for region in row.get("replacements", [row]):
            proposal = {key: region[key] for key in ("translation", "style", "box", "textBox",
                        "foreground", "background", "tolerance") if key in region}
            selected[1].append([sprite, proposal["translation"], "ocr-label", None, "#000000", "#ffffff", proposal])
        pixels.setdefault(name, dict(baseline.get(name, {})))[sprite] = row["sha256"]
    destination = output / "image-rules"
    destination.mkdir()
    write_json(destination / "activity-atlas-labels.json", rules)
    write_json(destination / "activity-atlas-pixels.json", pixels)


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
    bundles = (args.bundles_directory or game / "DNFM_Data/StreamingAssets/bundles").resolve(strict=True)
    discovered = discover_ui_images(bundles, UnityPy.load) if args.discover_ui else {}
    names = sources(args, discovered)
    glossary = translations(read_json(args.propose)) if args.propose else None
    if args.cover and not args.propose:
        raise ValueError("--cover requires --propose with a translation glossary")
    if args.propose and (args.snapshot or not args.font.is_file()):
        raise ValueError("Image proposals require an OCR scan and an available font")
    if args.export_rules and (not args.propose or args.cover or args.list_candidates):
        raise ValueError("--export-rules requires conservative --propose previews")
    output.mkdir()
    if args.discover_ui:
        write_json(output / "ui-image-candidates.json", {name: discovered.get(name, ["explicit"]) for name in names})
    if args.list_candidates:
        if not args.discover_ui:
            raise ValueError("--list-candidates requires --discover-ui")
        print(f"Discovered {len(names)} UI image bundles")
        return
    current = dict(prior)
    with tempfile.TemporaryDirectory(prefix="dnfm-ocr-") as temporary:
        directory = Path(temporary)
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
        report = export_previews(rows, bundles, output, glossary, args.font, UnityPy.load,
                                 cover=args.cover, regional=args.regions)
        write_json(output / "image-localization.json", report)
        print(json.dumps(report["decisions"], ensure_ascii=False))
        if args.export_rules:
            export_rules(report, output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--inventory", type=Path, help="UI inventory or its version-diff report")
    parser.add_argument("--bundles-directory", type=Path, help="Scan rebuilt bundles in this directory")
    parser.add_argument("--atlas", action="append", default=[], help="Add a named atlas to the scan")
    parser.add_argument("--discover-ui", action="store_true", help="Discover UI image bundles by family and scene dependencies")
    parser.add_argument("--match", help="Limit discovery to bundle names matching a regular expression")
    parser.add_argument("--list-candidates", action="store_true", help="List discovered bundles without OCR")
    parser.add_argument("--baseline", type=Path, help="Previously saved sprite-baseline.json")
    parser.add_argument("--snapshot", action="store_true", help="Record hashes for every atlas selected by the inventory")
    parser.add_argument("--propose", type=Path, help="Generate offline Chinese previews using this exact-match glossary")
    parser.add_argument("--cover", action="store_true", help="Erase detected ink and match the original glyph height in previews")
    parser.add_argument("--regions", action="store_true", help="Also evaluate independently recognized Korean regions")
    parser.add_argument("--export-rules", action="store_true", help="Export compatible drafts from conservative Sprite previews")
    parser.add_argument("--font", type=Path, default=Path("C:/Windows/Fonts/msyhbd.ttc"), help="Font for Chinese previews")
    run(parser.parse_args())
