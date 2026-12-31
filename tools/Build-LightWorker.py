"""Bundle our worker sources and the published dictionaries, without Python or third-party packages."""
import hashlib
from pathlib import Path
import sqlite3
import struct
import sys
import zipfile
import zlib


def seed_index(archive):
    # PyInstaller onefile CArchive from the full desktop seed. Do not execute it.
    data = archive.read_bytes()
    magic, size, toc, length, _, _ = struct.unpack("!8sIIII64s", data[-88:])
    if magic != b"MEI\014\013\012\013\016":
        raise ValueError("Expected a full desktop image builder")
    start = len(data) - size
    offset = start + toc
    end = offset + length
    while offset < end:
        step, pos, packed, original, compressed, _ = struct.unpack_from("!IIIIBc", data, offset)
        if step < 18 or offset + step > end:
            raise ValueError("Invalid image builder directory")
        name = data[offset + 18:offset + step].rstrip(b"\0").replace(b"\\", b"/")
        if name == b"config/text/image-terms.sqlite":
            raw = data[start + pos:start + pos + packed]
            result = zlib.decompress(raw) if compressed else raw
            if len(result) != original:
                raise ValueError("Truncated image dictionary")
            return result
        offset += step
    raise ValueError("Missing image dictionary")


def build(folder):
    tools = Path(__file__).resolve().parent
    index = folder / "image-terms.sqlite"
    index.write_bytes(seed_index(folder / "DnfmImageBuilder.exe"))
    with sqlite3.connect(index.as_uri() + "?mode=ro", uri=True) as db:
        memory = hashlib.sha256((folder / "memory.json").read_bytes()).hexdigest()
        if db.execute("select memory from identity_info").fetchone()[0].lower() != memory:
            raise ValueError("Image and text dictionaries do not match")
        if db.execute("pragma quick_check").fetchone() != ("ok",):
            raise ValueError("Invalid image dictionary")
    files = [
        "Build-ActivityAtlases.py", "Read-KoreanImageText.ps1",
        "config/atlas/activity-atlas-labels.json", "config/atlas/activity-atlas-pixels.json",
        "config/atlas/reviewed-sprites.json", "config/atlas/image-snapshot.json",
        "config/text/reviewed-ui.json", "config/text/image-line-terms.json",
        "config/text/image-ui-glossary.json", "config/text/image-model.json",
        "config/scene/event-window-text.json",
    ]
    files += [p.name for p in tools.glob("*.py") if "-" not in p.name]
    with zipfile.ZipFile(folder / "worker.zip", "w") as worker:
        for name in sorted(files + ["config/text/image-terms.sqlite"]):
            path = index if name.endswith(".sqlite") else tools / name
            worker.writestr(zipfile.ZipInfo(name), path.read_bytes(), zipfile.ZIP_DEFLATED, compresslevel=6)


if __name__ == "__main__":
    build(Path(sys.argv[1]).resolve())
