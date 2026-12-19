"""Offline, lazy Korean to Simplified Chinese translation for unrecognized UI copy."""
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
from threading import Lock

from image_localization import HAN, normalize
from korean_lines import compact, translate_line


HANGUL = re.compile(r"[가-힣]")
NUMERIC = re.compile(r"[0-9]+(?:[.,][0-9]+)*|[%+]")
RESULTS = {"성공": "{}成功", "실패": "{}失败", "유지": "维持{}", "추천": "推荐{}", "완료": "{}完成"}
MODEL_MANIFEST = Path(__file__).with_name("config") / "text/image-model.json"


def simplified(text):
    if os.name != "nt":
        return text
    output = ctypes.create_unicode_buffer(len(text)*2+1)
    if ctypes.windll.kernel32.LCMapStringW(0x0804, 0x02000000, text, -1, output, len(output)):
        return output.value
    return text


def eligible(source):
    # Never send rich text, identifiers, paths, or format strings to the decoder.
    return (3 <= len(source) <= 80 and len(HANGUL.findall(source)) >= 3 and
            bool(re.fullmatch(r"[가-힣0-9 ,.!?~:·%+()\-]+", source)) and
            not re.search(r"(.)\1{3}|(?:\d[.:/-]){2}|[.,%]\d", source))


def safe_translation(source, result):
    # The short, spaceless names on equipment panels are particularly
    # ambiguous. Never accept a translation that dropped the outcome.
    for suffix, template in RESULTS.items():
        if compact(source).rstrip("!.").endswith(suffix) and template.format("") not in result:
            return False
    return bool(HAN.search(result) and not re.search(r"[가-힣ㄱ-ㅣa-zA-Z\\{}<>\r\n\x00-\x1f�⁇]", result)
                and NUMERIC.findall(source) == NUMERIC.findall(result)
                and len(result) <= min(100, len(compact(source))*2+3)
                and len(result) >= max(1, len(compact(source))//4)
                and not re.search(r"(.{1,8})\1\1", result))


def verify_model(path):
    spec = json.loads(MODEL_MANIFEST.read_text("utf-8"))
    for name, sha in spec["files"].items():
        if name in ("LICENSE", "README.md"):
            continue
        with (path/name).open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != sha.lower():
                raise ValueError(f"Translation model checksum mismatch: {name}")


class OfflineTranslator:
    """One decoder per OCR worker. No HTTP fallback or reliance on a GPU."""
    def __init__(self, path):
        self.path = Path(path) if path else None
        self.model = self.vocab = None
        self.cache = {}
        self.titles = set()
        self.failure = ""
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
                    for pos in range(0, len(missing), 8):
                        batch = missing[pos:pos+8]
                        tokens = [["__ko__", *self.vocab.encode(s, out_type=str), "</s>"] for s in batch]
                        outputs = self.model.translate_batch(
                            tokens, target_prefix=[["__zh__"] for _ in batch], beam_size=2,
                            max_decoding_length=min(96, max(len(s) for s in batch)*2+8),
                            no_repeat_ngram_size=3, return_scores=True)
                        for source, result in zip(batch, outputs):
                            translated = simplified(self.vocab.decode(result.hypotheses[0][1:]).strip())
                            translated = re.sub(r"(?<=[㐀-鿿]) +(?=[㐀-鿿])", "", translated)
                            self.cache[source] = (translated if result.scores[0] > -2.5 and
                                                  safe_translation(source, translated) else None)
                except Exception as exc:
                    # A missing dependency or commit pressure should only delay
                    # previously unknown strings. Verified labels still render.
                    self.failure = str(exc) or type(exc).__name__
                    self.model = self.vocab = None
            return {s: self.cache[s] for s in texts if self.cache.get(s)}

    def close(self):
        with self.lock:
            self.model = self.vocab = None


def lookup_label(source, glossary, phrases=None):
    """An exact full phrase always wins. Preserve variable numbers as digits."""
    source = normalize(source)
    target = glossary.get(source)
    key = compact(source)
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
                (r"(\d{1,2})주년패스", "{}周年通行证"),
                (r"(\d{1,4})회차", "第{}次"),
                (r"(\d{1,4})시간", "{}小时"),
                (r"(\d{1,4})일", "{}天"),
                (r"(\d{1,4})분", "{}分钟"),
                (r"(\d{1,4})초", "{}秒")):
            if m := re.fullmatch(pattern, key):
                target = template.format(*m.groups())
                break
    if target and not HANGUL.search(target) and HAN.search(target) and NUMERIC.findall(source) == NUMERIC.findall(target):
        return target
    return None
