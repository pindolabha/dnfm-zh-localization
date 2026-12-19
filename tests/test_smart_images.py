"""Regression tests for new artwork. No live game or network access required."""
import json
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from PIL import Image, ImageDraw, ImageFont

sys.path.insert(0, str(Path(__file__).resolve().parents[1]/"tools"))
from activity_titles import match_caption
from atlas_discovery import is_search_image
from atlas_geometry import bind_local, local_packing, same_visible_art
import desktop_image_ocr as ocr
from desktop_batches import memory_error
from image_detector import local_detector
from image_localization import render
from korean_lines import local_reader, ocr_model_root
from offline_translation import OfflineTranslator, eligible, lookup_label, safe_translation
from smart_image_ocr import _angled_tag, _join, recognize_batch, ui_phrases


class SmartImageTest(unittest.TestCase):
    def test_model_location_respects_developer_settings_only_outside_bundle(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder).resolve()
            settings = root / "settings.json"
            with patch("korean_lines.__file__", str(root / "tools/korean_lines.py")):
                self.assertEqual(ocr_model_root(), root / "output/models")
                settings.write_text('{"storageRoot": null}', encoding="utf-8")
                self.assertEqual(ocr_model_root(), root / "output/models")
                storage = root / "本地 资料"
                settings.write_text(json.dumps({"storageRoot": str(storage)}), encoding="utf-8-sig")
                self.assertEqual(ocr_model_root(), storage / "workspace/output/models")
                settings.write_text('{"storageRoot": "relative"}', encoding="utf-8")
                with self.assertRaises(ValueError):
                    ocr_model_root()
                with patch.object(sys, "_MEIPASS", str(root / "bundle"), create=True):
                    self.assertEqual(ocr_model_root(), root / "bundle")
                    with patch.object(sys, "frozen", True, create=True), patch.object(
                            sys, "executable", str(root / "worker/DnfmImageBuilder.exe")):
                        self.assertEqual(ocr_model_root(), root / "worker/ocr-models")

    def test_short_equipment_titles_cannot_drop_result(self):
        glossary = ocr.ImageTerms({}, {})
        self.assertEqual(lookup_label("계승성공", glossary, ui_phrases()), "继承成功")
        self.assertEqual(lookup_label("티어유지", glossary, ui_phrases()), "维持品级")
        self.assertFalse(safe_translation("티어유지", "泰国"))
        self.assertFalse(safe_translation("계승 실패", "继承成功"))
        self.assertTrue(safe_translation("계승 실패", "继承失败"))

    def test_angled_tag_requires_shape_and_single_confident_reading(self):
        tag = Image.new("RGBA", (82, 82))
        ImageDraw.Draw(tag).polygon([(0,49),(49,0),(80,0),(0,80)], fill="#a14968")
        mark = ("모험단", .99, [31,35,84,54])
        with patch("smart_image_ocr.find_lines", return_value=[mark]) as ocr_lines:
            result = _angled_tag(tag, None, None, {})
            self.assertEqual((result["angle"], result["translation"]), (-45, "冒险团"))
            ocr_lines.return_value = [mark, mark]
            self.assertIsNone(_angled_tag(tag, None, None, {}))
            ocr_lines.reset_mock()
            self.assertIsNone(_angled_tag(Image.new("RGBA", (82,82),"white"), None, None, {}))
            ocr_lines.assert_not_called()

    def test_deferred_ocr_keeps_valid_labels_and_does_not_double_count(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            name = "ui_atlas_unseen.npk"
            src = root/name
            src.write_bytes(b"atlas")
            stat = src.stat()
            stamp = [stat.st_size, stat.st_mtime_ns, ocr._file_hash(src)]
            cache = root/"cache.json"
            saved = {"sprites": {"first": ["f", [["first", "完成", "clear", None, None, "#fff"]]]},
                     "modelRetry": True}
            for row in (dict(outcome=saved), dict(outcome=None, resume=dict(next=40,data=saved))):
                cache.write_text(json.dumps({name: dict(stamp=stamp, **row)}), encoding="utf-8")
                automatic, status = ocr.scan_new_images(root,[name],{},lambda *_:False,None,cache,None,None,
                                                       defer=True, translator=OfflineTranslator(None))
                self.assertEqual(automatic[name], saved["sprites"])
                self.assertEqual(status["pending"],1)
                self.assertEqual(status["modelLabels"],0)
            src.write_bytes(b"updated")
            automatic, status = ocr.scan_new_images(root,[name],{},lambda *_:False,None,cache,None,None,
                                                   defer=True, translator=OfflineTranslator(None))
            self.assertNotIn(name, automatic)

    def test_unfamiliar_file_is_not_blocked_by_page_name(self):
        self.assertTrue(is_search_image("ui_rawimage_totallyunknown.npk"))
        self.assertTrue(is_search_image("ui_atlas_yr48_other.npk"))
        self.assertFalse(is_search_image("sound_foo.npk"))

    def test_foreign_pointer_with_local_packing_and_ambiguous_owner(self):
        layout = SimpleNamespace(texture=SimpleNamespace(m_FileID=0))
        atlas = SimpleNamespace(m_RenderDataMap=[("abc", layout)])
        obj = SimpleNamespace(type=SimpleNamespace(name="SpriteAtlas"), read=lambda: atlas)
        def attempt(objects):
            s = SimpleNamespace(m_SpriteAtlas=SimpleNamespace(m_FileID=8), m_RenderDataKey="abc")
            return bind_local(s, local_packing(SimpleNamespace(objects=objects))), s
        self.assertFalse(attempt([])[0])
        self.assertFalse(attempt([obj, obj])[0])
        ok, sprite = attempt([obj])
        self.assertTrue(ok)
        self.assertIs(sprite.m_SpriteAtlas.deref_parse_as_object(), atlas)
        layout.texture.m_FileID = 3
        self.assertFalse(attempt([obj])[0])

    def test_invisible_colors_and_small_dxt_rounding_are_not_a_new_title(self):
        a = Image.new("RGBA", (780, 128), (52, 22, 13, 255))
        b = Image.new("RGBA", a.size, (53, 20, 15, 255))
        ImageDraw.Draw(a).rectangle((0,0,96,8), fill=(124,4,200,0))
        ImageDraw.Draw(b).rectangle((0,0,96,8), fill=(0,0,0,0))
        self.assertTrue(same_visible_art(a,b))
        ImageDraw.Draw(b).rectangle((730,52,732,58), fill="white")
        self.assertFalse(same_visible_art(a,b))
        self.assertFalse(same_visible_art(a, a.crop((0,0,5,5))))

    def test_ocr_fragments_join_by_row_not_by_detection_order(self):
        hits = [("보상", .98, [94,0,130,19]), ("레벨", .98, [44,0,90,19]),
                ("보상", .99, [93,24,131,47]), ("300", .98, [0,0,40,19])]
        self.assertEqual([v[0] for v in _join(hits)], ["300 레벨 보상", "보상"])

    def test_stylized_heading_uses_only_unique_caption_with_same_numbers(self):
        terms = {"새로운 모험의 시작 25": "新冒险25"}
        self.assertEqual(match_caption(["새로운 모험의 샤작 25"], terms)[1], "新冒险25")
        self.assertIsNone(match_caption(["새로운 모험의 시작 26"], terms))
        self.assertIsNone(match_caption(["새로운 모험의 샤작 25"], {**terms, "새로운 모험의 제작 25": "其他25"}))

    def test_model_must_not_change_numbers_format_codes_or_script(self):
        self.assertTrue(eligible("매일 선물을 받으세요!"))
        self.assertFalse(eligible("<color=#101010>매일 선물</color>"))
        self.assertFalse(eligible("일일 도전 {0} 포인트"))
        self.assertTrue(safe_translation("오늘 120개 획득", "今天获得120个"))
        for text in ("今天获得100个", "获得120개", "120", "获得120个!!!", "获得120个%s", "⁇ 登记120"):
            self.assertFalse(safe_translation("오늘 120개 획득", text), text)

    def test_bad_model_is_optional_and_does_not_lose_known_labels(self):
        with tempfile.TemporaryDirectory() as td:
            mt = OfflineTranslator(td)
            self.assertFalse(mt.translate(["내일 또 만나요"]))
            self.assertTrue(mt.failure)
        self.assertTrue(memory_error(RuntimeError("ONNX: bad allocation")))
        self.assertTrue(memory_error(RuntimeError("mkl_malloc: failed to allocate memory")))
        self.assertFalse(memory_error(ValueError("unknown texture")))

    def test_changed_file_with_same_size_bypasses_published_cache(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp)
            name="ui_atlas_totallynew.npk"
            original=root/name
            original.write_bytes(b"abcd")
            cache=root/"cache.json"
            terms=root/"terms.json"
            terms.write_text("{}", encoding="utf-8")
            snap={name: {"size":4, "sha256":ocr._file_hash(original),
                        "outcome":{"sprites":{}, "review":[], "errors":0}}}
            def scan():
                return ocr.scan_new_images(root,[name],{},lambda *_:False,None,cache,terms,None,
                                           snapshot=snap, finish=True)
            with patch.object(ocr,"scan_batch",return_value={name:{"sprites":{}, "review":[], "errors":0}}) as worker:
                self.assertEqual(scan()[1]["pending"],0)
                worker.assert_not_called()
                original.write_bytes(b"efgh")
                cache.unlink()
                self.assertEqual(scan()[1]["pending"],0)
                worker.assert_called_once()
                scan()
                worker.assert_called_once()

    def test_native_allocation_failure_is_actually_retried_next_pass(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp)
            name="ui_atlas_unknown.npk"
            (root/name).write_bytes(b"a")
            terms=root/"terms.json"
            terms.write_text("{}",encoding="utf-8")
            mt=OfflineTranslator(None)
            def scan():
                return ocr.scan_new_images(root,[name],{},lambda *_:False,None,root/"state.json",terms,None,
                                           serial=True,finish=True,translator=mt)
            replies=[{name:{"sprites":{}, "modelRetry":True}},{name:{"sprites":{}}}]
            with patch.object(ocr,"scan_batch",side_effect=replies) as worker, patch.object(ocr,"local_reader",return_value=None):
                self.assertEqual(scan()[1]["pending"], 1)
                self.assertEqual(scan()[1]["pending"], 0)
                self.assertEqual(worker.call_count, 2)

    def test_new_button_new_filename_no_dictionary_or_old_coordinates(self):
        font_path=Path("C:/Windows/Fonts/msyhbd.ttc")
        korean=Path("C:/Windows/Fonts/malgunbd.ttf")
        if not (korean.is_file() and font_path.is_file()):
            self.skipTest("UI test fonts unavailable")
        detector=local_detector()
        reader=local_reader()
        if not detector or not reader:
            self.skipTest("Local OCR models unavailable")
        source="내일 또 만나요"
        self.assertNotIn(source.replace(" ",""), ui_phrases())
        label=Image.new("RGBA",(385,95),"#F2C79A")
        ImageDraw.Draw(label).text((192,47),source,anchor="mm",font=ImageFont.truetype(str(korean),34),fill="#452420")
        fake=SimpleNamespace(titles=set(),failure="",translate=lambda words:{w:"明天再见" for w in words})
        glossary=ocr.ImageTerms({}, {})
        glossary.models=(detector,reader,fake)
        outputs={"file":{"sprites":{},"review":[],"errors":0}}
        recognize_batch([("file","Unknown_999","test",label,{})],outputs,glossary,font_path)
        rule=outputs["file"]["sprites"]["Unknown_999"][1][0]
        self.assertEqual(rule[1],"明天再见")
        self.assertEqual(rule[6]["engine"],"detector-model")
        result=render(label,rule[6],font_path)
        self.assertNotEqual(result.tobytes(),label.tobytes())
        self.assertEqual(result.crop((0,0,45,95)).tobytes(),label.crop((0,0,45,95)).tobytes())


if __name__ == "__main__":
    unittest.main()
