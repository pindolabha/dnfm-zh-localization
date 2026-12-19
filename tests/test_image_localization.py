import hashlib
import json
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest

from PIL import Image, ImageChops, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from image_localization import (
    approved_rules, cover_ink, export_previews, memory_labels, pixel_hash,
    plan, render, replace_approved_image, translations,
)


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

    def test_accepts_single_color_ink_on_a_smooth_button_background(self):
        image = Image.new("RGBA", (120, 48))
        for y in range(image.height):
            for x in range(image.width):
                image.putpixel((x, y), (100 + x // 2, 80 + x // 3, 50, 255))
        draw = ImageDraw.Draw(image)
        draw.rectangle((35, 14, 48, 33), fill="white")
        draw.rectangle((55, 14, 70, 20), fill="white")
        self.assertEqual(plan(detected(image), image, GLOSSARY)["style"], "smooth")
        image.putpixel((52, 21), (10, 240, 20, 255))
        self.assertEqual(plan(detected(image), image, GLOSSARY)["reason"], "background-or-extra-artwork")

    def test_validates_glossary(self):
        self.assertEqual(GLOSSARY["보상 받기"], "领取奖励")
        with self.assertRaises(ValueError):
            translations({"받기": "领取", " 받기 ": "获取"})
        with self.assertRaises(ValueError):
            translations({"받기": "领取\n奖励"})

    def test_memory_reuse_requires_agreement_and_keeps_numbers(self):
        memory = {
            "1": {"common": ["구매", "购买"], "conflict": ["받기", "领取"], "count": ["1일차", "第2天"],
                  "variable": ["{0} 받기", "{0} 领取"]},
            "2": {"common": ["구매", "购买"], "conflict": ["받기", "获取"]},
        }
        self.assertEqual(memory_labels(memory, {"구매", "받기", "1일차", "{0} 받기"}), {"구매": "购买"})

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

    def test_approval_merges_existing_rules_and_pins_both_images(self):
        original = sample()
        replacement = original.copy()
        replacement.putpixel((35, 14), (0, 0, 0, 0))
        row = {**detected(original), "decision": "preview", "box": [30, 10, 75, 38], "translation": "领取",
               "originalImage": "original.png", "chineseImage": "replacement.png", "chineseSha256": pixel_hash(replacement)}
        key = f"{row['atlas']}/{row['sprite']}"
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            original.save(directory / "original.png")
            replacement.save(directory / "replacement.png")
            path = directory / "report.json"
            path.write_text(json.dumps({"format": "dnfm-offline-image-localization-v1", "images": [row]}), encoding="utf-8")
            rules, baseline = approved_rules(path, [key], {row["atlas"]: ["Old_", [["Label", "旧", "preserve"]]]}, {})
            prefix, entries = rules[row["atlas"]]
            self.assertEqual((prefix, entries[0][0]), ("", "Old_Label"))
            self.assertEqual(baseline[row["atlas"]][row["sprite"]], pixel_hash(original))
            self.assertEqual(pixel_hash(replace_approved_image(original, entries[1])), pixel_hash(replacement))
            with self.assertRaisesRegex(ValueError, "already controls"):
                approved_rules(path, [key], rules, baseline)
            with self.assertRaisesRegex(ValueError, "original changed"):
                replace_approved_image(replacement, entries[1])
            original.save(directory / "replacement.png")
            with self.assertRaisesRegex(ValueError, "pixels changed"):
                replace_approved_image(original, entries[1])

    def test_approval_rejects_unrendered_or_out_of_bounds_replacements(self):
        original = sample()
        replacement = original.copy()
        replacement.putpixel((1, 1), (255, 0, 0, 255))
        row = {**detected(original), "decision": "review", "box": [30, 10, 75, 38], "translation": "领取",
               "originalImage": "original.png", "chineseImage": "replacement.png"}
        key = f"{row['atlas']}/{row['sprite']}"
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            original.save(directory / "original.png")
            replacement.save(directory / "replacement.png")
            path = directory / "report.json"
            report = {"format": "dnfm-offline-image-localization-v1", "images": [row]}
            path.write_text(json.dumps(report), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "Only rendered"):
                approved_rules(path, [key], {}, {})
            row["decision"] = "preview"
            path.write_text(json.dumps(report), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "declared bounds"):
                approved_rules(path, [key], {}, {})

    def test_automatic_selection_skips_cover_and_existing_rules(self):
        original = sample()
        replacement = original.copy()
        replacement.putpixel((35, 14), (0, 0, 0, 0))
        base = {**detected(original), "decision": "preview", "box": [30, 10, 75, 38], "translation": "领取",
                "originalImage": "original.png", "chineseImage": "replacement.png", "packable": True}
        rows = [{**base, "style": "smooth"}, {**base, "sprite": "Cover", "style": "cover"},
                {**base, "sprite": "Manual", "style": "flat"}, {**base, "sprite": "Unsupported", "style": "flat", "packable": False}]
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            original.save(directory / "original.png")
            replacement.save(directory / "replacement.png")
            path = directory / "report.json"
            path.write_text(json.dumps({"format": "dnfm-offline-image-localization-v1", "images": rows}), encoding="utf-8")
            rules, baseline = approved_rules(path, [], {base["atlas"]: ["", [["Manual", "旧", "preserve"]]]},
                                             {}, automatic=True)
            self.assertEqual([r[0] for r in rules[base["atlas"]][1]], ["Manual", "PlainBtn"])
            self.assertEqual(set(baseline[base["atlas"]]), {"PlainBtn"})


if __name__ == "__main__":
    unittest.main()
