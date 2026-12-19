"""Bundle license files from the exact versions used by the image worker."""
from importlib.metadata import distribution
from pathlib import Path
import sys


def write_notices(destination):
    mit = (destination / "translation-model/LICENSE").read_text("utf-8")
    # Both components use the standard MIT text.
    mt_terms = mit[mit.index("Permission is hereby granted"):]
    ct = """CTranslate2
https://github.com/OpenNMT/CTranslate2/blob/master/LICENSE
MIT License

Copyright (c) 2018-     SYSTRAN.
Copyright (c) 2019-     The OpenNMT Authors.
""" + mt_terms
    details = ["""Offline image localization components

M2M-100
The model license and README appear at the beginning of this page.

SentencePiece and PP-OCRv5 are provided under the Apache License 2.0.
The complete Apache License is included with the OpenCV notices below.
https://github.com/google/sentencepiece/blob/v0.2.1/LICENSE
https://github.com/PaddlePaddle/PaddleOCR/blob/main/LICENSE
https://github.com/RapidAI/RapidOCR

""", ct]
    for name, paths in [
        ("onnxruntime", ["onnxruntime/LICENSE", "onnxruntime/ThirdPartyNotices.txt"]),
        ("opencv-python-headless", ["cv2/LICENSE.txt", "cv2/LICENSE-3RD-PARTY.txt"]),
    ]:
        package = distribution(name)
        details.append(f"{name} {package.version}")
        for path in paths:
            details.append(Path(package.locate_file(path)).read_text("utf-8-sig"))
    (destination / "IMAGE-NOTICES.txt").write_text("\n\n".join(details), "utf-8")


if __name__ == "__main__":
    write_notices(Path(sys.argv[1]))
