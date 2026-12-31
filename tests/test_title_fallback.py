"""A translated heading must never destroy a separate subtitle ribbon."""

from pathlib import Path
import sys
import unittest
from unittest.mock import Mock, patch

from PIL import Image, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from activity_titles import _banner_reading, heading, paint_heading
from offline_translation import OfflineTranslator


class Glossary(dict):
    lines = {}


class TitleFallbackTests(unittest.TestCase):
    title = "신비한 봄 축제"
    subtitle = "함께 축제를 즐겨주세요"

    def setUp(self):
        self.image = Image.new("RGBA", (360, 144))
        pen = ImageDraw.Draw(self.image)
        pen.rectangle((28, 5, 330, 87), fill="#efa544")
        pen.rectangle((12, 94, 347, 140), fill="#721a48")
        pen.rectangle((82, 107, 278, 125), fill="white")
        self.model = Mock(titles=set())
        self.model.translate.return_value = {self.subtitle: "一起享受庆典吧"}

    def plan(self, text=None, box=(79, 104, 280, 128)):
        detector = Mock()
        detector.regions.return_value = [box]
        reader = Mock()
        reader.read_text.return_value = (text or self.subtitle, .97)
        hits = [(self.title, .99, [30, 4, 332, 89]),
                (self.subtitle, .99, [80, 105, 279, 127])]
        with patch("activity_titles.captions", return_value={self.title: "神秘春日庆典"}):
            return heading(self.image, hits, detector, reader, {}, self.model, Glossary())

    def test_confirmed_subtitle_uses_translation_checks_and_its_own_box(self):
        plan = self.plan(text="함께축제를 즐겨주세요")
        self.model.translate.assert_called_once_with([self.subtitle])
        self.assertEqual(plan["translation"], "神秘春日庆典")
        label, = plan["subtitleLabels"]
        self.assertEqual(label["translation"], "一起享受庆典吧")
        self.assertEqual(label["engine"], "detector-model")
        self.assertGreaterEqual(label["box"][1], plan["box"][3])
        self.assertLess(label["box"][2], self.image.width)

    def test_ambiguous_or_duplicate_views_do_not_authorize_translation(self):
        for options in (dict(text="함께 축제를 즐겨보세요"), dict(box=(80, 105, 279, 127))):
            with self.subTest(options=options):
                plan = self.plan(**options)
                self.assertTrue(plan["unresolvedSubtitle"])
                self.assertNotIn("subtitleLabels", plan)
                self.model.translate.assert_not_called()

    def test_rejected_subtitle_preserves_all_ribbon_pixels(self):
        # A spurious quantity invalidates this translation under normal checks.
        self.model.translate.return_value = {self.subtitle: "一起享受庆典吧500"}
        plan = self.plan()
        self.assertEqual(plan["unresolvedSubtitle"][0]["text"], self.subtitle)
        self.assertNotIn("subtitleLabels", plan)
        self.assertLessEqual(plan["keep"][0][1], 94)
        font = Path("C:/Windows/Fonts/msyhbd.ttc")
        if font.is_file():
            result = paint_heading(self.image, plan, font)
            self.assertNotEqual(result.tobytes(), self.image.tobytes())
            bottom = (0, 94, 360, 144)
            self.assertEqual(result.crop(bottom).tobytes(), self.image.crop(bottom).tobytes())

    def test_no_partial_erase_across_continuous_artwork(self):
        ImageDraw.Draw(self.image).rectangle((40, 85, 315, 99), fill="#37104a")
        self.assertIsNone(self.plan())
        self.model.translate.assert_not_called()

    def new_heading(self, *, scripted=False, accepted=True, other=None, connected=False):
        image = Image.new("RGBA", (360, 110))
        pen = ImageDraw.Draw(image)
        for x in range(38, 301, 48):
            pen.rectangle((x, 22, x+25, 86), fill="white")
        pen.rectangle((0, 0, 45 if connected else 12, 30), fill="orange")
        detector = Mock()
        detector.regions.return_value = [(31, 19, 309, 90)]
        reader = Mock()
        reader.read_text.return_value = (other or self.title, .98)
        model = OfflineTranslator(None)
        model.titles = {self.title} if scripted else set()
        model.translate = Mock(return_value={self.title: "神秘春日庆典"})
        model.confirm = Mock(side_effect=lambda pairs: pairs if accepted else {})
        with patch("activity_titles.captions", return_value={}):
            plan = heading(image, [(self.title, .99, [32, 20, 310, 89])], detector, reader,
                           {}, model, Glossary())
        return plan, model

    def test_script_noun_title_requires_reverse_verification(self):
        plan, model = self.new_heading(scripted=True)
        self.assertEqual(plan["translation"], "神秘春日庆典")
        model.confirm.assert_any_call({self.title: "神秘春日庆典"})
        self.assertIsNone(self.new_heading(scripted=True, accepted=False)[0])

    def test_unlisted_banner_with_punctuation_needs_whole_and_word_readings(self):
        title = "여름 대축제~"
        parts = [("여름", .99, (32, 4, 141, 90)), ("대축제~", .98, (145, 6, 328, 90))]
        whole = [("여름 대축제", .95, (30, 5, 327, 91))]
        self.assertEqual(_banner_reading(self.image, [whole, parts]), title)
        blurry = [("겨울", .81, (30, 5, 130, 91)), parts[1]]
        self.assertEqual(_banner_reading(self.image, [whole, blurry, parts]), title)
        self.assertIsNone(_banner_reading(self.image, [parts, parts]))
        self.assertIsNone(_banner_reading(self.image, [parts, [("겨울 대축제", .96, whole[0][2])]]))
        detector, reader = Mock(), Mock()
        detector.regions.return_value = [whole[0][2], (79, 104, 280, 128)]
        reader.read_text.side_effect = [(whole[0][0], .95), (self.subtitle, .97)]*3
        self.model.translate.side_effect = lambda words: {s: {title: "夏日庆典～", self.subtitle: "一起享受庆典吧"}[s]
                                                          for s in words}
        with patch("activity_titles.captions", return_value={}):
            plan = heading(self.image, parts+[(self.subtitle, .99, [80, 105, 279, 127])],
                           detector, reader, {}, self.model, Glossary())
        self.assertEqual(plan["translation"], "夏日庆典～")
        self.assertEqual(plan["subtitleLabels"][0]["translation"], "一起享受庆典吧")

    def test_unlisted_title_only_replaces_confirmed_isolated_text(self):
        plan, model = self.new_heading()
        self.assertEqual(plan["style"], "detected")
        self.assertGreater(plan["box"][0], 12)
        model.confirm.assert_any_call({self.title: "神秘春日庆典"})
        for options in (dict(other="신비한 겨울 축제"), dict(connected=True), dict(accepted=False)):
            with self.subTest(options=options):
                self.assertIsNone(self.new_heading(**options)[0])
