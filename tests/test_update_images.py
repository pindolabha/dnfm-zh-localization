"""Future update regressions. All samples are generated locally."""
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace as Obj
import unittest
from unittest.mock import Mock, patch

from PIL import Image, ImageDraw

TOOLS = Path(__file__).resolve().parents[1] / "tools"
sys.path.insert(0, str(TOOLS))
import desktop_image_ocr as ocr
import image_checks
from activity_titles import translate_caption
from atlas_discovery import is_search_image
from atlas_geometry import standalone_textures
from event_scene_text import _equivalent_caption, is_ui_scene, scene_label
from image_detector import find_lines
from detected_text import _number_layout, _plain_background, _translucent_panel, render_line
from image_patterns import compound, phrase_patterns, productive_actions, productive_parts, templates, fill_pattern
from image_reuse import evidence, RecipeIndex, reviewed_art
from offline_translation import ModelMismatch, OfflineTranslator, complete_line, consistent_terms, lookup_label, safe_translation
from ocr_consensus import resolve
from smart_image_ocr import _join, _stacked_phrases, _trailing_symbol, recognize_batch
from ui_translation import anchors, compositional_label, translate_ui
from title_variants import recover_titles

spec = importlib.util.spec_from_file_location("builder", TOOLS / "Build-ActivityAtlases.py")
builder = importlib.util.module_from_spec(spec)
spec.loader.exec_module(builder)
snapshot_spec = importlib.util.spec_from_file_location("image_snapshot", TOOLS / "Build-ImageSnapshot.py")
snapshot = importlib.util.module_from_spec(snapshot_spec)
snapshot_spec.loader.exec_module(snapshot)


def digest(image):
    return hashlib.sha256(image.tobytes()).hexdigest()


def label(name="old", text="领取奖励", box=(24, 20, 119, 41)):
    return [name, text, "ocr-label", None, "#000000", "#ffffff",
            dict(source="보상 받기", translation=text, box=list(box), style="detected", engine="detector-terms")]


def record(image, rule, unresolved=False):
    name = rule[0]
    return dict(outcome={"sprites": {name: [digest(image), [rule]]},
                         "proofs": {name: evidence(image, [rule])},
                         "review": [{"sprite": name}] if unresolved else []})


class UpdateImagesTest(unittest.TestCase):
    def test_narrow_badge_uses_proportional_digits_without_truncation(self):
        font = Mock()
        font.getbbox.return_value = (0, 3, 105, 36)
        font.getlength.return_value = 25
        with patch("detected_text._font", return_value=font):
            result = _number_layout("第15阶段", "test.ttf", 25, 30, 3, 0)
            self.assertIsNotNone(result)
            font.getbbox.assert_called_once_with("第15阶段", stroke_width=0)
            self.assertEqual(result[-1], (25, 10))
            self.assertIsNone(_number_layout("第15阶段", "test.ttf", 17, 30, 3, 0))
            self.assertIsNone(_number_layout("第15阶段", "test.ttf", 25, 18, 3, 0))
            for invalid in ("这个框过窄", "第1阶段\n全部", "15", "15%"):
                self.assertIsNone(_number_layout(invalid, "test.ttf", 25, 30, 3, 0))

    @unittest.skipUnless(Path("C:/Windows/Fonts/msyhbd.ttc").is_file(), "Windows Chinese font required")
    def test_small_stage_numbers_preserve_pixels_outside_original_box(self):
        font = Path("C:/Windows/Fonts/msyhbd.ttc")
        for w, h, text in [(23, 13, "第8阶段"), (25, 12, "第15阶段"), (29, 14, "第15阶段")]:
            image = Image.new("RGBA", (50, 38), "#333333")
            box = (7, 5, 7+w, 5+h)
            result = render_line(image, dict(translation=text, box=box, ink="#ffffff", erase="alpha"), font)
            self.assertIsNotNone(result)
            self.assertIsNotNone(result.crop(box).getbbox())
            result.paste(image.crop(box), box)
            self.assertEqual(image.tobytes(), result.tobytes())

    def test_missing_required_materials_and_fees_cannot_be_inverted(self):
        self.assertFalse(safe_translation("필요한 재료가 없습니다", "不需要材料"))
        self.assertTrue(safe_translation("필요한 재료가 없습니다", "缺少所需材料"))
        self.assertFalse(safe_translation("무료로 사용 가능", "可以使用"))
        self.assertFalse(safe_translation("추가 해금할 수 있습니다", "可以额外收费"))
        self.assertTrue(safe_translation("유료 서비스입니다", "这是付费服务"))
        for text in ("재료를 선택한 경우", "이 버튼을 통해", "아이템을 구매 시,", "새로운 장비를 얻게 되면"):
            self.assertFalse(complete_line(text))
        terms = Obj(lines={}, patterns={"verb:가입":"加入"})
        model = Mock()
        source = "즉시 가입 할 수 있습니다."
        model.translate.return_value = {source:"可以立即订阅。"}
        self.assertFalse(translate_ui([source], model, terms, {}))

    def test_reverse_scoring_reuses_model_and_drops_low_support_without_retry(self):
        model = OfflineTranslator("local-model")
        model.vocab = Obj(encode=lambda s, out_type: list(s))
        model.model = engine = Mock()
        engine.score_batch.return_value = [Obj(log_probs=[-100, -1., -1.]), Obj(log_probs=[0., -5., -4.])]
        source = {"새로운 선물": "新礼物", "다른 선물": "不同的礼物"}
        for _ in range(2):
            self.assertEqual(model.confirm(source), {"새로운 선물": "新礼物"})
        engine.score_batch.assert_called_once()
        a, b = engine.score_batch.call_args.args
        self.assertEqual(a[0], ["__zh__", "新", "礼", "物", "</s>"])
        self.assertEqual(b[0], ["__ko__", *"새로운 선물", "</s>"])
        self.assertFalse(model.failure)
        # A different final sentence must not inherit a cached decision.
        engine.score_batch.side_effect = MemoryError()
        self.assertEqual(model.confirm({"새로운 선물": "新赠礼"}), {})
        self.assertEqual(model.failed_requests, 1)
        self.assertTrue(model.failure)

    def test_multiword_noun_is_a_single_protected_span(self):
        source = "내가 모은 축제의 함성"
        terms = Obj(lines={"축제의함성": ("축제의 함성","庆典的欢呼"), "축제": ("축제","庆典")},
                    patterns={"^축제":"庆典"})
        self.assertEqual(anchors(source, terms, {}), [(source.index("축제"), len(source), "庆典的欢呼")])
        self.assertNotIn("庆典的欢呼", [t for _,_,t in anchors(source+"소리", terms, {})])

    def test_existing_caption_values_are_verified_without_rejecting_localized_dates(self):
        for source, expected in [("2주마다 1회", "每两周一次"), ("1차 필터", "一级筛选"),
                                 ("2026.04.23 06시", "2026年4月23日 6:00"),
                                 ("1일 1회", "每日1次"), ("1,200골드", "1200金币")]:
            self.assertEqual(scene_label(source, {source:expected}), expected)
        for source, bad in [("2개 필요", "需要5个"), ("총 150개", "共计"),
                            ("남은 횟수", "剩余次数5"), ("3개 9회", "9个3次"), ("횟수 {0}", "次数 {1}")]:
            self.assertIsNone(scene_label(source, {source:bad}))
        self.assertEqual(scene_label("1회 이상 획득 시", {"1회 이상 획득 시":"多次获得时"}), "至少1次获得时")

    def test_matching_actions_allow_word_order_but_never_vote_on_an_ambiguous_term(self):
        terms = {"등록":"登记", "장비":"装备", "성공":"成功"}
        def choose(text, *variants):
            return _equivalent_caption(text, variants, terms)
        self.assertEqual(choose("전투시작", "开始战斗", "战斗开始"), "开始战斗")
        self.assertEqual(choose("장비 등록", "装备登记", "登记装备"), "登记装备")
        self.assertEqual(choose("등록 성공", "成功登记", "登记成功"), "登记成功")
        self.assertEqual(choose("달빛의 여신", "月光女神", "月光的\n女神"), "月光女神")
        self.assertIsNone(choose("장비 등록", "装备登记", "登记装备", "卸下装备"))
        self.assertIsNone(choose("장비 등록", "登记装备", "登记装备", "升级装备"))
        self.assertIsNone(choose("장비 등록", "装备登记", "登记装备{0}"))
        self.assertIsNone(choose("쿠폰 등록", "登记优惠券", "优惠券登记"))

    def test_snapshot_does_not_pin_a_stale_or_partial_scan(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)/"ui_atlas_spring.npk"
            path.write_bytes(b"old")
            sha = hashlib.sha256(b"old").hexdigest()
            stamp = [3, 10, sha]
            def check(outcome, **kwargs):
                return snapshot.verified_record(path, dict(stamp=stamp, outcome=outcome, **kwargs), {}, {})
            self.assertEqual(check({}), {"size": 3, "sha256": sha, "outcome": {}})
            for field in ("scanRetry", "modelRetry", "waiting", "retryOnly", "errors",
                          "retryDetection", "failure", "modelUnavailable"):
                with self.assertRaisesRegex(ValueError, "Incomplete scan"):
                    check({field: 1})
            with self.assertRaisesRegex(ValueError, "Incomplete scan"):
                check({}, resume={"next": 1})
            path.write_bytes(b"new")
            with self.assertRaisesRegex(ValueError, "changed"):
                check({})

    def test_changed_model_bytes_are_required_after_an_integrity_error(self):
        source = "내일 또 만나요"
        for exc, retry in [(ModelMismatch("model.bin"), False), (MemoryError(), True)]:
            model = OfflineTranslator("local-model")
            with patch.object(model, "_start", side_effect=exc) as start:
                plan = dict(source=source, translation=None, style="detected", box=[8,4,119,38], engine="detector-model")
                img = Image.new("RGBA", (132,42), "black")
                row = {"sprites": {}, "review": [], "errors": 0}
                terms = ocr.ImageTerms({}, {})
                terms.models = (None, None, model)
                with patch("smart_image_ocr.proposals", return_value=([plan], [])):
                    recognize_batch([("file", "btn", digest(img), img, {})], {"file": row}, terms, None)
                self.assertEqual(model.retryable, retry)
                self.assertEqual(bool(row.get("waiting")), retry)
                self.assertEqual(ocr._needs_retry(row), retry)
                self.assertEqual(bool(row.get("modelUnavailable")), not retry)
                start.assert_called_once()

    def test_ui_discovery_is_independent_of_event_or_window_suffix(self):
        for name in ("ui_scene_futurewindow2.npk", "ui_scene_new_sublayer.npk", "ui_prefab_newdialog.npk",
                     "ui_prefab.npk", "prefabs_ui.npk", "prefabs_ui_panel.npk"):
            self.assertTrue(is_ui_scene(name))
            self.assertFalse(is_search_image(name))
        for name in ("ui_futuregallery_card.npk", "ui_freetypeimage_event.npk", "sprite_ugui_button.npk",
                     "sprite_interface.npk", "sprite_interface3_hud.npk"):
            self.assertTrue(is_search_image(name))
            self.assertFalse(is_ui_scene(name))
        for name in ("ui_shader_new.npk", "ui_mesh.npk", "ui_animation.npk", "ui_material.npk",
                     "ui_scene_test.unity.npk", "sprite_ugui_spine.npk", "sound.npk", "prefabs_ui_x.unity.npk",
                     "prefabs_uikit.npk", "sprite_interfaces.npk", "sprite_interface2_x.unity.npk"):
            self.assertFalse(is_ui_scene(name) or is_search_image(name))

    def test_dense_sheet_processes_every_row_including_the_last(self):
        im = Image.new("RGBA", (240, 800), "#bacdef")
        reader, detector = Mock(), Mock()
        regions = [(10,20*i,180,20*i+16) for i in range(40)]
        detector.regions.return_value = regions + [regions[-1]]
        reader.read_text.return_value = ("입장 가능", .99)
        hits = find_lines(im, detector, reader)
        self.assertEqual(len(hits), len(regions))
        self.assertEqual(hits[-1][2], list(regions[-1]))

    def test_learned_phrases_keep_word_order_and_require_three_agreeing_examples(self):
        table = {"장비":"装备", "상점":"商店", "정보":"信息", "보상":"奖励", "마법":"魔法",
                 "장비보기":"查看装备", "상점보기":"查看商店", "정보보기":"查看信息"}
        terms = Obj(lines={k: (k,v) for k,v in table.items()})
        terms.patterns = phrase_patterns(terms.lines)
        self.assertEqual(terms.patterns["word:#보기"], "查看#")
        self.assertEqual(compound("보상 보기", terms), "查看奖励")
        self.assertIsNone(compound("보기 보상", terms))
        terms.lines["보상보기"] = ("보상 보기", "奖励一览")
        self.assertNotIn("word:#보기", phrase_patterns(terms.lines))
        self.assertEqual(compositional_label("장비 구매 가능", terms), None)

    def test_complete_scene_counters_and_markup_survive_without_partial_sentences(self):
        terms = {"남은 시간": "剩余时间", "주간 횟수": "每周次数", "항마력": "抗魔值", "보스": "领主",
                 "구매": None, "버튼": "开关{1}"}
        expected = {
            "남은 시간:15시간": "剩余时间:15小时",
            "남은 시간:<color=#FF1010>5</color>일": "剩余时间:<color=#FF1010>5</color>天",
            "주간 횟수 2/2회": "每周次数 2/2次",
            "항마력 : 32,924": "抗魔值 : 32,924",
            "주간 횟수 {0}/{1}회": "每周次数 {0}/{1}次",
            "<color=#FF00FF>보스</color>": "<color=#FF00FF>领主</color>",
            "15시간 03분 08초": "15小时 03分钟 08秒",
            "99999+개": "99999+个",
            "9,999원": "9,999韩元",
            "3위": "3名",
            "보스\n항마력 +1": "领主\n抗魔值 +1",
        }
        for source, target in expected.items():
            self.assertEqual(scene_label(source, terms), target, source)
        for source in ("보스 3 정체불명", "구매", "구매: 3개", "보스<color=#ff0000>항마력</color>",
                       "2027.12.19일", "보스 {ID}", "버튼: 4", "남은 시간 3일 + 알수없음", "<foo=보스>4개</foo>"):
            self.assertIsNone(scene_label(source, terms), source)

    def test_protected_nouns_survive_particles_and_model_reordering_is_rejected(self):
        source = "오늘 던전에서 획득한 코인"
        glossary = Obj(lines={"던전": ("던전","地下城"), "던전에서": ("던전에서","在地下城"),
                              "코인": ("코인","硬币")}, patterns={"$던전":"地下城", "$코인":"硬币"})
        self.assertEqual([s[2] for s in anchors(source, glossary, {})], ["地下城","硬币"])
        self.assertFalse(anchors("던전왕과 코인왕", glossary, {}))
        masked = "오늘 731에서 획득한 842"
        for translation, accepted in (("今天在731获得的842", True), ("今天在842获得的731", False),
                                      ("今天在731获得", False), ("731 842 18", False)):
            translator = Mock()
            translator.translate.side_effect = [{source: "今天在丹麦获得的硬币"}, {masked: translation}]
            actual = translate_ui([source,source], translator, glossary, {})
            self.assertEqual(actual, {source: "今天在地下城获得的硬币"} if accepted else {})
            self.assertEqual(translator.translate.call_args.args[0], [masked])

    def test_action_requires_multiple_forms_and_agreement_in_distinct_sentences(self):
        pairs = [("골드를 소모하면", "消耗金币后"), ("재료를 소모하면", "消耗材料后"),
                 ("포인트를 소모하고", "消耗积分并"), ("티켓 소모하기", "消耗门票"),
                 ("소모한 아이템", "消耗的道具"), ("열쇠를 소모합니다", "消耗钥匙")]
        slots = {"word:소모#": "消耗#"}
        self.assertEqual(productive_actions(pairs, {}, slots), {"verb:소모": "消耗"})
        self.assertFalse(productive_actions(pairs, {}, {}))
        self.assertFalse(productive_actions(pairs, {"소모": ("소모", "购买")}, slots))
        self.assertFalse(productive_actions(pairs[:4]*3, {}, slots))
        self.assertFalse(productive_actions([(f"{n}개 소모하기", f"消耗{n}个") for n in range(10)], {}, slots))
        self.assertFalse(productive_actions(pairs + [("티켓을 소모합니다", "赠送门票"),
                                                    ("쿠폰을 소모합니다", "发放券")], {}, slots))

    def test_action_is_protected_separately_from_the_object(self):
        glossary = Obj(lines={"피로도": ("피로도", "疲劳值"), "친구": ("친구","好友"),
                              "던전": ("던전","地下城"), "코인": ("코인","硬币")},
                       patterns={"verb:소모": "消耗", "verb:획득": "获得", "verb:초대": "邀请"})
        self.assertEqual(compositional_label("오늘 소모한 피로도", glossary), "今天消耗的疲劳值")
        self.assertEqual(compositional_label("어제 던전에서 획득한 코인", glossary), "昨天在地下城获得的硬币")
        self.assertEqual(compositional_label("친구를 초대하세요!", glossary), "邀请好友!")
        for source in ("친구 초대하세요!", "어제 모르는곳에서 획득한 코인", "오늘 소모하지 않은 피로도",
                       "이름없는아이템을 소모하세요", "피로도 획득하지 마세요"):
            self.assertIsNone(compositional_label(source, glossary))
        source = "오늘 많이 소모한 피로도"
        model = Mock()
        model.translate.return_value = {source: "今天收到的疲劳值"}
        self.assertFalse(translate_ui([source], model, glossary, {}))
        model.translate.return_value = {source: "今天大量消耗的疲劳值"}
        self.assertEqual(translate_ui([source], model, glossary, {}), model.translate.return_value)

    def test_model_cannot_turn_a_friend_into_a_chapter_or_year(self):
        terms = Obj(lines={"친구": ("친구","好友")}, patterns={"^친구":"好友"})
        source = "친구를 초대하세요!"
        for bad in ("第731章邀请你!", "731年邀请你!", "第731号请你!"):
            for other, expected in (("邀请律师!", {source:"邀请好友!"}), ("请律师回来!", {}), ("邀请!", {})):
                translator = Mock()
                translator.translate.side_effect = [
                    {source:"邀请朋友!"}, {"731를 초대하세요!":bad},
                    {"의사를 초대하세요!":"邀请医生!", "변호사를 초대하세요!":other}]
                self.assertEqual(translate_ui([source], translator, terms, {}), expected)

    def test_control_repacked_as_a_sprite_can_use_its_scene_caption(self):
        glossary = ocr.ImageTerms({"페이즈": "阶段"}, {})
        glossary.patterns = {"^페이즈": "阶段"}
        glossary.captions = {"초기화": "重置", "나가기": "离开", "횟수 5": "次数 6", "골드": "<b>金币</b>"}
        self.assertEqual(lookup_label("나가기", glossary), "离开")
        self.assertEqual(lookup_label("초기화", glossary), "重置")
        self.assertEqual(lookup_label("[페이즈17]", glossary), "[阶段17]")
        self.assertIsNone(lookup_label("횟수 5", glossary))
        self.assertIsNone(lookup_label("골드", glossary))
        glossary.captions.update({"80레벨": "80等级", "80레벨 달성보상": "80等级达成奖励",
                                  "80레벨 달성 보상": " 80等级达成奖励"})
        self.assertEqual(lookup_label("80레벨", glossary), "80级")
        for spelling in ("80레벨 달성보상", "80레벨 달성 보상", "80레벨달성보상"):
            self.assertEqual(lookup_label(spelling, glossary), "达到80级奖励")

    def test_future_script_titles_go_through_the_same_glossary_and_protection(self):
        glossary = ocr.ImageTerms({"던전": "地下城", "입장": "进入"}, {})
        glossary.patterns = {"^던전":"地下城"}
        translator = Mock()
        self.assertEqual(translate_caption("제78회", glossary, {}, translator), ("第78届", False))
        translator.translate.assert_not_called()
        source = "던전에서 만나요"
        translator.translate.side_effect = [{source: "在丹麦见"}, {"731에서 만나요": "在731见"}]
        self.assertEqual(translate_caption(r"던전에서\n만나요", glossary, {}, translator), ("在地下城见", True))

    def test_reviewed_content_renames_never_inherit_clear_or_conflicting_rules(self):
        im = Image.new("RGBA", (180,48), "#204153")
        digest1 = digest(im)
        shape = [*im.size, digest1]
        seed = {"a": {"approved": {"title": shape}}, "b": {"approved": {"other": shape}}}
        locks = {"a": {"title": digest1}, "b": {"other": digest1}}
        words = {"a": {"title": [label("title")]}}
        def lookup():
            return RecipeIndex(approved=reviewed_art(seed, words, locks, {})).lookup("new", digest1, im)[0]
        self.assertEqual(lookup(), [label("new")])
        words["b"] = {"other": [label("other", "另一个译名")]}
        self.assertFalse(lookup())
        words.pop("b")
        words["a"]["title"][0][2] = "clear"
        self.assertFalse(lookup())
        words["a"]["title"][0][2] = "panel"
        locks["a"]["title"] = "changed"
        self.assertFalse(lookup())

    def test_scan_reports_its_own_phase_and_counter_failure_is_nonfatal(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            terms, meter = root/"terms.json", root/"recognition-count.txt"
            terms.write_text("{}", "utf8")
            name = "ui_atlas_large.npk"
            (root/name).write_bytes(b"atlas")
            def run(n):
                return ocr.scan_new_images(root, [name], {}, lambda *_: False, None, root/f"cache{n}.json",
                                           terms, None, serial=True, finish=True, progress_path=meter)
            with patch.object(ocr, "scan_batch", return_value={name:{"sprites": {}, "errors": 0}}):
                run(1)
                self.assertEqual(meter.read_text(), "1/1/0")
                with patch.object(ocr, "atomic_bytes", side_effect=PermissionError("busy")):
                    _, status = run(2)
                self.assertEqual(status["pending"], 0)

    def test_retry_only_the_untranslated_box_without_running_detection_again(self):
        model = Obj(failure="mkl_malloc: failed to allocate memory", translate=lambda _: {})
        im = Image.new("RGBA", (280,80), "#334455")
        known = label("old")[6]
        source = "내일 또 만나요"
        unseen = dict(source=source, translation=None, style="detected", box=[130,18,261,54], engine="detector-model")
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            cache, terms = root/"saved.json", root/"terms.json"
            name = "ui_atlas_dynamic.npk"
            (root/name).write_bytes(b"current")
            terms.write_text("{}", "utf8")
            obj = Obj(read=lambda: Obj(m_Rect=Obj(width=280, height=80), m_SpriteAtlas=Obj(m_FileID=0)))
            def run():
                return ocr.scan_new_images(root, [name], {}, lambda *_: False, None, cache, terms, None,
                                           serial=True, finish=True, translator=model)
            with patch.object(ocr, "local_reader", return_value=object()), \
                    patch.object(ocr, "local_detector", return_value=object()), \
                    patch.object(ocr.UnityPy, "load"), patch.object(ocr, "sprite_objects", return_value={"old":obj}), \
                    patch.object(ocr, "sprite_pixels", return_value=im), \
                    patch("smart_image_ocr.proposals", return_value=([known, unseen], [])) as detect, \
                    patch("smart_image_ocr.render_checked", return_value=im), \
                    patch("image_localization.render", return_value=im):
                original, status = run()
                self.assertEqual((status["pending"], status["waitingLabels"]), (1, 1))
                self.assertEqual(len(original[name]["old"][1]), 1)
                model.failure = ""
                model.translate = lambda batch: {x:"明天再见" for x in batch}
                result, status = run()
                self.assertEqual((status["pending"], status["waitingLabels"]), (0, 0))
                self.assertEqual([r[1] for r in result[name]["old"][1]], ["领取奖励", "明天再见"])
                self.assertEqual(run()[0], result)
                detect.assert_called_once()

    def test_learn_noun_order_only_from_multiple_exact_pairs(self):
        words = {"특별": "特殊", "선물": "礼物", "상자": "箱子", "보상": "奖励",
                 "특별선물": "特殊礼物", "특별상자": "特殊箱子", "황금": "黄金"}
        terms = Obj(lines={k: (k, v) for k, v in words.items()})
        terms.patterns = productive_parts(terms.lines)
        self.assertEqual(terms.patterns["^특별"], "特殊")
        self.assertEqual(compound("‘특별’ 보상", terms), "特殊奖励")
        self.assertIsNone(compound("황금 상자", terms))
        self.assertIsNone(compound("보상 특별", terms))
        self.assertIsNone(compound("특별 보상 123", terms))
        terms.lines.update({"특별보상": ("특별 보상", "特别奖")})
        self.assertEqual(compound("특별 보상", terms), "特别奖")

    def test_compounds_do_not_copy_specialized_standalone_context(self):
        terms = {"현재": "当前加成", "스테이지": "关卡", "피로도": "疲劳值", "장비": "装备",
                 "현재피로도": "当前加成疲劳值", "현재장비": "当前加成装备"}
        for src, dst in zip(("서버", "채널", "시간", "속성", "레벨", "순위", "가격", "시즌"),
                            ("服务器", "频道", "时间", "属性", "等级", "排名", "价格", "赛季")):
            terms.update({src:dst, "현재"+src:"当前"+dst})
        lines = {s:(s,t) for s,t in terms.items()}
        labels = Obj(lines=lines, patterns=productive_parts(lines))
        self.assertEqual(compound("현재 스테이지", labels), "当前关卡")
        self.assertEqual(compound("현재 장비", labels), "当前加成装备")
        self.assertEqual(lines["현재"][1], "当前加成")
        del lines["현재시즌"]
        self.assertEqual(productive_parts(lines)["^현재"], "当前加成")

    def test_overlapping_word_boxes_require_evidence_from_the_full_line(self):
        areas = [("새로운 선물이 드", .83, [3,10,177,50]), ("도착합니다", .99, [155,10,307,50])]
        read = Mock(return_value=("새로운 선물이 도착합니다", .98))
        self.assertEqual(_join(areas, reread=read), [("새로운 선물이 도착합니다", .98, [3,10,307,50])])
        read.return_value = ("새로운 선물이 도착합니다 1", .99)
        self.assertEqual(len(_join(areas, reread=read)), 2)
        read.return_value = ("도착합니다", .99)
        self.assertEqual(len(_join(areas, reread=read)), 2)

    def test_stacked_labels_require_exact_text_and_aligned_geometry(self):
        terms = ocr.ImageTerms({"새로운 보상 받기": "领取新奖励"}, {})
        top = ("새로운", .98, [20,10,90,32])
        bottom = ("보상 받기", .95, [8,36,102,58])
        self.assertEqual(list(_stacked_phrases([top, bottom], terms)),
                         [("새로운 보상 받기", .95, [8,10,102,58])])
        for second in [("미션 보상", .95, bottom[2]), ("보상 받기", .96, [60,36,154,58]),
                       ("보상 받기", .95, [8,48,102,70]), ("보상 받기", .62, bottom[2])]:
            self.assertEqual(list(_stacked_phrases([top, second], terms)), [top, second])

    def test_sparse_icon_is_never_in_the_erase_rectangle(self):
        im = Image.new("RGBA", (140,32), "#352e33")
        draw = ImageDraw.Draw(im)
        draw.rectangle((0, 5, 117, 26), fill="white")
        draw.rectangle((122, 20, 133, 25), fill="yellow")
        reader = Mock()
        reader.read_text.return_value = ("보상상자", .95)
        terms = ocr.ImageTerms({"보상상자":"奖励箱"}, {})
        args = ("보상상자스", .84, (0,0,*im.size), im, terms, reader)
        self.assertEqual(_trailing_symbol(*args)[2], [0,0,118,32])
        reader.read_text.side_effect = [("보상상자", .95), ("보상상자스", .89)]
        self.assertIsNone(_trailing_symbol(*args))
        draw.rectangle((122, 4, 137, 21), fill="yellow")
        self.assertIsNone(_trailing_symbol(*args))

    def test_syllable_runner_up_requires_multiple_independent_votes(self):
        im = Image.new("RGBA", (125,32), "black")
        class Alternatives:
            def __init__(self, votes):
                self.votes = votes
            def read_options(self, *_):
                self.votes -= 1
                return "뒤틀리결착", .83, [("뒤틀린결착", .10)] if self.votes >= 0 else []
        def decision(count):
            return resolve("뒤틀리결착", .83, (0,0,*im.size), im, Alternatives(count),
                           {"뒤틀린결착": "扭曲联结"}.get, {})
        self.assertEqual(decision(2), ("뒤틀린결착", "扭曲联结"))
        self.assertEqual(decision(1), (None, None))

    def test_qualifier_translation_cannot_truncate_the_item_name(self):
        glossary = ocr.ImageTerms({}, {})
        model = Mock(failure="")
        model.translate.return_value = {"단일타입": "单型"}
        glossary.models = (None, None, model)
        term = dict(source="화이트 임페리얼오라(단일타입)", noun="白色帝国光环", modifier="단일타입",
                    translation=None, style="detected", box=[0,0,280,48], engine="detector-model")
        im = Image.new("RGBA", (280,48), "black")
        outcome = {"bundle": dict(sprites={}, review=[], errors=0)}
        with patch("smart_image_ocr.proposals", return_value=([term], [])), \
                patch("smart_image_ocr.render_checked", return_value=im):
            recognize_batch([("bundle", "badge", digest(im), im, {})], outcome, glossary, None)
        model.translate.assert_called_once_with(["단일타입"])
        self.assertEqual(outcome["bundle"]["sprites"]["badge"][1][0][1], "白色帝国光环（单型）")

    def test_plain_buttons_use_their_own_background_not_the_next_row(self):
        import numpy as np
        im = Image.new("RGBA", (170,62), "#24354b")
        ImageDraw.Draw(im).rectangle((40,12,85,49), fill="white")
        rgba = np.asarray(im)
        rails = rgba[:,[0,-1],:].copy()
        self.assertTrue(_plain_background(rgba, rails))
        rails[:30,0,:3] = 255
        self.assertFalse(_plain_background(rgba, rails))
        self.assertFalse(_plain_background(rgba, np.zeros_like(rails)))

    def test_learn_only_unambiguous_whole_numeric_lines(self):
        patterns = templates([
            ("{0}단계 목표", "{0}阶段目标"),
            ("{0}분 {1}초", "{0}分{1}秒"),
            ("1번 칸", "第1栏"), ("2번 칸", "第2栏"),
            ("제1회", "第1届"), ("{0}번 {1}개", "{1}个{0}次"),
            ("{0}개 남음", "剩余{0}个"), ("{0}개남음", "还剩{0}件"),
            ("{0}일 남음", "未填写天数"), ("{0}회 완료", "完成{0}次<color>")])
        self.assertEqual(fill_pattern("51단계목표", patterns), "51阶段目标")
        self.assertEqual(fill_pattern("15분 02초", patterns), "15分02秒")
        self.assertEqual(fill_pattern("27번 칸", patterns), "第27栏")
        for unknown in ("제4회", "6번 2개", "3개 남음", "5일 남음", "1회 완료", "새 1단계 목표", "5 1단계 목표"):
            self.assertIsNone(fill_pattern(unknown, patterns), unknown)
        glossary = ocr.ImageTerms({}, {})
        glossary.patterns = patterns
        self.assertEqual(lookup_label("51단계 목표", glossary), "51阶段目标")
        glossary["51단계 목표"] = "第51阶段"
        self.assertEqual(lookup_label("51단계 목표", glossary), "第51阶段")
        self.assertEqual(lookup_label("제37회", glossary), "第37届")

    def test_independent_controls_are_never_one_sentence(self):
        words = ["특별 보상", "공략 가이드", "보상 상세", "레이드 상점"]
        hits = [(word, .98, [i*36, 6, i*36+32, 18]) for i, word in enumerate(words)]
        self.assertEqual([text for text, *_ in _join(hits[::-1], set(words).__contains__)], words)
        self.assertEqual(len(_join(hits[:2], set(words + [" ".join(words[:2])]).__contains__)), 1)

    def test_multiview_logo_is_unique_and_never_changes_numbers(self):
        image = Image.new("RGBA", (160, 46), "black")
        phrases = {"마일리지샵": ("마일리지 샵", "积分商城")}
        reader = Mock()
        reader.read_text.side_effect = [("M일리지샵", .94), ("M일리지샴", .9), ("사일리지샴", .93)] * 2
        self.assertEqual(resolve("사일리지샴", .93, (0, 0, *image.size), image, reader,
                                 lambda _: None, phrases)[1], "积分商城")
        reader.read_text.side_effect = None
        reader.read_text.return_value = ("9단계 목표", .99)
        self.assertEqual(resolve("8단계 목표", .87, (0, 0, *image.size), image, reader,
                                 {"9단계 목표": "9阶段目标"}.get, {}), (None, None))
        # A dictionary containing both alternatives must not bypass consensus.
        known = {"8단계 목표": "8阶段目标", "9단계 목표": "9阶段目标"}.get
        self.assertEqual(resolve("8단계 목표", .99, (0, 0, *image.size), image, reader, known, {}), (None, None))
        reader.read_text.return_value = ("8단계 목표", .97)
        self.assertEqual(resolve("8단계 목표", .95, (0, 0, *image.size), image, reader, known, {})[1], "8阶段目标")
        reader.read_text.return_value = ("5일", .97)
        self.assertEqual(resolve("5일", .95, (0, 0, *image.size), image, reader, {"5일": "5天"}.get, {})[1], "5天")

    def test_no_blind_machine_translation_of_partial_names(self):
        for phrase in ("사일리지샴", "증명의", "돌아 온", "법부이 지원4", "보상근배로!", "화이트임페리얼오라(단일타입)",
                       "게임 오버", "마를다스리는자", "추출에 필요한", "바람의나라 30주년 기념!", "있습니다.", "있어요!"):
            self.assertFalse(complete_line(phrase), phrase)
        for phrase in ("지금 바로 참여하세요", "내일 또 만나요", "오늘도 좋은 하루", "친구를 초대하세요!"):
            self.assertTrue(complete_line(phrase), phrase)
        terms = {"아바타": ("아바타", "装扮")}
        self.assertFalse(consistent_terms("아바타 선택하기", "选择阿瓦塔", terms))
        self.assertTrue(consistent_terms("아바타 선택하기", "选择装扮", terms))
        self.assertFalse(safe_translation("중복 입장 불가", "重复入口火"))
        self.assertTrue(safe_translation("중복 입장 불가", "不可重复进入"))
        translator = Mock()
        self.assertEqual(translate_ui(["게임 오버"], translator, Obj(lines={}), {}), {})
        translator.translate.assert_not_called()
        terms = Obj(lines={"키리": ("키리","凯丽"), "보조장비": ("보조장비","辅助装备")})
        self.assertEqual(compositional_label("키리의 보조장비", terms), "凯丽的辅助装备")
        self.assertIsNone(compositional_label("키리의 장비모양", terms))

    def test_reuse_follows_pixels_not_sprite_name_and_detects_conflicts(self):
        original = Image.new("RGBA", (280, 98), "#d3be47")
        item = record(original, label())
        index = RecipeIndex({"atlasA": item})
        same, retained = index.lookup("renamed", digest(original), original)
        self.assertEqual(same, [label("renamed")])
        self.assertFalse(retained)
        same[0][6]["box"][0] = 0
        self.assertEqual(index.lookup("renamed", digest(original), original)[0][0][6]["box"][0], 24)
        reshaped = Image.frombytes("RGBA", (140,196), original.tobytes())
        self.assertEqual(index.lookup("renamed", digest(reshaped), reshaped), ([], []))
        contradictory = RecipeIndex({"a": item, "b": record(original, label(text="其他"))})
        self.assertEqual(contradictory.lookup("renamed", digest(original), original), ([], []))
        partial = RecipeIndex({"a": record(original, label(), unresolved=True)})
        self.assertFalse(partial.lookup("other", digest(original), original)[0])

    def test_changing_the_background_keeps_the_line_but_one_extra_digit_invalidates_it(self):
        original = Image.new("RGBA", (280, 98), "#d3be47")
        index = RecipeIndex({"a": record(original, label())})
        changed = original.copy()
        changed.putpixel((240, 74), (255, 90, 20, 255))
        self.assertEqual(index.lookup("old", digest(changed), changed), ([], [label()[6]]))
        changed.putpixel((122, 27), (255, 0, 40, 255))
        self.assertEqual(index.lookup("old", digest(changed), changed), ([], []))

    def test_reusing_a_line_does_not_suppress_detection_of_new_labels(self):
        img = Image.new("RGBA", (280, 98), "#d3be47")
        term = label()[6]
        other = label(text="完成", box=(145, 20, 214, 41))[6]
        result = {"file": {"sprites": {}, "errors": 0, "review": []}}
        glossary = ocr.ImageTerms({}, {})
        glossary.models = (None, None, Obj(translate=lambda batch: {}))
        with patch("smart_image_ocr.proposals", return_value=([other], [])) as propose, \
                patch("smart_image_ocr.render_checked", return_value=img):
            recognize_batch([("file", "old", digest(img), img, {"retained": [term]})], result, glossary, None)
        self.assertEqual(propose.call_args.kwargs["previous"], [term])
        self.assertEqual(len(result["file"]["sprites"]["old"][1]), 2)
        self.assertEqual(result["file"]["reusedRegions"], 1)

    def test_content_change_with_same_size_and_times_bypasses_local_cache(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            name = "ui_atlas_hotfix.npk"
            path, cache, terms = root/name, root/"cache.json", root/"terms.json"
            path.write_bytes(b"same1")
            when = path.stat().st_mtime_ns
            terms.write_text("{}", "utf8")
            def run():
                return ocr.scan_new_images(root, [name], {}, lambda *_: False, None, cache, terms, None,
                                           serial=True, finish=True)
            with patch.object(ocr, "scan_batch", return_value={name: {"sprites": {}, "review": [], "errors": 0}}) as scan:
                run()
                path.write_bytes(b"same2")
                os.utime(path, ns=(when, when))
                run()
                self.assertEqual(scan.call_count, 2)
                os.utime(path, ns=(when, when+5_000_000))
                run()
                self.assertEqual(scan.call_count, 2)

    def test_bad_records_are_isolated_and_a_temporary_error_is_not_cached_forever(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            cache, terms = root/"state.json", root/"terms.json"
            terms.write_text("{}", "utf8")
            a, b = "ui_atlas_fresh.npk", "ui_atlas_ready.npk"
            for name in [a, b]:
                (root/name).write_bytes(name.encode())
            good = {b: {"stamp": [4, 0, ocr._file_hash(root/b)], "outcome": {"sprites": {}}}}
            cache.write_text(json.dumps({**good, a: {"stamp": None}}), "utf8")
            cache.with_suffix(".progress.jsonl").write_text('{"'+b+'":null}\n{"unfinished":', "utf8")
            def run():
                return ocr.scan_new_images(root, [a,b], {}, lambda *_: False, None, cache, terms, None,
                                           serial=True, finish=True)
            with patch.object(ocr, "scan_batch", side_effect=[{a: {"errors": 1}}, {a: {"errors": 0}}]) as scan:
                self.assertEqual(run()[1]["pending"], 1)
                self.assertEqual(scan.call_args.args[1], [a])
                self.assertEqual(run()[1]["pending"], 0)
                self.assertEqual(run()[1]["pending"], 0)
                self.assertEqual(scan.call_count, 2)

    def test_permanent_read_error_does_not_loop_or_remove_successful_sprites(self):
        data = dict(errors=1, sprites={"one": ["digest", []]})
        ocr._finish_scan(data, {})
        self.assertTrue(ocr._needs_retry(data))
        next_pass = dict(errors=1, sprites={"two": ["digest", []]})
        ocr._finish_scan(next_pass, data)
        self.assertFalse(ocr._needs_retry(next_pass))
        self.assertEqual(set(next_pass["sprites"]), {"one", "two"})

    def test_translucent_inpainting_preserves_the_background_alpha(self):
        import numpy as np
        im = Image.new("RGBA", (110, 30), (95, 65, 35, 88))
        ImageDraw.Draw(im).rectangle((8, 5, 97, 23), fill="white")
        repaired = _translucent_panel(np.asarray(im))
        self.assertIsNotNone(repaired)
        self.assertEqual(repaired.getchannel("A").getextrema(), (88, 88))
        im.putalpha(Image.new("L", im.size))
        self.assertIsNone(_translucent_panel(np.asarray(im)))

    def test_residual_retries_same_area_and_never_caches_an_unchanged_crop(self):
        im = Image.new("RGBA", (280, 98), "white")
        changed = im.copy()
        ImageDraw.Draw(changed).rectangle((55, 23, 110, 40), fill="black")
        reader = Mock()
        reader.read_text.side_effect = [("보상 받기", .98), ("보상받기", .98), ("", 0)]
        status, p = {}, label()[6]
        with patch("image_checks.render", return_value=changed) as attempt:
            self.assertIsNotNone(image_checks.render_checked(im, p, None, reader, status))
            self.assertEqual(attempt.call_count, 2)
        self.assertEqual(p["box"], [24, 20, 119, 41])
        self.assertEqual(p["erase"], "inpaint")
        self.assertEqual(status["redrawnLabels"], 1)
        with patch("image_checks.render", return_value=im):
            self.assertIsNone(image_checks.render_checked(im, label()[6], None, None, status))
        self.assertEqual(status["residualLabels"], 1)
        self.assertFalse(image_checks._matches("특별 보상", "보상 채널"))

    def test_bad_sprite_is_skipped_without_losing_the_rest_or_unprotecting_its_pixels(self):
        source = Image.new("RGBA", (128, 32), "#345678")
        texture = Obj(image=source)
        def entry(x):
            sprite = Obj(image=source.crop((x, 0, x+64, 32)))
            rect = Obj(x=x, y=0, width=64, height=32)
            return sprite, Obj(textureRect=rect, settingsRaw=64), [label(text="ok" if not x else "too long")]
        edits = {"a": entry(0), "b": entry(64)}
        def write(_, __, original, after, allowed, *args):
            self.assertEqual(set(allowed), {"a"})
            self.assertEqual(after.getpixel((18, 16)), (255, 255, 255, 255))
            self.assertEqual(original.getpixel((84, 10)), after.getpixel((84, 10)))
        def draw(im, rule, font):
            if rule[1] == "too long":
                raise ValueError("text does not fit")
            return Image.new("RGBA", im.size, "white")
        reject = Mock()
        with patch.object(builder, "draw_label", side_effect=draw), patch.object(builder, "write_texture", side_effect=write):
            kept = builder.patch_texture(None, texture, edits, None, {}, {}, reject)
        self.assertEqual(set(kept), {"a"})
        self.assertEqual(reject.call_args.args[0], "b")
        with patch.object(builder, "draw_label", side_effect=RuntimeError("bad allocation")):
            with self.assertRaises(MemoryError):
                builder.patch_texture(None, texture, edits, None, {}, {}, reject)

    def test_oversize_ocr_box_does_not_discard_other_lines_on_the_same_sprite(self):
        original = Image.new("RGBA", (120,64), "black")
        edited = Image.new("RGBA", original.size, "red")
        rejected = Mock()
        rules = [label("page"), label("page", "下一条", (12, 41, 68, 55))]
        with patch.object(builder, "draw_label", side_effect=[ValueError("does not fit"), edited]):
            self.assertIs(builder._apply_labels(original, rules, None, rejected), edited)
        self.assertEqual(rejected.call_count, 1)
        with patch.object(builder, "draw_label", side_effect=RuntimeError("bad allocation")):
            with self.assertRaises(MemoryError):
                builder._apply_labels(original, rules, None, rejected)
        rules[0][2] = "clear"
        with patch.object(builder, "draw_label", side_effect=[edited, ValueError("does not fit")]):
            with self.assertRaises(ValueError):
                builder._apply_labels(original, rules, None, rejected)

    def test_small_title_needs_both_similar_art_and_matching_ocr_fragments(self):
        large = Image.new("RGBA", (480, 144))
        draw = ImageDraw.Draw(large)
        draw.rectangle((16, 20, 463, 123), fill="#2068cc")
        draw.rectangle((97, 38, 168, 97), fill="#ff99aa")
        small = large.resize((240,72), Image.Resampling.NEAREST)
        def attempt(text="신비한 축제", image=small, stale=False):
            row = label("large", "神秘庆典")
            row[6].update(source="신비한 봄 축제", style="heading", engine="detector-caption",
                          sections=[dict(colors=["#ffffff"]*5)])
            data = {"A":record(large, row), "B":{"outcome":{"sprites":{}, "review":[dict(
                sprite="renamed", reason="unresolved-korean", regions=[dict(text=text, box=[4,4,208,55])])]}}}
            if stale:
                data["A"]["outcome"]["sprites"]["large"][0] = "0"*64
            with patch("title_variants.captions", return_value={"신비한 봄 축제": "神秘庆典"}), \
                    patch("title_variants.render_checked", return_value=small):
                recover_titles(data, ["A"], lambda name, _: large if name == "A" else image, None)
            return data["B"]["outcome"]
        self.assertEqual(attempt()["resizedTitles"], 1)
        self.assertFalse(attempt()["review"])
        self.assertFalse(attempt("신비한 축제2")["sprites"])
        self.assertFalse(attempt("친구를 초대")["sprites"])
        self.assertFalse(attempt(stale=True)["sprites"])
        other = small.copy()
        ImageDraw.Draw(other).rectangle((45,19,83,48), fill="#076390")
        self.assertFalse(attempt(image=other)["sprites"])

    def test_raw_rows_keep_orientation_neighbours_and_stream_bounds(self):
        for fmt, mode in ((3, "RGB"), (4, "RGBA")):
            before = Image.new("RGBA", (5,3), "black")
            before.putpixel((0,0), (23, 62, 48, 255))
            after = before.copy()
            after.putpixel((1,0), (77, 55, 99, 255))
            after.putpixel((4,2), (36, 26, 83, 255))
            raw = before.transpose(Image.Transpose.FLIP_TOP_BOTTOM).convert(mode).tobytes()
            tex = Obj(m_Name="new", m_TextureFormat=fmt, m_MipCount=1, m_Width=5, m_Height=3,
                      m_StreamData=Obj(path="archive/raw.resS", offset=3, size=len(raw)),
                      object_reader=Obj(path_id=17))
            resource = Obj(bytes=b"abc"+raw+b"suffix", flags=8)
            bundle = Obj(files={"raw.resS": resource})
            neighbour = Obj(m_RenderDataKey=10, m_RD=Obj(texture=Obj(m_FileID=0, m_PathID=17),
                              textureRect=Obj(x=4,y=0,width=1,height=1)))
            builder.write_texture(bundle, tex, before, after, {}, {"other":neighbour}, {})
            result = bundle.files["raw.resS"]
            after.putpixel((4,2), before.getpixel((4,2)))
            self.assertEqual(result.flags, 8)
            self.assertEqual(result.bytes, b"abc"+after.transpose(Image.Transpose.FLIP_TOP_BOTTOM).convert(mode).tobytes()+b"suffix")
            with self.assertRaisesRegex(ValueError, "pixel layout"):
                builder.write_texture(bundle, tex, before, after, {}, {}, {})

    def test_static_textures_exclude_atlas_pages_frames_and_shared_streams(self):
        def texture(n, name="label", offset=None):
            item = Obj(m_Name=name, m_TextureFormat=12, m_MipCount=1, m_Width=60, m_Height=60,
                       m_StreamData=Obj(path="x.resS", offset=n*3600 if offset is None else offset, size=3600))
            return Obj(type=Obj(name="Texture2D"), path_id=n, read=lambda: item)
        frames = [texture(n, f"effect{n:04d}") for n in range(10)]
        still = texture(11)
        self.assertEqual(standalone_textures(Obj(objects=frames + [still])), {"Texture2D@11": still})
        self.assertFalse(standalone_textures(Obj(objects=[still, texture(12, offset=11*3600)])))
        self.assertFalse(standalone_textures(Obj(objects=[still, Obj(type=Obj(name="SpriteAtlas"))])))


if __name__ == "__main__":
    unittest.main()
