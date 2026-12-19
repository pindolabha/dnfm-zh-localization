"""Keep confirmed game terminology intact when translating a new UI sentence."""
from collections import Counter
import re

from image_patterns import compound, noun_list
from korean_lines import compact
from offline_translation import NUMERIC, complete_line, consistent_terms, safe_translation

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


def _restore_numbers(template, text, replacements):
    if not text or NUMERIC.findall(template) != NUMERIC.findall(text):
        return None
    for marker, noun in replacements.items():
        # The decoder sometimes expands a bare marker into a chapter number,
        # date or quantity. Surviving digits alone do not prove a valid slot.
        if re.search(rf"(?:第|编号|号码)\s*{marker}|{marker}\s*[年月日章节号岁时分秒元万亿个名]", text):
            return None
        text = text.replace(marker, noun)
    return re.sub(r"(?<=[㐀-鿿]) +(?=[㐀-鿿])", "", text)


def _probes(source, words):
    """Check a single declined noun with two independent lexical substitutions."""
    if len(words) != 1:
        return ()
    left, right, target = words[0]
    tail = source[right:]
    if tail.startswith(("에서", "에 ", "으로 ")):
        examples = (("도서관", "图书馆"), ("기차역", "火车站"))
    elif tail.startswith(("에게", "와 ", "과 ")) or "초대" in tail:
        examples = ((("학생", "学生"), ("선생님", "老师")) if tail.startswith(("을", "과"))
                    else (("의사", "医生"), ("변호사", "律师")))
    elif tail.startswith(("을 ", "은 ", "이 ")):
        examples = (("선물", "礼物"), ("연필", "铅笔"))
    elif tail.startswith(("를 ", "는 ", "가 ")):
        examples = (("자동차", "汽车"), ("컴퓨터", "电脑"))
    else:
        return ()
    if any(src in source or dst in target for src, dst in examples):
        return ()
    return [(source[:left] + src + tail, dst) for src, dst in examples]


def translate_ui(sources, translator, glossary, phrases, *, modifiers=()):
    """Retry only sentences for which the model mistranslated a known term.

    Never replace a guessed word in the Chinese result. Translate the surrounding
    Korean with protected slots, require every marker exactly once and in order,
    then recheck the original numbers and every restored noun.
    """
    unique = [s for s in dict.fromkeys(sources) if complete_line(s) or s in modifiers]
    if not unique:
        return {}
    direct = translator.translate(unique)
    result, retry = {}, {}
    for source in unique:
        words = anchors(source, glossary, phrases)
        if _valid(source, direct.get(source), words) and consistent_terms(source, direct[source], phrases):
            result[source] = direct[source]
        elif words and (masked := _protected(source, words)):
            retry[source] = (*masked, words)
    probes = {}
    if retry:
        restored = translator.translate([value[0] for value in retry.values()])
        for source, (template, replacements, words) in retry.items():
            text = _restore_numbers(template, restored.get(template), replacements)
            if _valid(source, text, words) and consistent_terms(source, text, phrases):
                result[source] = text
            elif examples := _probes(source, words):
                probes[source] = examples, words
    if probes:
        translated = translator.translate([s for examples, _ in probes.values() for s, _ in examples])
        for source, (examples, words) in probes.items():
            noun = words[0][2]
            copies = [translated[s].replace(marker, noun) for s, marker in examples
                      if translated.get(s, "").count(marker) == 1 and noun not in translated[s]]
            if (len(copies) == 2 and copies[0] == copies[1] and _valid(source, copies[0], words)
                    and consistent_terms(source, copies[0], phrases)):
                result[source] = copies[0]
    return result


def compositional_label(source, glossary):
    """Resolve a complete label before trying unrestricted translation."""
    if target := compound(source, glossary) or noun_list(source, glossary):
        return target
    key = compact(source)
    # Preserve both names in a possessive phrase even when no complete
    # occurrence of that combination was present in the game at build time.
    if match := re.fullmatch(r"([가-힣]{2,12})의 +([가-힣]{2,12})", source.strip()):
        owner, noun = (glossary.lines.get(word) for word in match.groups())
        if owner and noun and CHINESE.fullmatch(owner[1]) and CHINESE.fullmatch(noun[1]):
            if not owner[1].endswith("的") and not noun[1].startswith("的"):
                return f"{owner[1]}的{noun[1]}"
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
