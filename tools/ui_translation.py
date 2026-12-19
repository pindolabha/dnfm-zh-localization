"""Keep confirmed game terminology intact when translating a new UI sentence."""
from collections import Counter
import re

from image_patterns import compound, noun_list
from korean_lines import compact
from offline_translation import NUMERIC, consistent_terms, safe_translation

# Grammatical particles belong to the surrounding sentence, not to the name.
PARTICLES = ("에게서", "에서도", "에서는", "에게", "에서", "으로", "에는", "에도",
             "에게도", "까지", "부터", "이고", "이라", "만", "와", "과", "을", "를",
             "에", "의", "이", "가", "은", "는", "도", "로")
TOKEN = re.compile("[가-힣]{2,}")
CHINESE = re.compile("[㐀-鿿]{2,12}")
# Don't substitute predicates, adverbs or time expressions with dummy nouns.
FUNCTION = re.compile(r"(오늘|내일|지금|다시|미리|매일|바로|현재|특별|추가|전체|일반|기본|"
                      r"지정|달성|사용|구매|완료|획득|접속|교환|보유|등록|확인|"
                      r".*(?:하기|보기|받기|바로가기|세요|합니다|됩니다|가능|한|된))")


def _term(word, glossary, phrases):
    if len(word) < 2 or FUNCTION.fullmatch(word):
        return None
    if pair := phrases.get(word):
        target = pair[1]
    else:
        pair = glossary.lines.get(word)
        if not pair:
            return None
        target = pair[1]
        index = getattr(glossary, "patterns", None)
        if len(word) < 4 and not (index and (index.get("^"+word) == target or index.get("$"+word) == target)):
            return None
    if CHINESE.fullmatch(target) and not target.endswith(("的", "中", "了")):
        return target
    return None


def anchors(source, glossary, phrases):
    """Use full words, never a substring in an unrelated proper name."""
    found = []
    for match in TOKEN.finditer(source):
        word = match.group()
        # Long case endings are part of the syntax even if the corpus
        # contains a translated prepositional phrase as an exact label.
        long_cases = [word[:-len(end)] for end in PARTICLES if len(end) > 1 and word.endswith(end)
                      and _term(word[:-len(end)], glossary, phrases)]
        if long_cases:
            candidates = long_cases
        elif word in glossary.lines or word in phrases:
            candidates = [word]
        else:
            candidates = [word[:-len(end)] for end in PARTICLES if word.endswith(end)]
        choices = [(part, target) for part in candidates
                   if (target := _term(part, glossary, phrases))]
        if len(choices) == 1:
            part, target = choices[0]
            found.append((match.start(), match.start()+len(part), target))
    return found


def _protected(source, words):
    """Numbers are preserved by the decoder's existing lossless slot check."""
    if not 1 <= len(words) <= 4:
        return None
    parts, replacements = [], {}
    start = 0
    markers = iter(n for n in ("731", "842", "953", "614", "527", "486", "359", "268") if n not in source)
    for left, right, target in words:
        tag = next(markers, None)
        if not tag or (left and source[left-1].isdigit()) or source[right:right+1].isdigit():
            return None
        parts.extend((source[start:left], tag))
        replacements[tag] = target
        start = right
    return "".join(parts) + source[start:], replacements


def _valid(source, result, words):
    if not result or not safe_translation(source, result):
        return False
    if re.search(r"([㐀-鿿]{2,10})\1", result):
        return False
    counts = Counter(target for _, _, target in words)
    return all(result.count(k) >= amount for k, amount in counts.items())


def translate_ui(sources, translator, glossary, phrases):
    """Retry only sentences for which the model mistranslated a known term.

    Never replace a guessed word in the Chinese result. Translate the surrounding
    Korean with protected slots, require every marker exactly once and in order,
    then recheck the original numbers and every restored noun.
    """
    unique = list(dict.fromkeys(sources))
    direct = translator.translate(unique)
    result, retry = {}, {}
    for source in unique:
        words = anchors(source, glossary, phrases)
        if _valid(source, direct.get(source), words) and consistent_terms(source, direct[source], phrases):
            result[source] = direct[source]
        elif words and (masked := _protected(source, words)):
            retry[source] = (*masked, words)
    if retry:
        restored = translator.translate([value[0] for value in retry.values()])
        for source, (template, replacements, words) in retry.items():
            text = restored.get(template)
            if not text or NUMERIC.findall(template) != NUMERIC.findall(text):
                continue
            for marker, noun in replacements.items():
                text = text.replace(marker, noun)
            text = re.sub(r"(?<=[㐀-鿿]) +(?=[㐀-鿿])", "", text)
            if _valid(source, text, words) and consistent_terms(source, text, phrases):
                result[source] = text
    return result


def compositional_label(source, glossary):
    """Resolve a complete label before trying unrestricted translation."""
    if target := compound(source, glossary) or noun_list(source, glossary):
        return target
    key = compact(source)
    # Level conditions, event counters and actions retain their numbers.
    if match := re.fullmatch(r"([가-힣]{2,12})?(\d{1,4})레벨달성", key):
        noun = glossary.lines.get(match[1]) if match[1] else ("", "")
        if noun and (not noun[1] or CHINESE.fullmatch(noun[1])):
            return f"{noun[1]}达到{match[2]}级"
    if match := re.fullmatch(r"([가-힣]{2,12})(불가|가능|보기)", key):
        if base := glossary.lines.get(match[1]):
            if CHINESE.fullmatch(base[1]) and len(base[1]) <= 6:
                return {"불가": "不可", "가능": "可", "보기": "查看"}[match[2]] + base[1]
    return None
