"""Find and translate serialized UI.Component.Text fields in UI sublayers."""

import re
import struct

import UnityPy

from atlas_discovery import SCENE_FAMILIES, ui_family
from image_localization import HAN, normalize
from image_ocr import HANGUL, read_json
from korean_lines import compact, translate_line
from smart_image_ocr import ui_phrases
from offline_translation import COUNTERS, NUMERIC, lookup_label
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
    return ui_family(name) in SCENE_FAMILIES


def _equivalent_caption(source, alternatives, terms):
    """Resolve differences of layout and word order, never vote on a meaning."""
    if not re.fullmatch(r"[가-힣 ]{4,24}", source):
        return None
    if not all(re.fullmatch("[㐀-鿿\\s]{2,24}", s) for s in alternatives):
        return None
    values = {"".join(s.split()) for s in alternatives}
    key = compact(source)
    if reviewed := ui_phrases().get(key):
        if reviewed[1] in values:
            return reviewed[1]
    if len(values) != 2:
        return None
    short, long = sorted(values, key=lambda s: (len(s), s))
    if "의" in source and long.count("的") == 1 and short == long.replace("的", ""):
        return short
    # Both nouns must be translated independently and both complete
    # candidates must contain exactly those words, without extra qualifiers.
    choices = set()
    for cut in range(2, len(key)-1):
        left, right = key[:cut], key[cut:]
        a, b = terms.get(left), terms.get(right)
        if not a or not b or min(len(a), len(b)) < 2 or {a+b, b+a} != values:
            continue
        if right in ("성공", "실패", "완료"):
            choices.add(a+b)
        elif right in ("시작", "선택", "구매", "변경", "확인", "등록", "취소", "삭제", "강화", "교환"):
            choices.add(b+a)
    return next(iter(choices)) if len(choices) == 1 else None


def scene_translations(scene_path, glossary_path, memory_path, extra_terms):
    translations = {}
    collisions = {}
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
                previous = translations.setdefault(key, after)
                if key in collisions:
                    collisions[key].add(after)
                    continue
                if previous and previous != after:
                    # Indentation and line wrapping are not alternative meanings.
                    # Only fold spacing between Chinese characters, never markup.
                    if (re.fullmatch(r"[㐀-鿿\s]+", previous + after)
                            and "".join(previous.split()) == "".join(after.split())):
                        translations[key] = min((previous.strip(), after.strip()), key=lambda t: (len(t), t))
                    else:
                        collisions[key] = {previous, after}
                        translations[key] = None
    resolved = {key: _equivalent_caption(key, values, translations) for key, values in collisions.items()}
    translations.update(resolved)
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


def _blocked(key, translations):
    if isinstance(translations, dict):
        return key in translations and translations[key] is None
    return key in getattr(translations, "ambiguous", ())


def _plain_label(text, translations):
    key = normalize(text)
    if target := translations.get(key):
        return target
    if _blocked(key, translations) or not re.fullmatch(r"[가-힣0-9 !?,.]{1,48}", text):
        return None
    simple = compact(text)
    pair = ui_phrases().get(simple) or translate_line(simple, ui_phrases())
    if pair and NUMERIC.findall(text) == NUMERIC.findall(pair[1]):
        return pair[1]
    if labels := getattr(translations, "labels", None):
        return lookup_label(text, labels, ui_phrases()) or compositional_label(text, labels)
    return None


# Keep the surrounding syntax verbatim. In particular, don't re-serialize
# colours or substitute a literal quantity for a script placeholder.
DECORATION = re.compile(r"</?(?:color|size|b|i)(?:=[#0-9A-Fa-f]+)?>|\{[0-9]+(?::[0-9.,#A-Za-z]+)?\}|%[0-9.]*[dfs]")
KOREAN_LABEL = re.compile(r"[가-힣]+(?: +[가-힣]+)*")
WRITTEN_NUMBERS = {"0": "零", "1": "一首每单", "2": "二两双", "3": "三", "4": "四", "5": "五",
                   "6": "六", "7": "七", "8": "八", "9": "九", "10": "十", "100": "百"}


def _scene_numbers(text):
    # Ignore markup and format slots, and accept 06시 / 6:00 as the same hour.
    value = TEXT_TOKENS.sub("", text)
    value = re.sub(r"(?<=\d),(?=\d{3}(?!\d))", "", value)
    value = re.sub(r"(?<=\d):00(?!\d)", "", value)
    return [n.lstrip("0") or "0" for n in re.findall("[0-9]+", value)]


def _checked_caption(source, target):
    """Guard old dictionary entries too. MT already has stricter digit checks."""
    if TEXT_TOKENS.findall(source) != TEXT_TOKENS.findall(target):
        return None
    numbers = _scene_numbers(source)
    other = _scene_numbers(target)
    if numbers == other:
        return target
    # A single explicit "one or more times" must not become "several
    # times". Don't guess the alignment if there are other quantities.
    if (numbers == ["1"] and not other and re.search(r"(?<!\d)1\s*회\s*이상", source)
            and target.count("多次") == 1 and "至少多次" not in target):
        return target.replace("多次", "至少1次")
    if len(other) >= len(numbers):
        return None
    # Existing human translations legitimately contain 第一、每日、两周
    # and 双倍. Require evidence for every missing value in order.
    remaining = TEXT_TOKENS.sub("", target)
    cursor = 0
    for n in numbers:
        if cursor < len(other) and other[cursor] == n:
            cursor += 1
            continue
        words = list(WRITTEN_NUMBERS.get(n, ""))
        if n == "2":
            words.append("翻倍")
        word = next((w for w in words if w in remaining), None)
        if word is None:
            return None
        remaining = remaining.replace(word, "", 1)
    return target if cursor == len(other) else None


def scene_label(before, translations):
    """Translate a whole field or leave it alone. No model sees serialized data."""
    if target := _plain_label(before, translations):
        return _checked_caption(before, target)
    if len(before) > 128 or _blocked(normalize(before), translations):
        return None
    visible = DECORATION.sub("", before)
    if not re.fullmatch(r"[가-힣0-9 \t\r\n.,%:/~+()\[\]!?×\-]+", visible):
        return None
    if not re.search(r"[\d{}<>:%\n]", before):
        return None
    if "일" in visible and re.search(r"\d[./-]\d", visible):
        # A day of the month must not turn into a number of days.
        if re.search(r"\d\s*일(?:\s|$)", visible):
            return None
    # A single caption plus values per line. Don't concatenate independently
    # translated fragments of prose split by a rich text tag.
    parts, start, captions = [], 0, 0
    for m in KOREAN_LABEL.finditer(before):
        gap = before[start:m.start()]
        if "\n" in gap:
            captions = 0
        word = m.group()
        if word in COUNTERS and re.search(r"(?:[0-9}]|%[0-9.]*[df])(?:</[a-z]+>)*\+?\s*$", gap):
            value = COUNTERS[word]
        else:
            captions += 1
            if captions > 1 or _blocked(word, translations) or word in COUNTERS and re.search(r"\d", gap):
                return None
            value = _plain_label(word, translations)
        if not value or not re.fullmatch(r"[㐀-鿿· ]{1,32}", value):
            return None
        parts.extend((gap, value))
        start = m.end()
    result = "".join(parts) + before[start:]
    if (not parts or NUMERIC.findall(before) != NUMERIC.findall(result)
            or TEXT_TOKENS.findall(before) != TEXT_TOKENS.findall(result)):
        return None
    return result


def patch_scene_text(original, translations):
    env = UnityPy.load(original)
    changed = {}
    pending = {}
    for obj, raw, end, before in text_fields(env):
        after = scene_label(before, translations)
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
