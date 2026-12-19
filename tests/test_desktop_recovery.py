"""Failure recovery for the desktop build, with no game or OCR models required."""

import hashlib
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import desktop_batches
import desktop_image_ocr as ocr
from desktop_lookup import Lookup, verify_index
from event_scene_text import TEXT_TOKENS, is_ui_scene, scene_translations


class RecoveryTests(unittest.TestCase):
    def test_oversized_atlas_does_not_block_the_rest_or_look_complete(self):
        names = ["ui_atlas_large.npk", "ui_atlas_button.npk", "ui_atlas_label.npk"]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            finished = []

            def build(batch):
                if names[0] in batch:
                    raise MemoryError("large atlas")
                finished.extend(batch)
                return [], {name: (None, []) for name in batch}

            with self.assertRaises(MemoryError):
                desktop_batches.run_batches(names, build, root, root, "key", 1, {})
            self.assertEqual(finished, names[1:])
            self.assertEqual((root / "render-count.txt").read_text(), "2/3")

            def retry(batch):
                self.assertEqual(batch, names[:1])
                return [], {name: (None, []) for name in batch}

            _, images, stats = desktop_batches.run_batches(names, retry, root, root, "key", 1, {})
            self.assertEqual(stats["resumed"], 2)
            self.assertEqual(set(images), set(names))

    def test_ocr_keeps_failed_atlas_pending_but_continues_scanning(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            names = ["ui_atlas_1.npk", "ui_atlas_2.npk"]
            for name in names:
                (root / name).write_bytes(b"test")
            (root / "terms.json").write_text("{}", encoding="utf8")
            blocked = None

            def low_memory(_root, batch, *_args):
                nonlocal blocked
                blocked = blocked or batch[0]
                if blocked in batch:
                    raise ocr.CalledProcessError(0xc000012d, "OCR")
                return {batch[0]: {"sprites": {"ok": ["digest", []]}}}

            with patch.object(ocr, "scan_batch", side_effect=low_memory):
                result, status = ocr.scan_new_images(
                    root, names, {}, lambda *_: False, None, root / "state.json",
                    root / "terms.json", None, serial=True, finish=True)
            self.assertEqual(status["pending"], 1)
            self.assertIsNone(json.loads((root / "state.json").read_text())[blocked]["outcome"])
            self.assertIn("ok", result[next(name for name in names if name != blocked)])

    def test_broken_parallel_worker_and_large_batches_retry_every_input(self):
        names = [f"ui_atlas_{n}.npk" for n in range(53)]
        finished = []

        def build(batch):
            if len(batch) > 3:
                raise MemoryError("injected allocation failure")
            finished.extend(batch)
            return [], {name: (None, []) for name in batch}

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            with patch.object(desktop_batches, "ProcessPoolExecutor",
                              side_effect=desktop_batches.BrokenProcessPool("injected worker exit")):
                _, images, stats = desktop_batches.run_batches(names, build, root, root, "v1", 2, {})
            self.assertEqual(set(images), set(names))
            self.assertEqual(finished, names)
            self.assertEqual(stats["workers"], 1)
            self.assertGreaterEqual(stats["retries"], 3)
            self.assertEqual((root / "render-count.txt").read_text(), "53/53")

    def test_interim_manifest_survives_failure_and_never_looks_finished(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            names = [f"ui_atlas_{i}.npk" for i in range(30)]

            def build(batch):
                if batch[0] == names[24]:
                    raise RuntimeError("interrupted")
                return [], {name: ({"originalSha256": "a", "patchedSha256": "b"}, []) for name in batch}

            with self.assertRaises(RuntimeError):
                desktop_batches.run_batches(names, build, root, root, "v1", 1, {})
            doc = json.loads((root / "partial-atlases.json").read_text())
            self.assertEqual(set(doc["patches"]), set(names[:24]))
            self.assertGreater(doc["ocr"]["pending"], 0)
            self.assertFalse((root / "activity-atlases.json").exists())

    def test_resuming_render_does_not_start_a_second_ocr_pass(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            name = "ui_atlas_event.npk"
            (root / name).write_bytes(b"fixture")
            with patch.object(ocr, "scan_batch", side_effect=AssertionError("Repeated foreground scan")):
                rules, status = ocr.scan_new_images(root, [name], {}, lambda *_: False, None,
                    root / "state.json", None, None, serial=True, defer=True)
            self.assertEqual(rules, {})
            self.assertEqual(status["pending"], 1)

    def test_single_atlas_allocation_pressure_can_back_off_to_one_sprite(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            atlas = "ui_atlas_event.npk"
            (root / atlas).write_bytes(b"test")
            (root / "terms.json").write_text("{}", encoding="utf8")
            chunks = []

            def constrained(*args):
                chunks.append(args[-1])
                if chunks[-1] > 1:
                    raise MemoryError()
                return {atlas: {"sprites": {"ok": ["hash", []]}}}

            with patch.object(ocr, "scan_batch", side_effect=constrained):
                result, status = ocr.scan_new_images(
                    root, [atlas], {}, lambda *_: False, None, root / "state.json",
                    root / "terms.json", None, serial=True, finish=True)
            self.assertGreater(chunks[0], 1)
            self.assertEqual(chunks[-1], 1)
            self.assertEqual(status["pending"], 0)
            self.assertIn("ok", result[atlas])

    def test_interrupted_batch_reuses_only_verified_results(self):
        names = [f"ui_atlas_{n}.npk" for n in range(28)]
        digest = lambda b: hashlib.sha256(b).hexdigest()
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            dest = root / "result"
            dest.mkdir()
            for name in names:
                (root / name).write_bytes(name.encode())
            calls = []

            def build(batch):
                if len(calls) == 24:
                    raise RuntimeError("injected interruption")
                result = {}
                for name in batch:
                    calls.append(name)
                    src = (root / name).read_bytes()
                    data = src + b"-ok"
                    desktop_batches.atomic_bytes(dest / name, data)
                    result[name] = (dict(originalSha256=digest(src), patchedSha256=digest(data)), [])
                return [], result

            def run():
                return desktop_batches.run_batches(names, build, root, dest, "v1", 1, {names[2]: ["new"]} if changed else {})

            changed = False
            with self.assertRaisesRegex(RuntimeError, "injected interruption"):
                run()
            self.assertEqual(len(calls), 24)
            with (dest / "render-progress.jsonl").open("ab") as file:
                file.write(b'\n{"key":"v1",')
            (dest / names[0]).write_bytes(b"corrupt")
            (root / names[1]).write_bytes(b"updated")
            (dest / names[3]).unlink()
            changed = True
            calls.clear()
            _, restored, stats = run()
            self.assertEqual(stats["resumed"], 20)
            self.assertEqual(calls, names[:4] + names[24:])
            self.assertEqual(len(restored), len(names))

    def test_single_atlas_continues_after_completed_sprites(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            atlas = "ui_atlas_event.npk"
            (root / atlas).write_bytes(b"fake")
            (root / "terms.json").write_text("{}", encoding="utf8")
            definition = SimpleNamespace(m_SpriteAtlas=SimpleNamespace(m_FileID=0))
            sprites = {f"button_{i}": SimpleNamespace(read=lambda: definition) for i in range(5)}
            seen = []

            def recognize(_jobs, pending, _dir, outcomes, *_):
                name, sprite, *_ = pending[0]
                seen.append(sprite)
                if sprite == "button_2" and seen.count(sprite) == 1:
                    raise ocr.TimeoutExpired("injected", 1)
                outcomes[name]["sprites"][sprite] = ["hash", []]

            def scan():
                return ocr.scan_new_images(root, [atlas], {}, lambda *_: False, None, root / "state.json",
                                           root / "terms.json", None, serial=True)

            with patch.object(ocr, "BATCH_SIZE", 4), patch.object(ocr.UnityPy, "load"), \
                    patch.object(ocr, "sprite_objects", return_value=sprites), \
                    patch.object(ocr, "sprite_pixels", return_value=Image.new("RGBA", (100, 30))), \
                    patch.object(ocr, "queue_image"), patch.object(ocr, "_recognize_batch", side_effect=recognize):
                self.assertEqual(scan()[1]["pending"], 1)
                rules, status = scan()
                self.assertEqual(status["pending"], 0)
                self.assertEqual(set(rules[atlas]), set(sprites))
                self.assertEqual(seen, ["button_0", "button_1", "button_2", "button_2", "button_3", "button_4"])

    def test_disk_backed_glossary_and_overrides(self):
        with tempfile.TemporaryDirectory() as directory:
            db = Path(directory) / "terms.sqlite"
            conn = sqlite3.connect(db)
            conn.executescript("""
                CREATE TABLE identity_info(memory TEXT);
                INSERT INTO identity_info VALUES ('abc');
                CREATE TABLE image(source TEXT, target TEXT);
                INSERT INTO image VALUES ('돌아가기', '返回');
                CREATE TABLE line(source TEXT, original TEXT, target TEXT);
                INSERT INTO line VALUES ('게임종료', '게임 종료', '退出游戏');
            """)
            conn.close()
            verify_index(db, "ABC")
            with self.assertRaises(ValueError):
                verify_index(db, "def")
            terms = Lookup(db, "image")
            self.assertEqual(terms["돌아가기"], "返回")
            self.assertEqual(terms.lines["게임종료"], ("게임 종료", "退出游戏"))
            terms.update({"돌아가기": "返回上页"})
            self.assertEqual(terms.get("돌아가기"), "返回上页")
            self.assertNotIn("게임", terms)
            import desktop_lookup
            desktop_lookup._sessions.connection.close()
            desktop_lookup._sessions.path = None

    def test_town_menus_and_logout_are_text_scenes(self):
        for name in ("townhudbuttonui", "towncustomhudbuttonui", "townhudinfoui", "perioditemlistpopupui",
                     "unionperioditemlistpopupui", "characterselectui"):
            self.assertTrue(is_ui_scene(f"ui_scene_{name}.npk"))
            self.assertFalse(is_ui_scene(f"ui_scene_{name}.unity.npk"))

    def test_window_dictionary_rejects_ambiguous_and_incompatible_entries(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "memory").write_text(json.dumps({
                "1": {"a": ["알림", "通知"], "b": ["날짜 {0}", "日期"], "c": ["의뢰", "委托"]},
                "2": {"a": ["알림", "提示"]}}), encoding="utf8")
            (root / "glossary").write_text("{}", encoding="utf8")
            (root / "scene").write_text("[]", encoding="utf8")
            table = scene_translations(root / "scene", root / "glossary", root / "memory", {})
            self.assertFalse(table.get("알림"))
            self.assertNotIn("날짜 {0}", table)
            self.assertEqual(table.get("의뢰"), "委托")

    def test_reviewed_scene_tokens_and_event_labels(self):
        path = Path(__file__).resolve().parents[1] / "tools" / "config" / "scene" / "event-window-text.json"
        labels = json.loads(path.read_text(encoding="utf-8-sig"))
        for source, target in labels:
            with self.subTest(source=source):
                self.assertEqual(TEXT_TOKENS.findall(source), TEXT_TOKENS.findall(target), source)
        pairs = dict(labels)
        for source, target in [("신청 취소", "取消申请"), ("투표 완료", "投票完成"),
                               ("다시 선택하기", "重新选择"), ("모험단명으로 입력", "按冒险团名称输入"),
                               ("수수료 10% 포함", "含手续费（10%）")]:
            self.assertEqual(pairs[source], target)
        limit = next(value for key, value in labels if key.startswith("최대 축적량 5,000"))
        self.assertIn("5,000", limit)


if __name__ == "__main__":
    unittest.main()
