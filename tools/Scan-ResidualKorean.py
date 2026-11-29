"""List Korean strings embedded in UI scene bundles (MonoBehaviour text fields).

Run after every rebuild to see which scene labels still need a rule:

    uv run --python 3.12 --with UnityPy==1.25.4 python tools/Scan-ResidualKorean.py D:/DNFM output/residual-scenes.json
"""
import argparse
import json
import re
from pathlib import Path

import UnityPy

HANGUL = re.compile(r"[\uAC00-\uD7A3]")
WORD = re.compile(r"[\uAC00-\uD7A3][\uAC00-\uD7A3\u3131-\u318E0-9A-Za-z .,!?%:()\[\]<>/\-+&]*")


def scan_bundle(path):
    env = UnityPy.load(str(path))
    counts = {}
    for obj in env.objects:
        if obj.type.name != "MonoBehaviour":
            continue
        try:
            raw = obj.get_raw_data()
        except Exception:
            continue
        text = raw.decode("utf-8", "ignore")
        for match in WORD.finditer(text):
            value = match.group(0).strip()
            if len(value) >= 2 and HANGUL.search(value):
                counts[value] = counts.get(value, 0) + 1
    return counts


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--pattern", default="ui_scene_*.npk")
    args = parser.parse_args()
    bundles = args.game.resolve() / "DNFM_Data/StreamingAssets/bundles"
    files = {}
    scanned = 0
    for path in sorted(bundles.glob(args.pattern)):
        if path.name.endswith(".unity.npk"):
            continue
        scanned += 1
        try:
            counts = scan_bundle(path)
        except Exception as error:
            files[path.name] = {"error": str(error)}
            continue
        if counts:
            files[path.name] = dict(sorted(counts.items(), key=lambda item: -item[1]))
    report = {
        "format": "dnfm-residual-korean-scenes-v1",
        "scanned": scanned,
        "files": files,
        "totalStrings": sum(len(v) for v in files.values() if isinstance(v, dict) and "error" not in v),
    }
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"scanned": scanned, "filesWithKorean": len(files), "totalStrings": report["totalStrings"]}, ensure_ascii=False))


if __name__ == "__main__":
    main()
