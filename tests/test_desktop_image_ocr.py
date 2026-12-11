from pathlib import Path
import os
import sys
import tempfile
import unittest
from unittest.mock import patch

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import desktop_image_ocr
import image_ocr


class DesktopImageOcrTest(unittest.TestCase):
    def test_scans_new_and_changed_atlases_without_rescanning_unchanged_ones(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            first, old, new = [root / f"ui_atlas_{name}.npk" for name in ("a", "b", "c")]
            first.write_bytes(b"a")
            old.write_bytes(b"b")
            os.utime(old, (1000, 1000))
            glossary = root / "glossary.json"
            glossary.write_text("{}", encoding="utf-8")
            cache = root / "state.json"

            def scan(paths):
                return desktop_image_ocr.scan_new_images(
                    root, [path.name for path in paths], {}, lambda *_: False, None, cache, glossary, None)

            scanned = []

            def batch(_, names, *args):
                scanned.append(tuple(names))
                return {name: {"sprites": {}, "review": [], "errors": 0} for name in names}

            with patch.object(desktop_image_ocr, "scan_batch", side_effect=batch) as worker:
                self.assertEqual(scan((first, old))[1]["pending"], 0)
                self.assertEqual(scanned[-1], (first.name,))
                scan((first, old))
                self.assertEqual(worker.call_count, 1)
                old.write_bytes(b"changed")
                new.write_bytes(b"new")
                scan((first, old, new))
                self.assertCountEqual(scanned[-1], [old.name, new.name])

    def test_tiled_ocr_boxes_use_original_sprite_coordinates(self):
        image = Image.new("RGBA", (400, 200), "#dddddd")
        row = {"size": list(image.size)}
        jobs = []
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            image_ocr.queue_image(image, row, jobs, folder, region=(100, 70, 300, 170))
            line = {"text": "신청하기", "box": [20, 10, 80, 35]}

            def ocr(*args, **kwargs):
                image_ocr.write_json(folder / "results.json",
                                     [{"id": job["id"], "lines": [line]} for job in jobs])

            with patch.object(image_ocr.subprocess, "run", side_effect=ocr):
                image_ocr.recognize(jobs, folder)
            self.assertEqual(row["hits"], [{"text": "신청하기", "box": [120, 80, 180, 105],
                                            "variants": ["source", "contrast"]}])

    def test_cold_scan_includes_old_ui_page_atlas(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            schedule = root / "ui_atlas_contents_scheduler.npk"
            recent = root / "ui_atlas_contents_misc.npk"
            for path in (schedule, recent):
                path.write_bytes(b"atlas")
            os.utime(schedule, (1000, 1000))
            glossary = root / "glossary.json"
            glossary.write_text("{}", encoding="utf-8")
            def batch(_, names, *args):
                self.assertEqual(names, [schedule.name, recent.name])
                return {name: {} for name in names}

            with patch.object(desktop_image_ocr, "scan_batch", side_effect=batch):
                desktop_image_ocr.scan_new_images(
                    root, [recent.name, schedule.name], {}, lambda *_: False, None, root / "state.json", glossary, None)
            self.assertEqual(list(image_ocr.read_json(root / "state.json")), [schedule.name, recent.name])


if __name__ == "__main__":
    unittest.main()
