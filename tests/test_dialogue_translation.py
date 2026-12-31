"""Unseen Korean labels, dialogue layout and offline candidate validation."""
from pathlib import Path
import sys
import unittest
from unittest.mock import Mock, patch

from PIL import Image, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from desktop_image_ocr import ImageTerms
from detected_text import render_line
from ocr_consensus import read_dialogue_row
from offline_translation import OfflineTranslator, complete_line, eligible, safe_translation
from smart_image_ocr import _dialogue
from ui_translation import _formal_possessive, translate_ui


class SpeechTests(unittest.TestCase):
    def test_short_predicates_need_context(self):
        for text in ("축제 보러 가기", "보물 찾기", "오늘은 쉬어야지?", "그건 내 거 아니야.",
                     "마법의 '비밀' 문을 열어주세요", "여기서 기다려야지!"):
            with self.subTest(text=text):
                self.assertTrue(complete_line(text))
        for text in ("아수라", "검은 기사", "마법의 숲에서", "100 가기", "보러", "그 사람의"):
            with self.subTest(text=text):
                self.assertFalse(complete_line(text))
        for text in ("마법의 '문", "모험가 %s님", "보상 ‘50' 지급", "상점 <b>이동</b>"):
            self.assertFalse(eligible(text))

    def test_action_and_polarity_survive_translation(self):
        self.assertFalse(safe_translation("여길 떠나지 마.", "离开这里。"))
        self.assertFalse(safe_translation("여길 떠나지 마.", "不得不离开这里。"))
        self.assertTrue(safe_translation("여길 떠나지 마.", "别离开这里。"))
        self.assertFalse(safe_translation("상점 바로가기", "商店"))
        self.assertTrue(safe_translation("상점 바로가기", "前往商店"))
        self.assertFalse(safe_translation("적이 들어오지 못하게 저지해야 한다.", "敌人不得不进入。"))

    def test_alternatives_are_checked_against_the_original(self):
        text = "여기서 떠나지 마!"
        model = OfflineTranslator(None)
        model.translate = Mock(return_value={text: "别走！"})
        model.alternatives[text] = ["快离开这里！", "不要离开这里！"]
        model.confirm = Mock(side_effect=lambda pairs: {s:t for s,t in pairs.items() if t != "别走！"})
        result = translate_ui([text], model, ImageTerms({}, {}), {})
        self.assertEqual(result, {text: "不要离开这里！"})
        self.assertNotIn("快离开这里！", str(model.confirm.call_args_list))

    def test_pronoun_expansion_needs_two_parallel_possessors(self):
        self.assertEqual(_formal_possessive("쟤들 집이랑 내 집을 비교하지 마."),
                         "그들의 집과 내 집을 비교하지 마.")
        self.assertEqual(_formal_possessive("얘들 가구랑 우리 가구를 비교하지 마."),
                         "그들의 가구와 우리 가구를 비교하지 마.")
        self.assertIsNone(_formal_possessive("얘들 가구랑 내 집을 비교하지 마."))


class RowTests(unittest.TestCase):
    def setUp(self):
        self.image = Image.new("RGBA", (120, 48))
        pen = ImageDraw.Draw(self.image)
        for y in (3, 27):
            for x in range(12, 110, 14):
                pen.rectangle((x, y, x+5, y+15), fill="white")
        self.hits = [("그 검을", .97, (11, 2, 107, 20)), ("버리지 마.", .96, (11, 26, 107, 45))]

    def test_whole_row_recovers_missing_glyph_but_never_reorders_words(self):
        reader = Mock()
        reader.read_text.side_effect = [("내 검을 버리지 마.", .96)]*4 + [("내 것을 버리지 마.", .99)]*2
        parts = [("버리지 마", .98, (60, 0, 110, 20)), ("내", .96, (1, 0, 15, 20))]
        self.assertEqual(read_dialogue_row(self.image, reader, parts), "내 검을 버리지 마.")
        reader.read_text.side_effect = [("버리지 마 내 검을", .99)]*6
        self.assertIsNone(read_dialogue_row(self.image, reader, parts))
        reader.read_text.side_effect = [("내 검을 버리지 마.", .99), ("내 것을 버리지 마.", .97)]*3
        self.assertIsNone(read_dialogue_row(self.image, reader, parts))

    def test_join_requires_plain_transparent_rows_and_no_unrelated_numbers(self):
        with patch("smart_image_ocr.read_dialogue_row", side_effect=["그 검을", "버리지 마."]):
            plans = _dialogue(self.image, self.hits, ImageTerms({}, {}), Mock())
            self.assertEqual(plans[0]["source"], "그 검을 버리지 마.")
            self.assertTrue(plans[0]["wrap"])
        for image, hits in ((self.image, [*self.hits, ("150", .99, (0, 0, 15, 20))]),
                            (Image.new("RGBA", self.image.size, "white"), self.hits)):
            self.assertIsNone(_dialogue(image, hits, ImageTerms({}, {}), Mock()))
        font = Path("C:/Windows/Fonts/msyhbd.ttc")
        if font.exists():
            result = render_line(self.image, dict(plans[0], translation="请不要丢弃那把剑。"), font)
            for y in (0, 24):
                self.assertIsNotNone(result.crop((0, y, 120, y+24)).getbbox())
