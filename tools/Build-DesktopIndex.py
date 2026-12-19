"""Build the immutable UI and OCR index on the publisher's machine."""

import argparse
import gc
import hashlib
from pathlib import Path
import sqlite3

from desktop_image_ocr import load_glossary
from event_scene_text import scene_translations
from desktop_lookup import Lookup, verify_index


def build(memory, output):
    config = Path(__file__).parent / "config"
    events = config / "scene/event-window-text.json"
    glossary = config / "text/image-ui-glossary.json"
    with memory.open("rb") as f:
        digest = hashlib.file_digest(f, "sha256").hexdigest()
    if output.exists():
        raise FileExistsError(output)
    conn = sqlite3.connect(output)
    try:
        with conn:
            conn.execute("CREATE TABLE identity_info(memory TEXT NOT NULL)")
            conn.execute("INSERT INTO identity_info VALUES (?)", (digest,))
            for table in ("scene", "image"):
                conn.execute(f"CREATE TABLE {table}(source TEXT PRIMARY KEY, target TEXT NOT NULL) WITHOUT ROWID")
            conn.execute("CREATE TABLE line(source TEXT PRIMARY KEY, label TEXT NOT NULL, target TEXT NOT NULL) WITHOUT ROWID")
            scenes = scene_translations(events, glossary, memory, {})
            conn.executemany("INSERT INTO scene VALUES (?, ?)", ((k, v) for k, v in scenes.items() if v))
            del scenes
            gc.collect()
            images = load_glossary(glossary, memory)
            conn.executemany("INSERT INTO image VALUES (?, ?)", images.items())
            conn.executemany("INSERT INTO line VALUES (?, ?, ?)", ((k, *v) for k, v in images.lines.items()))
        counts = [conn.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0] for table in ("scene", "image", "line")]
        if conn.execute("PRAGMA quick_check").fetchone() != ("ok",):
            raise ValueError("UI lookup index verification failed")
        print(f"Published lookup rows: scenes={counts[0]} images={counts[1]} lines={counts[2]}")
    finally:
        conn.close()
    verify_index(output, digest)
    if Lookup(output, "scene").get("돌아가기") != "返回":
        raise ValueError("Missing popup labels")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("memory", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    build(args.memory, args.output)
