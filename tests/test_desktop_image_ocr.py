from pathlib import Path
from concurrent.futures import ThreadPoolExecutor
import os
import sys
import tempfile
import unittest
from types import SimpleNamespace
from unittest.mock import patch

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import desktop_image_ocr
import image_ocr


class DesktopImageOcrTest(unittest.TestCase):
    def test_tag_lookup_is_cached_only_within_the_serialized_file(self):
        class Sprite:
            m_SpriteAtlas = None
            m_AtlasTags = ["buttons"]

            @property
            def image(self):
                return self.m_SpriteAtlas.deref_parse_as_object()

        reads = []
        cache = {}
        files = []
        for color, pixel in (("red", (255, 0, 0, 255)), ("blue", (0, 0, 255, 255))):
            def parse():
                reads.append(color)
                return Image.new("RGBA", (1, 1), color)
            obj = SimpleNamespace(type=SimpleNamespace(name="SpriteAtlas"),
                                  peek_name=lambda: "buttons", parse_as_object=parse)
            sprite = Sprite()
            sprite.assets_file = SimpleNamespace(objects={1: obj})
            files.append(sprite.assets_file)
            for _ in range(3):
                self.assertEqual(desktop_image_ocr.sprite_pixels(sprite, cache).getpixel((0, 0)), pixel)
                self.assertIsNone(sprite.m_SpriteAtlas)
        self.assertEqual(reads, ["red", "blue"])

    def test_parallel_scan_retries_only_failed_lane_and_changed_inputs(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            names = [f"ui_atlas_{i}.npk" for i in range(5)]
            for size, name in enumerate(names, 1):
                (root / name).write_bytes(b"x" * size)
            glossary = root / "terms.json"
            glossary.write_text("{}", encoding="utf8")
            cache = root / "state.json"
            def scan():
                return desktop_image_ocr.scan_new_images(
                    root, names, {}, lambda *_: False, None, cache, glossary, None, rendering=lambda: False)
            def batch(_, queue, *args):
                if queue == [names[-1]]:
                    raise desktop_image_ocr.TimeoutExpired("ocr", 1)
                return {name: {"sprites": {}, "review": [], "errors": 0} for name in queue}
            with patch.object(os, "cpu_count", return_value=12), patch.object(desktop_image_ocr, "scan_batch", side_effect=batch) as worker:
                self.assertEqual(scan()[1]["pending"], 1)
                self.assertEqual(worker.call_count, 2)
                worker.reset_mock()
                (root / names[0]).write_bytes(b"updated")
                self.assertEqual(scan()[1]["pending"], 0)
                self.assertCountEqual(worker.call_args.args[1], [names[0], names[-1]])

    def test_parallel_variants_keep_each_sprites_pixels_and_job_ids(self):
        with tempfile.TemporaryDirectory() as temp:
            folder = Path(temp)
            def prepare(prefix, color):
                jobs = []
                image_ocr.queue_image(Image.new("RGBA", (80, 80), color), {}, jobs,
                                      folder, extended=False, id_prefix=prefix)
                return jobs[0]
            with ThreadPoolExecutor(max_workers=2) as workers:
                jobs = list(workers.map(prepare, ("a-", "b-"), ("red", "blue")))
            self.assertNotEqual(jobs[0]["id"], jobs[1]["id"])
            for job, pixel in zip(jobs, ((255, 0, 0), (0, 0, 255))):
                with Image.open(job["path"]) as image:
                    self.assertEqual(image.getpixel((0, 0)), pixel)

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
