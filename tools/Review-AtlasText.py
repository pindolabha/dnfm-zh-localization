"""Compare original and rebuilt sprites, with a separate list for artwork review."""
import argparse
import hashlib
import json
from pathlib import Path
from zipfile import ZipFile

from PIL import Image, ImageChops, ImageDraw
import UnityPy

from atlas_geometry import edit_area
from image_localization import read_png


def load_sprites(bundle):
    sprites = {}
    for obj in UnityPy.load(str(bundle) if isinstance(bundle, Path) else bundle).objects:
        if obj.type.name == "Sprite":
            sprite = obj.read()
            if sprite.m_Name in sprites:
                raise ValueError(f"Duplicate sprite: {sprite.m_Name}")
            sprites[sprite.m_Name] = sprite.image.convert("RGBA")
    return sprites


def visual_hash(image):
    digest = hashlib.sha256(f"{image.width}x{image.height}".encode("ascii"))
    for color in ("black", "white"):
        base = Image.new("RGBA", image.size, color)
        digest.update(Image.alpha_composite(base, image).convert("RGB").tobytes())
    return digest.hexdigest()


def visible_difference(before, after):
    # The default RGBA getbbox checks alpha only. Compare composites on two
    # backgrounds to catch both RGB and alpha changes without invisible RGB noise.
    mask = Image.new("L", before.size)
    for color in ("black", "white"):
        base = Image.new("RGBA", before.size, color)
        left = Image.alpha_composite(base, before).convert("RGB")
        right = Image.alpha_composite(base, after).convert("RGB")
        for channel in ImageChops.difference(left, right).split():
            mask = ImageChops.lighter(mask, channel)
    return mask


def compare(before, after, rules):
    record = {"issues": [], "styles": [rule[2] for rule in rules]}
    if before.size != after.size:
        record["issues"].append("dimensions")
        return record

    changed = visible_difference(before, after)
    allowed = Image.new("L", before.size)
    draw = ImageDraw.Draw(allowed)
    for rule in rules:
        area = edit_area(before, rule)
        if rule[2] == "preserve":
            if changed.crop(area).getbbox():
                record["issues"].append("preserved_art_changed")
            continue
        if not changed.crop(area).getbbox():
            record["issues"].append("empty")
        if rule[2] == "image" and rule[6].get("automatic"):
            options = rule[6]
            expected = read_png(Path(options["path"]), before.size, options["sha256"])
            ink_changes = visible_difference(before, expected).crop(area)
            encode_error = visible_difference(expected, after).crop(area)
            significant = [error for delta, error in zip(ink_changes.get_flattened_data(), encode_error.get_flattened_data())
                           if delta >= 40]
            if not significant or sum(error <= 32 for error in significant) < len(significant) * .85:
                record["issues"].append("automatic_image_lost_detail")
        if rule[2] == "clear" and not after.getchannel("A").getbbox():
            record["issues"].append("empty")
        if rule[2] == "clear":
            # "clear" replaces one transparent text-only sprite.
            alpha = after.getchannel("A").getbbox()
            if alpha:
                x0, y0, x1, y1 = area
                if alpha[0] < x0 - 3 or alpha[1] < y0 - 3 or alpha[2] > x1 + 3 or alpha[3] > y1 + 3:
                    record["issues"].append("overflow")
        x0, y0, x1, y1 = area
        # BC3 shares color endpoints within a 4x4 block.
        draw.rectangle((x0 - 3, y0 - 3, x1 + 2, y1 + 2), fill=255)

    if ImageChops.multiply(changed, ImageChops.invert(allowed)).getbbox():
        record["issues"].append("art_changed_outside")
    record["issues"] = sorted(set(record["issues"]))
    record["visual_status"] = "original_artwork" if "preserve" in record["styles"] else "compare_preview"
    return record


def save_pair(before, after, path):
    side = Image.new("RGBA", (before.width + after.width + 8, max(before.height, after.height)), "#282a31")
    side.alpha_composite(before, (0, 0))
    side.alpha_composite(after, (before.width + 8, 0))
    side.save(path)


def save_comparison(original, previous, candidate, path):
    frames = (
        ("ORIGINAL", original), ("PREVIOUS", previous), ("CANDIDATE", candidate)
    )
    canvas_width = max(145, max(image.width for _, image in frames if image is not None))
    canvas_height = max(image.height for _, image in frames if image is not None)
    image = Image.new("RGBA", (canvas_width * 3 + 16, canvas_height + 28), "#282a31")
    draw = ImageDraw.Draw(image)
    for i, (label, frame) in enumerate(frames):
        x = i * (canvas_width + 8)
        draw.text((x + 5, 4), label if frame is not None else label + " (none)", fill="white")
        if frame is not None:
            image.alpha_composite(frame, (x + (canvas_width - frame.width) // 2, 28))
    image.save(path)


def previous_sprites(pack_path, atlas):
    if not pack_path or not pack_path.is_file():
        return {}
    with ZipFile(pack_path) as archive:
        if atlas not in archive.namelist():
            return {}
        return load_sprites(archive.read(atlas))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("original_root", type=Path)
    parser.add_argument("built_root", type=Path)
    parser.add_argument("rules", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--visual-baseline", type=Path)
    parser.add_argument("--previous-pack", type=Path)
    args = parser.parse_args()
    baseline = {}
    if args.visual_baseline:
        data = json.loads(args.visual_baseline.read_text(encoding="utf-8-sig"))
        if data.get("format") != "dnfm-atlas-visual-baseline-v1":
            raise ValueError("Unsupported visual baseline")
        baseline = data["sprites"]
    rules = json.loads(args.rules.read_text(encoding="utf-8-sig"))
    pair = args.output / "pair"
    pair.mkdir(parents=True)
    comparisons = args.output / "compare"
    comparisons.mkdir()
    reports = []
    observed = {}

    for atlas, (prefix, entries) in rules.items():
        original_path = args.original_root / "DNFM_Data/StreamingAssets/bundles" / atlas
        built_path = args.built_root / atlas
        if not original_path.is_file() or not built_path.is_file():
            reports.append({"atlas": atlas, "issues": ["missing_atlas"]})
            continue
        original = load_sprites(original_path)
        built = load_sprites(built_path)
        groups = {}
        for rule in entries:
            groups.setdefault(prefix + rule[0], []).append(rule)
        previous = None
        for name in sorted((original.keys() | built.keys()) - groups.keys()):
            if name not in original or name not in built:
                reports.append({"atlas": atlas, "sprite": name, "issues": ["unlisted_sprite_set_changed"]})
                continue
            if visual_hash(original[name]) != visual_hash(built[name]):
                reports.append({"atlas": atlas, "sprite": name, "issues": ["unlisted_sprite_changed"]})
                save_pair(original[name], built[name], pair / f"{name}.png")
        for name, group in groups.items():
            record = {"atlas": atlas, "sprite": name}
            if name in original and name in built:
                before, after = original[name], built[name]
                record.update(compare(before, after, group))
                if any(rule[2] != "preserve" for rule in group) and not record["issues"]:
                    actual = {"source": visual_hash(before), "rendered": visual_hash(after)}
                    observed.setdefault(atlas, {})[name] = actual
                    if actual == baseline.get(atlas, {}).get(name):
                        record["visual_status"] = "baseline_match"
                    elif all(rule[2] == "image" and rule[6].get("automatic") for rule in group):
                        record["visual_status"] = "automatic_verified"
                    else:
                        record["visual_status"] = "approval_required"
                if all(rule[2] == "preserve" for rule in group) and name in baseline.get(atlas, {}):
                    record["visual_status"] = "restored_original"
                save_pair(before, after, pair / f"{name}.png")
                if record["issues"] or record["visual_status"] in {"approval_required", "restored_original"}:
                    if previous is None:
                        previous = previous_sprites(args.previous_pack, atlas)
                    comparison = comparisons / f"{len(reports):03d}.png"
                    save_comparison(before, previous.get(name), after, comparison)
                    record["comparison"] = comparison.relative_to(args.output).as_posix()
            else:
                record["issues"] = ["missing_sprite"]
            reports.append(record)

    (args.output / "atlas-text-review.json").write_text(
        json.dumps(reports, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
    )
    (args.output / "visual-baseline-candidate.json").write_text(
        json.dumps({"format": "dnfm-atlas-visual-baseline-v1", "sprites": observed}, indent=2,
                   sort_keys=True) + "\n", encoding="utf-8"
    )
    pending = [row for row in reports if row.get("visual_status") == "approval_required"]
    for row in pending:
        print(f"REVIEW {row['atlas']} {row['sprite']}")
    failures = [row for row in reports if row["issues"]]
    for row in failures:
        print(f"FAIL {row['atlas']} {row.get('sprite', '')}: {', '.join(row['issues'])}")
    print(f"Checked {len(reports)} resources; {len(failures)} technical failures")
    return int(bool(failures))


if __name__ == "__main__":
    raise SystemExit(main())
