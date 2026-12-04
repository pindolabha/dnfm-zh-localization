"""Patch key>value lines inside the dnf.str TextAsset stored in resources.assets.

Only exact, unique lines are replaced and the replacement must keep the same
UTF-8 byte length, so the serialized file layout (and the font patch) is
untouched.

    python tools/Patch-DnfStrAssets.py <in.assets> <out.assets> tools/config/text/dnf-str-labels.json
"""
import argparse
import json
import sys
from pathlib import Path

import UnityPy

TEXT_ASSET = "dnf.str"


def read_script(assets: Path) -> tuple[object, bytes]:
    env = UnityPy.load(str(assets))
    for obj in env.objects:
        if obj.type.name != "TextAsset":
            continue
        asset = obj.read()
        if asset.m_Name != TEXT_ASSET:
            continue
        script = asset.m_Script
        raw = script.encode("utf-8", "surrogateescape") if isinstance(script, str) else bytes(script)
        return env, raw
    raise SystemExit(f"{TEXT_ASSET} not found in {assets}")


def main() -> None:
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except Exception:
        pass
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("labels", type=Path)
    args = parser.parse_args()

    data = bytearray(args.source.read_bytes())
    _, script = read_script(args.source)
    start = data.find(script)
    if start < 0:
        raise SystemExit(f"{TEXT_ASSET} bytes not found in {args.source}")
    labels = json.loads(args.labels.read_text(encoding="utf-8"))
    lines = script.split(b"\n")
    offsets = []
    position = 0
    for value in lines:
        offsets.append(position)
        position += len(value) + 1
    for key, text in labels.items():
        matches = [i for i, value in enumerate(lines) if value.split(b">", 1)[0] == key.encode("utf-8")]
        if len(matches) != 1:
            raise SystemExit(f"key {key}: expected one line, found {len(matches)}")
        index = matches[0]
        before = lines[index]
        suffix = b"\r" if before.endswith(b"\r") else b""
        body = f"{key}>{text}".encode("utf-8")
        if len(body) + len(suffix) > len(before):
            raise SystemExit(f"key {key}: replacement is longer than the original line")
        body += b" " * (len(before) - len(suffix) - len(body))
        line = body + suffix
        at = start + offsets[index]
        if data[at:at + len(before)] != before:
            raise SystemExit(f"key {key}: line not found inside {TEXT_ASSET}")
        data[at:at + len(line)] = line
        print(f"{key}: {before.decode('utf-8')!r} -> {line.decode('utf-8')!r}")

    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_bytes(bytes(data))
    print(f"written {args.output} ({len(data)} bytes)")


if __name__ == "__main__":
    main()

