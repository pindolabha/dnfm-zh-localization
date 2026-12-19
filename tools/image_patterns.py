"""Learn complete UI line templates from unambiguous parallel game strings."""
from collections import defaultdict
import re
import unicodedata

# Only numeric slots can vary. Never generalize dates, markup, names or asset IDs.
SLOT = re.compile(r"\{[0-9]\}")
NUMBER = re.compile(r"[0-9]{1,6}")
SOURCE = re.compile(r"[가-힣#()!?%+~· ]{2,72}")
TARGET = re.compile(r"[㐀-鿿#()!?%+~·，。！、？ ]{1,76}")


def key(text):
    return "".join(unicodedata.normalize("NFC", text).split())


def templates(pairs):
    """Use explicit numbered placeholders or multiple agreeing literal examples.

    Disagreement, a reordered slot or even one conflicting translation
    disqualifies the whole pattern. Exact translations always take precedence.
    """
    found, examples = {}, defaultdict(set)
    for source, target in pairs:
        if not source or len(source) > 88 or not ("{" in source or re.search(r"\d", source)):
            continue
        explicit = "{" in source
        token = SLOT if explicit else NUMBER
        slots = token.findall(source)
        if not 1 <= len(slots) <= 3 or "#" in source:
            continue
        if explicit and len(set(slots)) != len(slots):
            continue
        shape = key(token.sub("#", source))
        if (not SOURCE.fullmatch(shape) or len(re.findall("[가-힣]", shape)) < 2
                or "##" in shape or re.search(r"\d{7}", source)):
            continue
        result = None
        if (target and "#" not in target and token.findall(target) == slots
                and not any(c in target for c in "\r\n\0")):
            value = token.sub("#", target.strip())
            if (TARGET.fullmatch(value) and re.search("[㐀-鿿]", value) and "##" not in value
                    and re.findall("[%+]", shape) == re.findall("[%+]", value)):
                result = value
        if found.setdefault(shape, result) != result:
            found[shape] = None
        examples[shape].add(tuple(slots))
    return {shape: target for shape, target in found.items() if target and
            (len(examples[shape]) >= 2 or any(s[0].startswith("{") for s in examples[shape]))}


def fill_pattern(text, index):
    if not index or "#" in text or not re.search(r"[0-9]", text) or re.search(r"\d{7}", text):
        return None
    # Don't turn two unrelated quantities separated by whitespace into one number.
    groups = NUMBER.findall(text)
    shape = key(NUMBER.sub("#", text))
    if "##" in shape:
        return None
    template = index.get(shape)
    if not template or template.count("#") != len(groups):
        return None
    slots = iter(groups)
    result = re.sub("#", lambda _: next(slots), template)
    if NUMBER.findall(result) == groups:
        return result
    return None


def productive_parts(lines):
    """Learn noun order from pairs where both halves translate literally.

    A single example could be a proper name. Require at least two different
    neighbours before allowing a known word in that position in a new label.
    """
    uses = defaultdict(set)
    for source, (_, target) in lines.items():
        if not re.fullmatch("[가-힣]{4,18}", source) or not re.fullmatch("[㐀-鿿]{3,20}", target):
            continue
        for cut in range(2, len(source)-1):
            first, last = source[:cut], source[cut:]
            left, right = lines.get(first), lines.get(last)
            if left and right and left[1] + right[1] == target:
                uses["^"+first].add(last)
                uses["$"+last].add(first)
    return {part: lines[part[1:]][1] for part, words in uses.items() if len(words) >= 2}


def phrase_patterns(lines):
    """Learn where a whole noun goes in a recurring UI phrase in Chinese.

    'X 보기' places the verb before X, 'X 정보' places the noun after it.
    Require three different translated nouns and no competing pattern. A
    separate namespace prevents a numeric slot from accepting a noun.
    """
    uses = defaultdict(dict)
    for source, (_, target) in lines.items():
        if not re.fullmatch("[가-힣]{4,22}", source) or not re.fullmatch("[㐀-鿿]{4,24}", target):
            continue
        for cut in range(2, len(source)-1):
            left, right = source[:cut], source[cut:]
            for word, slot in ((left, "#"+right), (right, left+"#")):
                pair = lines.get(word)
                if not pair or len(slot) > 13:
                    continue
                known = pair[1]
                if (len(known) < 2 or not 2 <= len(target)-len(known) <= 10
                        or target.count(known) != 1 or not target.startswith(known) and not target.endswith(known)):
                    continue
                uses[slot][word] = target.replace(known, "#")
    result = {}
    for slot, supports in uses.items():
        if len(supports) >= 3 and len(set(supports.values())) == 1:
            result["word:"+slot] = next(iter(supports.values()))
    return result


def _noun(text, glossary):
    term = glossary.lines.get(text)
    return term[1] if term and re.fullmatch("[㐀-鿿]{1,12}", term[1]) else None


def compound(text, glossary):
    """Use only one complete, unambiguous decomposition of a short name."""
    index = getattr(glossary, "patterns", None)
    if not index:
        return None
    name = re.sub("[‘’“”'\"«»]", "", key(text))
    if not re.fullmatch("[가-힣]{4,20}", name):
        return None
    if exact := glossary.lines.get(name):
        return exact[1]
    choices = set()
    for cut in range(2, len(name)-1):
        left, right = name[:cut], name[cut:]
        first, last = _noun(left, glossary), _noun(right, glossary)
        if first and (pattern := index.get("word:#"+right)):
            choices.add(pattern.replace("#", first))
        if last and (pattern := index.get("word:"+left+"#")):
            choices.add(pattern.replace("#", last))
        if first and last and (index.get("^"+left) == first or index.get("$"+right) == last):
            choices.add(first + last)
    return next(iter(choices)) if len(choices) == 1 else None


def noun_list(text, glossary):
    """Allow short lists of known UI nouns. Never guess a missing syllable."""
    index = getattr(glossary, "patterns", None)
    if not index:
        return None
    match = re.fullmatch(r"([가-힣 ]{4,27}?)([0-9]{1,3})?", text.strip())
    if not match:
        return None
    words = match[1].split()
    if not 2 <= len(words) <= 4 or any(len(word) < 2 for word in words):
        return None
    parts = [_noun(w, glossary) or compound(w, glossary) for w in words]
    if not all(parts):
        return None
    # Only join terms at boundaries where the corpus showed that noun
    # order. Prefer any learned prefix/suffix over blind concatenation.
    for idx, (left, right) in enumerate(zip(words, words[1:])):
        if (index.get("^"+left) != parts[idx] and index.get("$"+right) != parts[idx+1]
                and compound(left+right, glossary) != parts[idx]+parts[idx+1]):
            return None
    return "".join(parts) + (match[2] or "")
