"""Offline second pass for complete, single-line Korean UI labels."""
from functools import lru_cache
import hashlib
import json
import math
from pathlib import Path
import re
import sys
import time

from PIL import Image, ImageFilter, ImageStat

from image_localization import normalize, plan_region, same_region, intersects, dominant_color

MODEL_SHA256 = "cd6e2ea50f6943ca7271eb8c56a877a5a90720b7047fe9c41a2e541a25773c9b"
MODEL_NAME = "korean_PP-OCRv5_rec_mobile.onnx"


def compact(text):
    return re.sub(r"[\s:·：]+", "", normalize(text))


def index_terms(glossary):
    """Allow lost inter-word spaces only if the translation is unambiguous."""
    index = {}
    for source, target in glossary.items():
        key = compact(source)
        if not re.fullmatch(r"[가-힣0-9]{2,}", key) or not re.search("[가-힣]", key):
            continue
        if key in index and index[key][1] != target:
            index[key] = (None, None)
        else:
            index[key] = (source, target)
    return {k: pair for k, pair in index.items() if pair[1]}


def translate_line(text, terms):
    """Match an entire label. Never replace a known substring of an unknown label."""
    if text in terms:
        return terms[text]
    match = re.fullmatch(r"([1-9][0-9]{0,3})(일차|주차|단계|회개봉|회구매|회뽑기)", text)
    if match:
        n, unit = match.groups()
        patterns = {"일차": "第{}天", "주차": "第{}周", "단계": "第{}阶段",
                    "회개봉": "开启{}次", "회구매": "购买{}次", "회뽑기": "抽取{}次"}
        return text, patterns[unit].format(n)
    match = re.fullmatch(r"([가-힣]{2,})([!?»→]|\.{2,3})?", text)
    if not match:
        return None
    key, tail = match.groups()
    suffix = {"?": "？", "!": "！", "..": "…", "...": "…", "»": " »", "→": " →"}.get(tail, "")
    if key in terms:
        return text, terms[key][1] + suffix
    for ending, template in (("바로가기", "前往{}"), ("만들기", "制作{}"), ("미리보기", "{}预览"),
                             ("구매하기", "购买{}"), ("받기", "领取{}"), ("교환소", "{}兑换所")):
        if key.endswith(ending) and (stem := key[:-len(ending)]) in terms:
            base = terms[stem][1]
            if re.fullmatch(r"[㐀-鿿]{1,12}", base):
                return text, template.format(base) + suffix
    return None


class Reader:
    def __init__(self, path):
        import onnxruntime as ort
        if hashlib.sha256(path.read_bytes()).hexdigest() != MODEL_SHA256:
            raise ValueError("Unexpected Korean OCR model checksum")
        options = ort.SessionOptions()
        options.intra_op_num_threads = 2
        options.inter_op_num_threads = 1
        options.add_session_config_entry("session.intra_op.allow_spinning", "0")
        self.model = ort.InferenceSession(str(path), sess_options=options, providers=["CPUExecutionProvider"])
        self.input = self.model.get_inputs()[0].name
        self.keys = [""] + self.model.get_modelmeta().custom_metadata_map["character"].splitlines() + [" "]
        if len(self.keys) != self.model.get_outputs()[0].shape[-1]:
            raise ValueError("Unexpected Korean OCR vocabulary")

    def read(self, image, background):
        text, score = self.read_text(image, background)
        return compact(text), score

    def read_text(self, image, background):
        """Preserve word boundaries for machine translation and number checks."""
        return self._decode(image, background, False)[:2]

    def read_options(self, image, background):
        """Keep runner-up syllables from the same inference on difficult text."""
        return self._decode(image, background, True)

    def _decode(self, image, background, options):
        import numpy as np
        rgb = Image.new("RGB", image.size, background)
        rgb.paste(image, mask=image.getchannel("A"))
        width = max(16, min(1024, math.ceil(48 * image.width / image.height)))
        pixels = np.asarray(rgb.resize((width, 48)), dtype=np.float32)
        tensor = pixels[:, :, ::-1].transpose(2, 0, 1) / 127.5 - 1
        scores = self.model.run(None, {self.input: tensor[None]})[0][0]
        sequence = scores.argmax(axis=1)
        # CTC blanks separate repeated characters.
        keep = (sequence != 0) & np.r_[True, sequence[1:] != sequence[:-1]]
        if not keep.any():
            return "", 0, []
        symbols = [self.keys[v] for v in sequence[keep]]
        primary = normalize("".join(symbols))
        score = float(scores[keep, sequence[keep]].mean())
        choices = []
        if options and .68 <= score < .995 and 4 <= len(symbols) <= 24:
            for pos, row in enumerate(scores[keep]):
                if not re.fullmatch("[가-힣]", symbols[pos]) or row.max() > .98:
                    continue
                for index in np.argpartition(row, -4)[-4:]:
                    alt = self.keys[index]
                    if row[index] < .025 or alt == symbols[pos] or not re.fullmatch("[가-힣]", alt):
                        continue
                    other = "".join([*symbols[:pos], alt, *symbols[pos+1:]])
                    choices.append((normalize(other), float(row[index])))
        return primary, score, choices


def ocr_model_root():
    # The packaged worker always uses the verified files bundled with it.
    if hasattr(sys, "_MEIPASS"):
        # The desktop EXE stages the pinned models once per image build.
        if getattr(sys, "frozen", False):
            return Path(sys.executable).resolve().parent / "ocr-models"
        return Path(sys._MEIPASS)
    project = Path(__file__).resolve().parents[1]
    settings = project / "settings.json"
    if settings.is_file():
        root = json.loads(settings.read_text(encoding="utf-8-sig")).get("storageRoot")
        if root is not None:
            if not isinstance(root, str) or not Path(root).is_absolute():
                raise ValueError("storageRoot must be an absolute path")
            return Path(root) / "workspace/output/models"
    return project / "output/models"


@lru_cache(maxsize=1)
def local_reader():
    path = ocr_model_root() / MODEL_NAME
    if not path.is_file():
        return None
    try:
        return Reader(path)
    except Exception as exc:
        from desktop_batches import raise_on_memory_error
        raise_on_memory_error(exc)
        # A missing native runtime must not invalidate the existing OCR workflow.
        print(f"Secondary OCR unavailable: {exc}", file=sys.stderr)
        return None


def expanded(box, size, margin):
    x, y, r, b = box
    return max(0, x-margin), max(0, y-margin), min(size[0], r+margin), min(size[1], b+margin)


def lines(row, image):
    # Use detector line boxes, never individual word fragments. Preserve unknown
    # numbers and labels adjoining a detected line.
    boxes = []
    for h in row.get("hits", []):
        x, y, r, b = box = h["box"]
        if 10 <= b-y <= 200 and 1.2 <= (r-x)/(b-y) <= 18 and not any(same_region(box, prior) for prior in boxes):
            boxes.append(box)
    alpha = image.getchannel("A")
    visible = alpha.point(lambda a: 255 if a >= 96 else 0).getbbox()
    if visible and image.width <= 780 and image.height <= 240 and sum(alpha.histogram()[:32]) >= .22 * image.width * image.height:
        x, y, r, b = visible
        if b-y >= 12 and 1.4 <= (r-x)/(b-y) <= 16:
            yield visible, True
    for box in boxes[:3]:
        yield box, False


def strip_label(image, box, source, translation):
    """Find a bright line on an opaque dark strip, leaving adjacent artwork intact."""
    x, y, r, b = box
    if b-y > 70 or r-x < (b-y)*2 or image.crop(box).getchannel("A").getextrema()[0] < 250:
        return None
    ink = image.crop(box).convert("L").point(lambda v: 255 if v >= 154 else 0)
    bounds = ink.getbbox()
    if not bounds:
        return None
    l, t, u, v = bounds
    if u-l < (r-x)*.80 or v-t < (b-y)*.56 or v-t < 13:
        return None
    if not .16 < ink.histogram()[255]/((u-l)*(v-t)) < .72:
        return None
    area = expanded((x+l, y+t, x+u, y+v), image.size, 2)
    crop = image.crop(area)
    if crop.size != (u-l+4, v-t+4) or crop.getchannel("A").getextrema()[0] < 250:
        return None
    # A closed dark border distinguishes the label from clipped lines and icons.
    gray = crop.convert("L")
    w, h = crop.size
    for edge in ((0,0,w,1), (0,h-1,w,h), (0,0,1,h), (w-1,0,w,h)):
        rail = gray.crop(edge)
        if rail.getextrema()[1] > 120 or ImageStat.Stat(rail).mean[0] > 65:
            return None
    mask = gray.point(lambda v: 255 if v >= 110 else 0).filter(ImageFilter.MaxFilter(3))
    if mask.getbbox() is None or not all(mask.crop((i,0,min(w,i+h),h)).getbbox() for i in range(0,w-h+1,h)):
        return None
    color = ImageStat.Stat(crop.convert("RGB"), gray.point(lambda v: 255 if v >= 154 else 0)).median
    return dict(style="dark-strip", box=list(area), source=source, translation=translation, foreground=color)


def button_label(image, box, source, translation):
    """Recover opaque buttons with vertical shading or a horizontal highlight."""
    import numpy as np
    x, y, r, b = box
    w, h = r-x, b-y
    if not (12 <= h <= 66 and 24 <= w <= 420):
        return None
    for pad in range(2, min(8, h//4+2)):
        left, top, right, bottom = x-pad, y-pad, r+pad, b+pad
        if left < 2 or right+2 > image.width or top < 0 or bottom > image.height:
            break
        crop = np.asarray(image.crop((left-2, top, right+2, bottom)), dtype=np.int16)
        if crop[:, :, 3].min() < 250:
            break
        edges = crop[:, [0, 1, -2, -1], :3]
        if np.ptp(edges, axis=1).max() > 35:
            continue
        rgb = crop[:, 2:-2, :3]
        delta = (rgb - edges[:, [1, 2]].mean(axis=1, keepdims=True)) @ [0.30, 0.59, 0.11]
        ink = abs(delta) > 42
        if ink[[0,-1]].any() or ink[:, [0,-1]].any():
            continue
        ys, xs = np.nonzero(ink)
        if not .07*w*h <= xs.size <= .78*w*h:
            continue
        if not (.76*w <= np.ptp(xs)+1 <= w+4 and .55*h <= np.ptp(ys)+1 <= h+5):
            continue
        if np.diff(np.unique(xs)).max() > h*.9:
            continue
        light = delta > 42
        dark = delta < -42
        primary, secondary = sorted((light, dark), key=lambda mask: mask.sum(), reverse=True)
        def color(mask):
            solid = mask & (abs(delta) >= np.percentile(abs(delta[mask]), 60))
            return np.median(rgb[solid], axis=0).astype(int).tolist()
        result = dict(style="side-rails", box=[left, top, right, bottom],
                      source=source, translation=translation, foreground=color(primary))
        if secondary.sum() > .25*primary.sum():
            result["outline"] = color(secondary)
        elif primary is light:
            # BC1 endpoints mix opposite hues. Lift the ink and add a dark
            # contour on saturated backgrounds so thin strokes stay readable.
            background = np.median(edges, axis=(0, 1))
            if np.ptp(background) > 80:
                result["foreground"] = [max(205, c) for c in result["foreground"]]
                result["outline"] = (background * .42).astype(int).tolist()
        return result
    return None


def stacked_label(row, image, terms, reader, deadline, missing):
    """Split only two detached rows of lettering. Require both translations."""
    width, height = image.size
    if not (30 <= height <= 150 and 1.2 <= width/height <= 6):
        return []
    boxes = [hit["box"] for hit in row.get("hits", [])]
    mid = height//2
    if not (any(b <= mid+1 for x,y,r,b in boxes) and any(y >= mid-1 for x,y,r,b in boxes)):
        return []
    alpha = image.getchannel("A")
    if alpha.crop((0, mid-1, width, mid+1)).getextrema()[1] > 128:
        return []
    result = []
    for top, bottom in ((0, mid), (mid, height)):
        if time.monotonic() >= deadline:
            return []
        half = image.crop((0, top, width, bottom))
        mask = half.getchannel("A")
        visible = mask.point(lambda a: 255 if a >= 160 else 0).getbbox()
        if not visible or not .06 <= sum(mask.histogram()[224:])/(width*half.height) <= .73:
            return []
        x, y, r, b = visible
        if b-y < half.height*.6 or r-x < width*.4:
            return []
        text, score = reader.read(half, "#303030")
        if not text or score < .90 or not .55 <= (r-x)/((b-y)*len(text)) <= 1.45:
            return []
        other, confidence = reader.read(half, "#eeeeee")
        if other != text or confidence < .85 or max(score, confidence) < .96:
            return []
        meaning = translate_line(text, terms)
        if not meaning:
            if missing is not None and min(score, confidence) >= .94 and re.fullmatch("[가-힣]{2,24}", text):
                missing.add(text)
            return []
        pixels = [p[:3] for p in half.get_flattened_data() if p[3] >= 224]
        result.append(dict(style="transparent", box=[0, top, width, bottom], stacked=True, source=meaning[0],
                           translation=meaning[1], foreground=dominant_color(pixels)))
    return result


def plan_lines(row, image, terms, reader, deadline, missing=None):
    stacked = stacked_label(row, image, terms, reader, deadline, missing)
    if stacked:
        return stacked
    proposals = []
    for box, isolated in lines(row, image):
        if time.monotonic() >= deadline:
            break
        x, y, r, b = box
        h = b-y
        if any(intersects(box, proposal["box"]) for proposal in proposals):
            continue
        first = expanded(box, image.size, max(2, round(h*.13)))
        text, score = reader.read(image.crop(first), "#303030")
        meaning = translate_line(text, terms)
        if not text or score < .78 or not .54 <= (r-x)/(h*len(text)) <= 1.55:
            continue
        if not meaning and (missing is None or score < .94 or not re.fullmatch("[가-힣]{2,24}", text)):
            continue
        second = expanded(box, image.size, max(1, round(h*.04)))
        if second == first and image.crop(first).getchannel("A").getextrema()[0] == 255:
            continue
        other, confidence = reader.read(image.crop(second), "#eeeeee")
        if other != text or min(score, confidence) < .78 or max(score, confidence) < (.97 if len(text) <= 2 else .90):
            continue
        if not meaning:
            if confidence >= .94:
                missing.add(text)
            continue
        source, translation = meaning
        if isolated:
            # Never discard a second line, a detached badge, or an opaque panel.
            if any((hit["box"][3]-hit["box"][1]) < h*.42 and hit["box"][2]-hit["box"][0] > (r-x)*.35
                   for hit in row.get("hits", [])):
                continue
            pixels = [p[:3] for p in image.crop(box).get_flattened_data() if p[3] >= 224]
            if not .06 <= len(pixels)/((r-x)*h) <= .73:
                continue
            alpha = image.getchannel("A").crop(box)
            if any(sum(alpha.crop(edge).histogram()[160:]) > .85*(r-x)
                   for edge in [(0,i,r-x,i+1) for i in (0,1,h-2,h-1)]):
                continue  # horizontal frame or underline
            pixels.sort(key=lambda p: 3*p[0]+6*p[1]+p[2])
            light, dark = pixels[len(pixels)*9//10], pixels[len(pixels)//10]
            foreground = dominant_color(pixels)
            proposal = dict(style="transparent", box=list(image.getchannel("A").getbbox()),
                            source=source, translation=translation, foreground=foreground)
            if sum(light)-sum(dark) > 245:
                proposal.update(foreground=light, outline=dark)
            return [proposal]
        proposal = strip_label(image, box, source, translation) or plan_region(image, box, source, translation, margin_limit=2)
        if proposal.get("style") == "regional-ink":
            # A keyed eraser can leave a second colour of the original glyph behind.
            # Use the clean side rails instead when they agree across the label.
            left, top, right, bottom = proposal["box"]
            if left >= 2 and right+2 <= image.width:
                rails = [image.crop((i, top, i+2, bottom)).convert("RGB") for i in (left-2, right)]
                if all(max(abs(a-b) for a,b in zip(*colors)) <= 35
                       for colors in zip(*(rail.get_flattened_data() for rail in rails))):
                    proposal["style"] = "side-rails"
        if "style" not in proposal or (proposal["style"] == "regional-ink" and proposal["tolerance"] < 150):
            proposal = button_label(image, box, source, translation)
            if not proposal:
                continue
        area = proposal["box"]
        if any(intersects(area, p["box"]) for p in proposals):
            continue
        if proposal["style"] != "dark-strip" and any(intersects(area, reg["box"]) and not same_region(box, reg["box"]) and
               not (x-2 <= reg["box"][0] and reg["box"][2] <= r+2 and
                    y-2 <= reg["box"][1] and reg["box"][3] <= b+2)
               for reg in row.get("regions", [])):
            continue
        proposals.append(proposal)
    return proposals
