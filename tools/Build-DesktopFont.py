"""Extend the verified UI font with missing CJK glyphs at publish time only."""

import argparse
import hashlib
import io
import json
from pathlib import Path
import struct
from zipfile import ZipFile

from fontTools.pens.cu2quPen import Cu2QuPen
from fontTools.pens.transformPen import TransformPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib import TTFont

BASE_SHA256 = "f35218eb0635bde4fb53e38976105e3078490d74fce3a150101e18679671e3b2"
FALLBACK_SHA256 = "9c62ceb174d7529ae4a7f2071f6531991cfadbc2f1897910b48ba951a580ac57"


def load_base(pack):
    # Locate the embedded sfnt by its contents, never by its Unity path ID.
    with ZipFile(pack) as archive:
        blob = archive.read("resources.assets")
    pos = 4
    while (pos := blob.find(b"\0\1\0\0\0\x0e", pos)) != -1:
        size, = struct.unpack_from("<I", blob, pos - 4)
        if size <= len(blob) - pos:
            payload = blob[pos:pos + size]
            if hashlib.sha256(payload).hexdigest() == BASE_SHA256:
                return TTFont(io.BytesIO(payload), recalcTimestamp=False)
        pos += 1
    raise ValueError("No verified UI font in resources.assets")


def requested_chars(paths):
    chars = set("，。！？：；、【】（）《》“”‘’－～…·￥％")
    for path in paths:
        # Read the actual strings, including JSON Unicode escapes.
        entries = json.loads(path.read_text(encoding="utf-8-sig"))
        rows = entries.values() if isinstance(entries, dict) else entries
        for item in rows:
            for pair in item.values() if isinstance(item, dict) else [item]:
                if isinstance(pair, list) and len(pair) == 2 and isinstance(pair[1], str):
                    chars.update(pair[1])
    return {ord(c) for c in chars if 0x3000 <= ord(c) <= 0x303F or 0x3400 <= ord(c) <= 0x9FFF
            or 0xFF01 <= ord(c) <= 0xFF60 or c in "“”‘’…·￥"}


def add_glyphs(base, fallback, requested):
    existing = base.getBestCmap().copy()
    sources = fallback.getBestCmap()
    missing = sorted(requested - existing.keys())
    shapes = fallback.getGlyphSet()
    scale = base["head"].unitsPerEm / fallback["head"].unitsPerEm
    tables = [table for table in base["cmap"].tables if table.isUnicode() and table.format in (4, 12)]
    for code in missing:
        if code not in sources:
            raise ValueError(f"No fallback glyph for U+{code:04X}")
        source = sources[code]
        name = f"ui{code:04X}"
        if name in base["glyf"]:
            raise ValueError(f"Unexpected duplicate glyph {name}")
        # The fallback has CFF outlines, the game uses TrueType quadratic outlines.
        pen = TTGlyphPen(None)
        outline = Cu2QuPen(pen, max_err=1, reverse_direction=True)
        shapes[source].draw(TransformPen(outline, (scale, 0, 0, scale, 0, 0)))
        glyph = pen.glyph()
        if glyph.numberOfContours == 0 and code != 0x3000:
            raise ValueError(f"Empty fallback glyph for U+{code:04X}")
        base["glyf"][name] = glyph
        advance, bearing = fallback["hmtx"][source]
        base["hmtx"][name] = round(advance * scale), round(bearing * scale)
        for table in tables:
            table.cmap[code] = name

    if "DSIG" in base:
        del base["DSIG"]
    names = base["name"]
    copyright_text = " / ".join(filter(None, (names.getDebugName(0), fallback["name"].getDebugName(0))))
    titles = {0: copyright_text, 1: "DNFM Localization UI", 2: "Regular",
              3: "DNFM-Localization-UI-Regular-1", 4: "DNFM Localization UI", 6: "DNFMLocalizationUI",
              16: "DNFM Localization UI", 17: "Regular"}
    for record in names.names:
        if record.nameID in titles:
            record.string = titles[record.nameID].encode(record.getEncoding(), errors="replace")
    output = io.BytesIO()
    base.save(output)
    raw = output.getvalue()
    check = TTFont(io.BytesIO(raw), checkChecksums=2)
    cmap = check.getBestCmap()
    if requested - cmap.keys() or any(check.getGlyphID(cmap[cp]) != base.getGlyphID(old)
                                      for cp, old in existing.items()):
        raise ValueError("Original glyph map changed or requested characters are missing")
    if any(check["glyf"][cmap[cp]].numberOfContours == 0 for cp in missing if cp != 0x3000):
        raise ValueError("Saved font lost a glyph outline")
    print(f"UI font: preserved {len(existing)} code points, added {len(missing)}, checked {len(requested)}")
    return raw


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pack", type=Path)
    parser.add_argument("fallback", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("labels", nargs="+", type=Path)
    args = parser.parse_args()
    if hashlib.sha256(args.fallback.read_bytes()).hexdigest() != FALLBACK_SHA256:
        raise ValueError("Expected the verified static Noto Sans SC Medium font")
    base = load_base(args.pack)
    data = add_glyphs(base, TTFont(args.fallback), requested_chars(args.labels))
    args.output.write_bytes(data)


if __name__ == "__main__":
    main()
