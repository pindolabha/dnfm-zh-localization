"""Find and translate serialized UI.Component.Text fields in UI sublayers."""

import re
import struct

import UnityPy

from image_localization import HAN, normalize
from image_ocr import HANGUL, read_json
from korean_lines import compact, translate_line
from smart_image_ocr import ui_phrases
from offline_translation import lookup_label
from ui_translation import compositional_label


TEXT_LENGTH_OFFSET = 144
# Unity serialized layout of Assembly-CSharp / UI.Component.Text.
TEXT_LAYOUTS = {bytes.fromhex(value) for value in (
    "cb91181709f55a22ba66152b1257e069",
    "3d8468324bcabb55eeffffc9051ec78d",
)}
TEXT_TOKENS = re.compile(r"<[^<>]+>|\{[^{}]+\}|%[\w.]+|\\[A-Za-z]")


def is_ui_sublayer(name):
    return name.startswith("ui_scene_") and (name.endswith("_uisublayer.npk") or "_uisublayer_" in name)


def is_ui_scene(name):
    # Suffixes like "window", "window2", "ui" and "sublayer" vary by
    # release. Only text_fields() authorizes a specific component layout.
    return (name.startswith(("ui_scene_", "ui_prefab_")) and name.endswith(".npk")
            and not name.endswith(".unity.npk"))


def scene_translations(scene_path, glossary_path, memory_path, extra_terms):
    translations = {}
    if memory_path:
        for table in read_json(memory_path).values():
            for pair in table.values():
                if not isinstance(pair, list) or len(pair) != 2 or not all(isinstance(v, str) for v in pair):
                    continue
                before, after = pair
                before, after = before.replace(r"\n", "\n"), after.replace(r"\n", "\n")
                if not HANGUL.search(before) or not HAN.search(after) or HANGUL.search(after):
                    continue
                if TEXT_TOKENS.findall(before) != TEXT_TOKENS.findall(after) or "\0" in after:
                    continue
                key = normalize(before)
                translations[key] = after if key not in translations or translations[key] == after else None
    translations.update({normalize(before): after for before, after in read_json(glossary_path).items()})
    translations.update({normalize(before): after for before, after in read_json(scene_path)})
    translations.update(extra_terms)
    return translations


def text_fields(env):
    for obj in env.objects:
        if obj.type.name != "MonoBehaviour" or obj.serialized_type.old_type_hash not in TEXT_LAYOUTS:
            continue
        raw = obj.get_raw_data()
        if len(raw) < TEXT_LENGTH_OFFSET + 4:
            continue
        size, = struct.unpack_from("<I", raw, TEXT_LENGTH_OFFSET)
        start = TEXT_LENGTH_OFFSET + 4
        end = start + ((size + 3) & ~3)
        if size == 0 or end + 4 > len(raw) or any(raw[start + size:end]):
            continue
        try:
            before = raw[start:start + size].decode("utf-8")
        except UnicodeDecodeError:
            continue
        if not HANGUL.search(before):
            continue
        yield obj, raw, end, before


def patch_scene_text(original, translations):
    env = UnityPy.load(original)
    changed = {}
    pending = {}
    for obj, raw, end, before in text_fields(env):
        after = translations.get(normalize(before))
        if not after and re.fullmatch(r"[가-힣0-9 !?,.]+", before):
            key = compact(before)
            pair = ui_phrases().get(key) or translate_line(key, ui_phrases())
            if pair:
                after = pair[1]
            elif (labels := getattr(translations, "labels", None)) and len(before) <= 48:
                # Same verified terms and number slots as the image layer.
                # Never send serialized scene strings to the model.
                after = lookup_label(before, labels, ui_phrases()) or compositional_label(before, labels)
        if not after or TEXT_TOKENS.findall(before) != TEXT_TOKENS.findall(after):
            pending.setdefault(before, str(obj.path_id))
            continue
        replacement = after.encode("utf-8")
        padded = replacement + b"\0" * (-len(replacement) % 4)
        updated = raw[:TEXT_LENGTH_OFFSET] + struct.pack("<I", len(replacement)) + padded + raw[end:]
        obj.set_raw_data(updated)
        changed[obj.path_id] = updated
    if not changed:
        return None, 0, pending

    bundle, = env.files.values()
    result = bundle.save(packer="lz4")
    readback = UnityPy.load(result)
    verified = {obj.path_id: obj.get_raw_data() for obj in readback.objects
                if obj.type.name == "MonoBehaviour" and obj.path_id in changed}
    if verified != changed:
        raise ValueError("Activity scene text did not survive repacking")
    return result, len(changed), pending
