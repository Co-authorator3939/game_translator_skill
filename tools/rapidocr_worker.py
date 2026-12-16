#!/usr/bin/env python3
"""
Persistent local open-source neural OCR worker (RapidOCR / PP-OCR ONNX).
Prefers the multi-language `rapidocr` package (supporting Japanese, Traditional/Simplified
Chinese, English, Korean via LangRec) and falls back to `rapidocr_onnxruntime` if needed.

Protocol (UTF-8 JSON lines over stdin/stdout):
  Startup -> stdout: {"ready": true, "engine": "rapidocr", "lang": "ja"}
                     or {"ready": false, "error": "..."}
  Request -> stdin : {"path": "<abs_image_path>"}   (or {"cmd": "quit"})
  Reply   -> stdout: {"lines": ["line1", ...]}      or {"error": "..."}
"""

import argparse
import base64
import io
import json
import sys


def _init_engine(lang_tag: str):
    lang = (lang_tag or "ja").strip().lower()
    # 1) Prefer modern `rapidocr` package (multi-language PP-OCR ONNX)
    try:
        from rapidocr import RapidOCR, LangRec  # type: ignore

        lang_map = {
            "ja": LangRec.JAPAN,
            "jp": LangRec.JAPAN,
            "zh-hant": LangRec.CHINESE_CHT,
            "zh-tw": LangRec.CHINESE_CHT,
            "zh-hk": LangRec.CHINESE_CHT,
            "zh": LangRec.CH,
            "en": LangRec.EN,
            "ko": LangRec.KOREAN,
        }
        rec_lang = LangRec.JAPAN
        for prefix, val in lang_map.items():
            if lang == prefix or lang.startswith(prefix + "-"):
                rec_lang = val
                break

        engine = RapidOCR(
            params={
                "Rec.lang_type": rec_lang,
                "Global.use_cls": False,
                "Det.limit_type": "max",
                "Det.limit_side_len": 1280,
                "EngineConfig.onnxruntime.intra_op_num_threads": 4,
                "Global.log_level": "error",
            }
        )
        return ("rapidocr", engine)
    except Exception as e_new:
        # 2) Fallback to legacy `rapidocr_onnxruntime` (Chinese/English model)
        try:
            from rapidocr_onnxruntime import RapidOCR as LegacyRapidOCR  # type: ignore

            engine = LegacyRapidOCR(use_cls=False)
            return ("rapidocr_onnxruntime", engine)
        except Exception as e_old:
            raise RuntimeError(
                f"RapidOCR 套件未安裝（請執行 pip install rapidocr onnxruntime pillow）：{e_new} / {e_old}"
            )


def _run_ocr(kind: str, engine, path: str):
    if kind == "rapidocr":
        res = engine(path)
        if not res or not getattr(res, "txts", None):
            return []
        txts = list(res.txts)
        boxes = getattr(res, "boxes", None)
        if boxes is not None and len(boxes) == len(txts):
            items = []
            for box, txt in zip(boxes, txts):
                t = (txt or "").strip()
                if not t:
                    continue
                ys = [pt[1] for pt in box]
                xs = [pt[0] for pt in box]
                items.append((sum(ys) / len(ys), min(xs), t))
            items.sort(key=lambda it: (round(it[0] / 12.0), it[1]))
            return [it[2] for it in items]
        return [t.strip() for t in txts if t and t.strip()]

    # Legacy rapidocr_onnxruntime
    res, _ = engine(path)
    if not res:
        return []
    items = []
    for entry in res:
        box, txt = entry[0], entry[1]
        t = (txt or "").strip()
        if not t:
            continue
        ys = [pt[1] for pt in box]
        xs = [pt[0] for pt in box]
        items.append((sum(ys) / len(ys), min(xs), t))
    items.sort(key=lambda it: (round(it[0] / 12.0), it[1]))
    return [it[2] for it in items]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--lang", default="ja", help="Language tag (ja, zh-Hant, zh, en, ko)")
    args = parser.parse_args()

    try:
        sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
        sys.stdin.reconfigure(encoding="utf-8")
    except Exception:
        pass

    try:
        kind, engine = _init_engine(args.lang)
    except Exception as exc:
        print(json.dumps({"ready": False, "error": str(exc)}, ensure_ascii=False), flush=True)
        return 1

    print(
        json.dumps({"ready": True, "engine": kind, "lang": args.lang}, ensure_ascii=False),
        flush=True,
    )

    for raw in sys.stdin:
        raw = raw.lstrip("\ufeff").strip()
        if not raw:
            continue
        try:
            req = json.loads(raw)
        except Exception as exc:
            print(json.dumps({"error": f"bad json: {exc}"}, ensure_ascii=False), flush=True)
            continue

        if req.get("cmd") == "quit":
            break

        img_input = None
        png_b64 = req.get("png_b64", "")
        if png_b64:
            try:
                from PIL import Image
                import numpy as np
                raw_bytes = base64.b64decode(png_b64)
                img_input = np.array(Image.open(io.BytesIO(raw_bytes)).convert("RGB"))[:, :, ::-1].copy()
            except Exception as exc:
                print(json.dumps({"error": f"bad png_b64: {exc}"}, ensure_ascii=False), flush=True)
                continue
        else:
            path = req.get("path", "")
            if not path:
                print(json.dumps({"lines": []}, ensure_ascii=False), flush=True)
                continue
            img_input = path

        try:
            lines = _run_ocr(kind, engine, img_input)
            print(json.dumps({"lines": lines}, ensure_ascii=False), flush=True)
        except Exception as exc:
            print(json.dumps({"error": str(exc)}, ensure_ascii=False), flush=True)

    return 0


if __name__ == "__main__":
    sys.exit(main())
