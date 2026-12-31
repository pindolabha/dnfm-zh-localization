"""Offline, lazy Korean to Simplified Chinese translation for unrecognized UI copy."""
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
from statistics import fmean
from threading import Lock

from image_localization import HAN, normalize
from image_patterns import fill_pattern
from korean_lines import compact, translate_line


HANGUL = re.compile(r"[가-힣]")
NUMERIC = re.compile(r"[0-9]+(?:[.,][0-9]+)*|[%+]")
COUNTERS = {"시간": "小时", "일": "天", "분": "分钟", "초": "秒", "개": "个",
            "명": "人", "회": "次", "점": "点", "장": "张", "레벨": "级", "단계": "阶段",
            "위": "名", "원": "韩元", "종": "种", "마리": "只"}
RESULTS = {"성공": "{}成功", "실패": "{}失败", "유지": "维持{}", "추천": "推荐{}", "완료": "{}完成"}
MODEL_MANIFEST = Path(__file__).with_name("config") / "text/image-model.json"
# Mean log probability per original Korean token under the pinned M2M-100
# decoder, conditioned on the Chinese candidate. This is a rejection test,
# not a confidence percentage or an alternative source of translations.
REVERSE_MIN = -3.9
FORMAL_ENDING = re.compile(r"(?:세요|해요|아요|어요|나요|와요|예요|에요|하기|받기|보기|하자|보자|가자|니다|하라)$")


def simplified(text):
    if os.name != "nt":
        return text
    output = ctypes.create_unicode_buffer(len(text)*2+1)
    if ctypes.windll.kernel32.LCMapStringW(0x0804, 0x02000000, text, -1, output, len(output)):
        return output.value
    return text


def eligible(source):
    # Never send rich text, identifiers, paths, or format strings to the decoder.
    if not 3 <= len(source) <= 80 or len(HANGUL.findall(source)) < 3:
        return False
    # A quoted word is common in event copy. Allow only balanced, nonempty
    # pairs surrounding plain Korean, never an arbitrary punctuation sequence.
    plain = re.sub(r"""'[가-힣][가-힣 ]*'|"[가-힣][가-힣 ]*"|“[가-힣][가-힣 ]*”|‘[가-힣][가-힣 ]*’""",
                   lambda m: m[0][1:-1], source)
    return (bool(re.fullmatch(r"[가-힣0-9 ,.!?~:·%+()\-]+", plain)) and
            not re.search(r"(.)\1{3}|(?:\d[.:/-]){2}|[.,%]\d", source))


def safe_translation(source, result):
    # The short, spaceless names on equipment panels are particularly
    # ambiguous. Never accept a translation that dropped the outcome.
    for suffix, template in RESULTS.items():
        if compact(source).rstrip("!.").endswith(suffix) and template.format("") not in result:
            return False
    # Reversing an instruction is worse than leaving the original visible.
    value = compact(source).rstrip(".!?~")
    if (re.search(r"(?:지마|지마세요|지말자|아니야|아니지|아니에요|진?않아)$", value)
            and (not re.search("不|别|勿|禁止|没", result) or "不得不" in result)):
        return False
    if (re.search(r"(?:지못하게|저지해야)", value)
            and not re.search("阻止|制止|防止|避免|不让|不要|不能|别让|防范", result)):
        return False
    if value.endswith("바로가기") and not re.search("前往|跳转|前去|进入|直达|快捷", result):
        return False
    if (re.search(r"(?:불가|불가능|금지|하지마세요|할수없습니다|지않습니다|없습니다|없어요|없음)$", value)
            and not re.search(r"不|无|没有|禁止|请勿|别|未|缺少|不足", result)):
        return False
    if ("필요한" in source and value.endswith(("없습니다", "없어요", "없음"))
            and re.search(r"无需|不需要|不用", result)):
        return False  # Missing requirements and optional requirements are opposites.
    if "무료" in source and not re.search("免费|无偿", result):
        return False
    if (re.search("收费|扣费|支付现金|罚款|付费", result)
            and not re.search("유료|결제|과금|요금|현금|벌금|지불", source)):
        return False
    return bool(HAN.search(result) and not re.search(r"[가-힣ㄱ-ㅣa-zA-Z\\{}<>\r\n\x00-\x1f�⁇]", result)
                and NUMERIC.findall(source) == NUMERIC.findall(result)
                and len(result) <= min(100, len(compact(source))*2+3)
                and len(result) >= max(1, len(compact(source))//4)
                and not re.search(r"(.{1,8})\1\1", result))


def conversational_line(source):
    """Additional complete predicates for speech and short action controls.

    Kept separate so a cache upgrade can select just the missed candidates.
    """
    if not eligible(source) or NUMERIC.search(source):
        return False
    value = source.rstrip(" !?.~")
    if not value or value.startswith((".", ",")) or len(HANGUL.findall(value)) < 4:
        return False
    if any(c in value for c in "'\"‘’“”"):
        return bool(re.search(r"(?:세요|해요|주세요|니다|하자|보자|하기|가기)$", value))
    if FORMAL_ENDING.search(value):
        return False
    if not re.fullmatch(r"[가-힣][가-힣 .,!?~]* +[가-힣]+", value):
        return False
    if re.search(r"(?:러 *가기|바로 *가기| 가기|찾기)$", value):
        return True
    if len(value.split()) > 8 or len(HANGUL.findall(value)) > 24:
        return False
    if re.search(r"(?:야지|잖아|구나|군요|네요|겠어|겠지|진? *않아|거야|이야|아니야|긴 한데)$", value):
        return True
    if re.search(r"지 *마$", value):
        return " " in re.sub(r"지 *마$", "", value)
    # A casual ending alone can also be part of a noun. Require punctuation
    # and a grammatical cue on another word, or a longer spoken phrase.
    return (source.rstrip()[-1] in ".!?~" and
            bool(re.search(r"(?:야|지|네|어|해|자|걸|게|까|나|래)$", value)) and
            (len(value.split()) >= 3 or bool(re.search(r"[가-힣](?:은|는|을|를|이|가|도|긴) ", value))))


def complete_line(source):
    """Machine translation needs more context than an exact dictionary match.

    Unspaced short fragments are frequently names, part of a logo, an
    onomatopoeia or a label split at an icon. Korean requests with a
    recognizable predicate are still useful on their own.
    """
    value = source.rstrip(" !?.~")
    if not eligible(source) or not value:
        return False
    # A cropped predicate has no subject or referent. A model can produce
    # fluent yet meaningless single-word results for these line endings.
    if value in ("있습니다", "없습니다", "있어요", "없어요", "합니다", "됩니다", "입니다"):
        return False
    if value.startswith((".", ",")) or value.endswith(","):
        return False
    if re.search(r"(?:의|에서|으로|하게|하고|하면|까지|부터|마다|위한|되는|하는|있는|할수록|하여|라면|필요한|려면|지만|거나|얻은|찾는|되면|되며|통해|대한|상세한|없는|있으며|\s(?:경우|될|매우|수록|시|및))$", value):
        return False
    if FORMAL_ENDING.search(value):
        return True
    if conversational_line(source):
        return True
    if len(HANGUL.findall(value)) < 4 or len(value.split()) < 2:
        return False
    if NUMERIC.search(value) and len(HANGUL.findall(value)) < 7:
        return False
    # A space inside an unfamiliar logo or proper name is not sentence
    # context. Look for a predicate or a modifier with a following noun.
    return (not re.fullmatch(r"[가-힣]\s+.*", value)
            and len(value.split()) >= 3
            and bool(re.search(r"[가-힣](?:은|는|한|된|을|를|에서|에게|이며|마다|하면|으로)\s+[가-힣]", value)))


def consistent_terms(source, result, phrases):
    """Reject a fluent transliteration if it loses a known game term."""
    key = compact(source)
    for word, (_, target) in phrases.items():
        if (len(word) < 2 or len(word) > 12 or word not in key or
                not re.fullmatch("[가-힣]+", word) or not re.fullmatch("[㐀-鿿]{2,10}", target)):
            continue
        # Require boundaries, so a shared syllable inside a proper name
        # does not become a constraint on unrelated prose.
        if word in source.split() and target not in result:
            return False
    return True


class ModelMismatch(ValueError):
    """A new copy of the model is needed before another attempt can help."""


def verify_model(path):
    spec = json.loads(MODEL_MANIFEST.read_text("utf-8"))
    for name, sha in spec["files"].items():
        if name in ("LICENSE", "README.md"):
            continue
        with (path/name).open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != sha.lower():
                raise ModelMismatch(f"Translation model checksum mismatch: {name}")


class OfflineTranslator:
    """One decoder per OCR worker. No HTTP fallback or reliance on a GPU."""
    def __init__(self, path):
        self.path = Path(path) if path else None
        self.model = self.vocab = None
        self.cache = {}
        self.alternatives = {}
        self.confirmed = {}
        self.titles = set()
        self.failure = ""
        self.retryable = True
        self.failed_requests = 0
        self.lock = Lock()

    def _start(self):
        verify_model(self.path)
        import ctranslate2
        import sentencepiece
        self.vocab = sentencepiece.SentencePieceProcessor(model_file=str(self.path/"sentencepiece.bpe.model"))
        self.model = ctranslate2.Translator(str(self.path), device="cpu", compute_type="int8",
                                           inter_threads=1, intra_threads=min(os.cpu_count() or 1, 3))

    def translate(self, sources):
        texts = list(dict.fromkeys(source for source in sources if eligible(source)))
        if not texts or not self.path:
            return {}
        with self.lock:
            missing = [s for s in texts if s not in self.cache]
            if missing and not self.failure:
                try:
                    if self.model is None:
                        self._start()
                    # Keep the original decoder settings for regular labels.
                    # A few short replies have several plausible translations.
                    # Retain alternatives only for the reverse check below.
                    speech, ordinary = [], []
                    for source in missing:
                        (speech if conversational_line(source) else ordinary).append(source)
                    batches = ((rows[pos:pos+8], count) for rows, count in ((ordinary, 1), (speech, 3))
                               for pos in range(0, len(rows), 8))
                    for batch, count in batches:
                        tokens = [["__ko__", *self.vocab.encode(s, out_type=str), "</s>"] for s in batch]
                        outputs = self.model.translate_batch(
                            tokens, target_prefix=[["__zh__"] for _ in batch],
                            beam_size=2 if count == 1 else 4, num_hypotheses=count,
                            max_decoding_length=min(96, max(len(s) for s in batch)*2+8),
                            no_repeat_ngram_size=3, return_scores=True)
                        for source, result in zip(batch, outputs):
                            valid = []
                            for hypothesis, score in zip(result.hypotheses, result.scores):
                                if score <= -1.05:
                                    continue
                                translated = simplified(self.vocab.decode(hypothesis[1:]).strip())
                                translated = re.sub(r"(?<=[㐀-鿿]) +(?=[㐀-鿿])", "", translated)
                                if safe_translation(source, translated) and translated not in valid:
                                    valid.append(translated)
                            self.cache[source] = valid[0] if valid else None
                            if len(valid) > 1:
                                self.alternatives[source] = valid[1:]
                except Exception as exc:
                    # A missing dependency or commit pressure should only delay
                    # previously unknown strings. Verified labels still render.
                    self.failure = str(exc) or type(exc).__name__
                    self.retryable = not isinstance(exc, ModelMismatch)
                    self.model = self.vocab = None
            if self.failure and missing and self.retryable:
                self.failed_requests += 1
            return {s: self.cache[s] for s in texts if self.cache.get(s)}

    def confirm(self, pairs):
        """Score the *original* Korean against the final Chinese, in one pass.

        Translation back to a new Korean sentence would penalize synonyms
        and word order. Forced scoring also avoids starting another decoder.
        """
        if not pairs:
            return {}
        with self.lock:
            missing = [item for item in pairs.items() if item not in self.confirmed]
            if missing and self.model is not None and not self.failure:
                try:
                    for i in range(0, len(missing), 4):
                        chunk = missing[i:i+4]
                        zh = [["__zh__", *self.vocab.encode(t, out_type=str), "</s>"] for _, t in chunk]
                        ko = [["__ko__", *self.vocab.encode(s, out_type=str), "</s>"] for s, _ in chunk]
                        scores = self.model.score_batch(zh, ko)
                        for item, result in zip(chunk, scores, strict=True):
                            # Ignore the forced language prefix.
                            values = result.log_probs[1:]
                            self.confirmed[item] = bool(values) and fmean(values) >= REVERSE_MIN
                except Exception as exc:
                    self.failure = str(exc) or type(exc).__name__
                    self.failed_requests += 1
                    self.model = self.vocab = None
            return {s:t for s, t in pairs.items() if self.confirmed.get((s,t))}

    def close(self):
        with self.lock:
            self.model = self.vocab = None


def lookup_label(source, glossary, phrases=None):
    """An exact full phrase always wins. Preserve variable numbers as digits."""
    source = normalize(source)
    target = glossary.get(source)
    key = compact(source)
    if not target and (bracket := re.fullmatch(r"\[([가-힣0-9 ]{2,24})\]", source)):
        inside = lookup_label(bracket[1], glossary, phrases)
        if inside:
            target = f"[{inside}]"
    if not target and (unit := re.fullmatch(r"(\d+(?:,\d{3})*\+?)\s*([가-힣]+)", source)):
        if unit[2] in COUNTERS and unit[2] != "단계":
            target = unit[1] + COUNTERS[unit[2]]
    if not target:
        pair = translate_line(key, glossary.lines)
        if pair:
            target = pair[1]
    if not target:
        for suffix, template in RESULTS.items():
            if not key.endswith(suffix):
                continue
            base = (phrases or {}).get(key[:-len(suffix)])
            if base and re.fullmatch("[㐀-鿿]{1,9}", base[1]):
                target = template.format(base[1])
            break
    if not target:
        match = re.fullmatch(r"([남여])?([가-힣]{2,9})(?:\(([남여])\))?(지원|선택|변경|보상|전용|구매)", key)
        if match and not (match[1] and match[3]):
            term = (phrases or {}).get(match[2]) or glossary.lines.get(match[2])
            if term and re.fullmatch("[㐀-鿿]{2,8}", term[1]):
                gender = {None: "", "남": "男", "여": "女"}[match[1] or match[3]]
                target = {"지원":"{}支援", "선택":"选择{}", "변경":"变更{}", "보상":"{}奖励",
                          "전용":"{}专用","구매":"购买{}"}[match[4]].format(gender+term[1])
    if not target:
        for pattern, template in (
                (r"피로도(\d{1,3})충전준비중", "正在恢复{}点疲劳值"),
                (r"(\d{1,3})레벨달성보상", "达到{}级奖励"),
                (r"시즌(\d{1,3})", "第{}季"),
                (r"제(\d{1,4})회", "第{}届"),
                (r"(\d{1,2})주년패스", "{}周年通行证"),
                (r"(\d{1,4})회차", "第{}次")):
            if m := re.fullmatch(pattern, key):
                target = template.format(*m.groups())
                break
    # Some controls move from a Text component to a bitmap after an update.
    # Keep a single translation for numeric templates regardless of OCR spacing.
    # The fallback must not override these, even for a known quantity.
    if (not target and (captions := getattr(glossary, "captions", None))
            and re.fullmatch(r"[가-힣0-9 \[\]():,!?%+.~\-]{2,80}", source)):
        caption = captions.get(source)
        if caption and re.fullmatch(r"[㐀-鿿0-9 \[\]():,!?%+.~，。？！：（）\-]{1,88}", caption):
            target = caption.strip()
    if not target:
        target = fill_pattern(source, getattr(glossary, "patterns", None))
    if (not target and (numbered := re.fullmatch(r"([가-힣]{2,10})(\d{1,3})", key))
            and (patterns := getattr(glossary, "patterns", None))):
        noun = glossary.lines.get(numbered[1])
        if (noun and re.fullmatch("[㐀-鿿]{2,8}", noun[1])
                and patterns.get("^"+numbered[1]) == noun[1]):
            target = noun[1] + numbered[2]
    if target and not HANGUL.search(target) and HAN.search(target) and NUMERIC.findall(source) == NUMERIC.findall(target):
        return target
    return None
