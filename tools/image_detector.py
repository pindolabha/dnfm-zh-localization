"""Find lines in Korean UI art independently of the OS language pack."""
from functools import lru_cache
import hashlib
import os
from pathlib import Path
import sys
from threading import Lock

from PIL import Image

from image_localization import same_region
from korean_lines import expanded

MODEL = "ch_PP-OCRv5_det_mobile.onnx"
SHA = "4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae"


class Detector:
    def __init__(self, path):
        import onnxruntime as ort
        import cv2
        cv2.setNumThreads(1)
        if hashlib.sha256(path.read_bytes()).hexdigest() != SHA:
            raise ValueError("Unexpected OCR detector checksum")
        options = ort.SessionOptions()
        options.inter_op_num_threads = 1
        options.intra_op_num_threads = min(os.cpu_count() or 1, 3)
        options.add_session_config_entry("session.intra_op.allow_spinning", "0")
        # Avoid growing an allocator arena to the size of the largest banner.
        options.enable_cpu_mem_arena = False
        options.enable_mem_pattern = False
        self.session = ort.InferenceSession(str(path), sess_options=options, providers=["CPUExecutionProvider"])
        self.input = self.session.get_inputs()[0].name
        self.lock = Lock()

    def regions(self, image, background="#444444", scale=None):
        import cv2
        import numpy as np
        w, h = image.size
        rgb = Image.new("RGB", (w, h), background)
        rgb.paste(image, mask=image.getchannel("A"))
        scale = scale or min(1024/max(w, h), max(1.0, min(3., 144/h)))
        width, height = (max(32, round(dim*scale/32)*32) for dim in (w, h))
        pixels = cv2.resize(np.asarray(rgb), (width, height), interpolation=cv2.INTER_LINEAR)
        data = pixels[:, :, ::-1].astype(np.float32) / 255
        data -= np.array([.485, .456, .406], dtype=np.float32)
        data /= np.array([.229, .224, .225], dtype=np.float32)
        with self.lock:
            heat = self.session.run(None, {self.input: data.transpose(2, 0, 1)[None]})[0][0, 0]
        contours = cv2.findContours((heat >= .28).astype('uint8'), cv2.RETR_LIST, cv2.CHAIN_APPROX_SIMPLE)[0]
        boxes = []
        for contour in contours:
            if cv2.contourArea(contour) < 10:
                continue
            x, y, bw, bh = cv2.boundingRect(contour)
            if bw < bh*.92 or bh < 3:
                continue
            if heat[y:y+bh, x:x+bw].mean() < .38:
                continue
            # Unclip a DB text kernel to include its strokes and outline.
            extra = 1.55*cv2.contourArea(contour)/max(1., cv2.arcLength(contour, True))
            box = (max(0, round((x-extra)*w/width)), max(0, round((y-extra)*h/height)),
                   min(w, round((x+bw+extra)*w/width)), min(h, round((y+bh+extra)*h/height)))
            if box[2]-box[0] >= 14 and box[3]-box[1] >= 8:
                boxes.append(box)
        return sorted(boxes, key=lambda b: (b[1], b[0]))


@lru_cache(maxsize=1)
def local_detector():
    root = Path(getattr(sys, "_MEIPASS", Path(__file__).resolve().parents[1] / "output/models"))
    if not (root/MODEL).is_file():
        return None
    return Detector(root/MODEL)


def find_lines(image, detector, reader, extra=()):
    """Read text even if the first OCR pass could not see any words."""
    alpha = image.getchannel("A")
    visible = alpha.point(lambda a: 255 if a > 96 else 0).getbbox()
    if not visible:
        return []
    background = "#444444"
    w, h = image.size
    regions = detector.regions(image, background)
    for box in extra:
        if not any(same_region(box, b) for b in regions):
            regions.append(box)
    l, t, r, b = visible
    if (not regions and 1.4 <= (r-l)/(b-t) <= 16 and h < 156 and b-t >= 11 and
            alpha.histogram()[0] > w*h*.19):
        regions.append(visible)
    result = []
    # Detection is in reading order. A per-image cut-off discarded every
    # label below the first few rows on dense menus and texture sheets.
    # Decode one crop at a time and discard only duplicate coordinates.
    for box in dict.fromkeys(map(tuple, regions)):
        x, y, u, v = box
        crop = image.crop(box)
        first = reader.read_text(crop, background)
        best = first
        if best[1] < .94 or not best[0]:
            pad = max(2, round((v-y)*.13))
            area = expanded(box, image.size, pad)
            alt = reader.read_text(image.crop(area), "#eeeeee" if crop.getchannel("A").getextrema()[0]<100 else background)
            if alt[1] > best[1]:
                best = alt
        if best[0]:
            result.append((best[0], round(best[1], 4), list(box)))
    return result
