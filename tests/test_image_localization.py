import hashlib
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest

from PIL import Image, ImageChops, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from image_localization import cover_ink, export_previews, plan, render, translations


FONT = Path("C:/Windows/Fonts/msyhbd.ttc")
GLOSSARY = translations({"보상 받기": "领取奖励", "받기": "领取"})


def sample(background=(0, 0, 0, 0)):
    image = Image.new("RGBA", (120, 48), background)
    draw = ImageDraw.Draw(image)
    draw.rectangle((35, 14, 48, 33), fill="white")
    draw.rectangle((55, 14, 70, 20), fill="white")
    return image


def detected(image, name="PlainBtn", variants=("dark", "light")):
    return {"atlas": "ui_atlas_contents_event.npk", "sprite": name, "kind": "Sprite", "reviewPriority": True,
            "status": "korean", "size": list(image.size), "sha256": hashlib.sha256(image.tobytes()).hexdigest(),
            "hits": [{"text": "받기", "box": [33, 12, 72, 35], "variants": list(variants)}]}


class ImageLocalizationTest(unittest.TestCase):
    def test_plans_transparent_labels_and_opaque_buttons(self):
        transparent = sample()
        self.assertEqual(plan(detected(transparent), transparent, GLOSSARY)["style"], "transparent")
        opaque = sample((12, 56, 78, 255))
        self.assertEqual(plan(detected(opaque), opaque, GLOSSARY)["style"], "flat")

    def test_refuses_artwork_and_uncertain_text(self):
        image = sample()
        for row, reason in (
            (detected(image, "Event_Title"), "artwork-name"),
            (detected(image, variants=("dark",)), "ocr-not-confirmed"),
            ({**detected(image), "otherTextDetected": True}, "additional-text-detected"),
        ):
            self.assertEqual(plan(row, image, GLOSSARY)["reason"], reason)
        row = detected(image)
        row["hits"].append({"text": "보상 받기", "box": [33, 12, 72, 35], "variants": ["light"]})
        self.assertEqual(plan(row, image, GLOSSARY)["reason"], "conflicting-or-multiple-lines")
        self.assertEqual(plan(detected(image), image, {})["reason"], "no-verified-translation")

    def test_refuses_additional_art_and_colored_textures(self):
        image = sample()
        image.putpixel((5, 5), (255, 255, 255, 255))
        self.assertEqual(plan(detected(image), image, GLOSSARY)["reason"], "background-or-extra-artwork")
        image = sample((12, 56, 78, 255))
        ImageDraw.Draw(image).rectangle((47, 22, 57, 29), fill="red")
        self.assertEqual(plan(detected(image), image, GLOSSARY)["reason"], "background-or-extra-artwork")

    def test_validates_glossary(self):
        self.assertEqual(GLOSSARY["보상 받기"], "领取奖励")
        with self.assertRaises(ValueError):
            translations({"받기": "领取", " 받기 ": "获取"})
        with self.assertRaises(ValueError):
            translations({"받기": "领取\n奖励"})

    @unittest.skipUnless(FONT.is_file(), "Chinese preview font not installed")
    def test_renders_only_within_box_and_refuses_overflow(self):
        image = sample((12, 56, 78, 255))
        proposal = plan(detected(image), image, GLOSSARY)
        after = render(image, proposal, FONT)
        self.assertIsNotNone(after)
        self.assertEqual(image.size, after.size)
        difference = ImageChops.difference(image, after).getbbox(alpha_only=False)
        x0, y0, x1, y1 = proposal["box"]
        self.assertTrue(x0 <= difference[0] < difference[2] <= x1 and y0 <= difference[1] < difference[3] <= y1)
        self.assertIsNone(render(image, {**proposal, "translation": "领取奖励" * 12}, FONT))

    @unittest.skipUnless(FONT.is_file(), "Chinese preview font not installed")
    def test_cover_matches_ink_height_without_erasing_other_colors(self):
        image = sample((12, 56, 78, 255))
        # A separate colored mark inside the OCR rectangle must survive ink removal.
        image.putpixel((51, 23), (220, 30, 10, 255))
        proposal = plan(detected(image), image, GLOSSARY, cover=True)
        x0, y0, x1, y1 = proposal["textBox"]
        ox, oy = proposal["box"][:2]
        cleaned, _, (_, top, _, bottom) = cover_ink(image.crop(proposal["box"]), (x0 - ox, y0 - oy, x1 - ox, y1 - oy))
        self.assertEqual(cleaned.getpixel((51 - ox, 23 - oy)), (220, 30, 10, 255))
        self.assertEqual(cleaned.getpixel((35 - ox, 14 - oy)), (12, 56, 78, 255))
        result = render(image, proposal, FONT)
        self.assertIsNotNone(result)
        self.assertEqual(result.size, image.size)
        text_diff = ImageChops.difference(cleaned, result.crop(proposal["box"])).getbbox(alpha_only=False)
        self.assertLessEqual(abs((text_diff[3] - text_diff[1]) - (bottom - top)), 1)
        self.assertIsNone(render(image, {**proposal, "translation": "领取奖励" * 12}, FONT))

    @unittest.skipUnless(FONT.is_file(), "Chinese preview font not installed")
    def test_exports_both_previews_from_the_verified_original(self):
        image = sample()
        row = detected(image)
        obj = SimpleNamespace(type=SimpleNamespace(name="Sprite"), peek_name=lambda: row["sprite"],
                              read=lambda: SimpleNamespace(image=image))
        load = lambda _: SimpleNamespace(objects=[obj])
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            report = export_previews([row, {**row, "sha256": "changed"}], directory, directory, GLOSSARY, FONT, load)
            approved, stale = report["images"]
            self.assertEqual(report["decisions"], {"preview": 1, "review": 1})
            with Image.open(directory / approved["originalImage"]) as original:
                self.assertEqual(original.tobytes(), image.tobytes())
            self.assertTrue((directory / approved["chineseImage"]).is_file())
            self.assertTrue((directory / approved["comparisonImage"]).is_file())
            self.assertEqual(stale["reason"], "source-changed")
            self.assertNotIn("chineseImage", stale)


if __name__ == "__main__":
    unittest.main()
