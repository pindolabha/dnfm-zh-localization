"""Selective upgrades of completed OCR snapshots and local OCR records."""
from contextlib import ExitStack
from copy import deepcopy
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import desktop_image_ocr as ocr


def review(name, *texts):
    return {"sprite": name, "reason": "unresolved-korean",
            "regions": [{"text": text, "box": [0, 0, 90, 28]} for text in texts]}


class RetryTest(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.root = Path(stack.enter_context(TemporaryDirectory()))
        self.name = "ui_atlas_unknown.npk"
        self.src = self.root / self.name
        self.src.write_bytes(b"original")
        self.cache = self.root / "cache.json"
        self.terms = self.root / "terms.json"
        self.terms.write_text("{}", encoding="utf8")
        self.old = {
            "sprites": {"used": ["hash", [["used", "已领取", "clear", None, None, None]]]},
            "review": [review("button", "축제 보러 가기"), review("logo", "왕국"),
                       review("used", "축제 보러 가기")],
        }
        self.seed = {self.name: {"outcome": self.old, "size": self.src.stat().st_size,
                                "sha256": ocr._file_hash(self.src)}}
        stack.enter_context(patch.object(ocr, "local_reader", return_value=object()))
        stack.enter_context(patch.object(ocr, "local_detector", return_value=object()))
        stack.enter_context(patch.object(ocr, "recover_titles"))
        stack.enter_context(patch.object(ocr.UnityPy, "load"))
        pixel = Image.new("RGBA", (98, 30), "white")
        stack.enter_context(patch.object(ocr, "sprite_pixels", return_value=pixel))
        self.objects = {name: Mock() for name in ("used", "button", "logo")}
        for obj in self.objects.values():
            obj.read.return_value = SimpleNamespace(m_SpriteAtlas=SimpleNamespace(m_FileID=0))
        stack.enter_context(patch.object(ocr, "sprite_objects", return_value=self.objects))

    def run_scan(self, **kwargs):
        return ocr.scan_new_images(
            self.root, [self.name], {}, lambda *_: False, None, self.cache, self.terms, None,
            translator=SimpleNamespace(failure=""), snapshot=self.seed, serial=True, finish=True, **kwargs)

    def test_select_dialogue_and_caption_without_reopening_translated_sprites(self):
        entries = [review("unknown", "왕국"), review("split", "축제", "보러 가기"),
                   review("heading", "축제의 전설", "또 다른 이야기"),
                   review("used", "이제 가야지?")]
        data = dict(self.old, review=entries)
        resume = ocr._review_resume(data, {"축제의전설"})
        self.assertEqual([e["sprite"] for e in resume["recheck"]], ["split", "heading"])
        self.assertEqual(resume["data"]["review"], [entries[0], entries[3]])
        self.assertIsNone(ocr._review_resume(dict(data, reviewVersion=ocr.REVIEW_VERSION), {"축제의전설"}))

    def test_seed_upgrade_changes_only_missed_sprite_once(self):
        expected = deepcopy(self.seed)
        def translate(pending, outcomes, glossary, font):
            (name, sprite, digest, image, row), = pending
            self.assertEqual(sprite, "button")
            self.assertNotIn("waiting", row)
            outcomes[name]["sprites"][sprite] = [digest, [[sprite, "去看庆典", "clear", None, None, None]]]
        with patch.object(ocr, "recognize_batch", side_effect=translate) as recognize:
            rules, status = self.run_scan()
            self.assertEqual(status["pending"], 0)
            self.assertEqual(set(rules[self.name]), {"button", "used"})
            self.assertEqual(status["reviewItems"][self.name], self.old["review"][1:])
            self.assertEqual(rules[self.name]["used"], self.old["sprites"]["used"])
            self.assertEqual(self.run_scan()[0], rules)
            recognize.assert_called_once()
        self.assertEqual(self.seed, expected)
        self.objects["used"].read.assert_not_called()
        self.objects["logo"].read.assert_not_called()

    def test_deferred_local_upgrade_keeps_previous_results_and_failed_reads(self):
        self.cache.write_text(json.dumps({self.name: {"stamp": [8, 0, ocr._file_hash(self.src)],
                                                      "outcome": self.old}}))
        self.seed = {}
        with patch.object(ocr, "recognize_batch") as recognize:
            rules, status = self.run_scan(defer=True)
            self.assertEqual(rules[self.name], self.old["sprites"])
            self.assertEqual(status["pending"], 1)
            recognize.assert_not_called()
            _, status = self.run_scan()
            self.assertCountEqual(status["reviewItems"][self.name], self.old["review"])
            self.assertEqual(status["pending"], 0)
            self.run_scan()
            recognize.assert_called_once()

    def test_checkpoint_is_not_replaced_by_matching_shipped_snapshot(self):
        def fail(root, names, assigned, glossary, font, budget, lanes, finish, partials, save, chunk):
            data = deepcopy(partials[self.name]["data"])
            data["sprites"]["button"] = ["another", [["button", "已处理", "clear", None, None, None]]]
            save(self.name, 2, data)
            raise OSError("interruption")
        with patch.object(ocr, "scan_batch", side_effect=fail):
            self.assertEqual(self.run_scan()[1]["pending"], 1)
        with patch.object(ocr, "recognize_batch") as recognize:
            rules, status = self.run_scan()
            self.assertEqual(set(rules[self.name]), {"button", "used"})
            self.assertEqual(status["pending"], 0)
            recognize.assert_not_called()
        self.objects["logo"].read.assert_not_called()

    def test_changed_content_discards_previous_selection(self):
        self.run_scan(defer=True)
        self.src.write_bytes(b"modified")
        with patch.object(ocr, "recognize_batch") as recognize:
            rules, _ = self.run_scan()
            self.assertFalse(rules)
            self.assertEqual({item[1] for item in recognize.call_args.args[0]}, set(self.objects))

    def test_interrupted_heading_detection_retries_only_selected_sprite(self):
        def detect(pending, outcomes, glossary, font):
            (name, sprite, *_), = pending
            self.assertEqual(sprite, "button")
            if recognize.call_count == 1:
                outcomes[name].update(modelRetry=True, retryDetection=True)
        with patch.object(ocr, "recognize_batch", side_effect=detect) as recognize:
            self.assertEqual(self.run_scan()[1]["pending"], 1)
            rules, status = self.run_scan()
            self.assertEqual(status["pending"], 0)
            self.assertEqual(rules[self.name], self.old["sprites"])
            self.assertCountEqual(status["reviewItems"][self.name], self.old["review"])
            self.run_scan()
            self.assertEqual(recognize.call_count, 2)
        self.objects["used"].read.assert_not_called()

    def test_permanent_read_error_stops_after_one_retry(self):
        self.objects["button"].read.side_effect = ValueError("invalid")
        self.assertEqual(self.run_scan()[1]["pending"], 1)
        rules, status = self.run_scan()
        self.assertEqual(status["pending"], 0)
        self.assertEqual(rules[self.name], self.old["sprites"])
        self.run_scan()
        self.assertEqual(self.objects["button"].read.call_count, 2)
        self.objects["used"].read.assert_not_called()
