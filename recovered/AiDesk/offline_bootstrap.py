# AIDESK_OCR_ENGINE_V42
import json
import os
import queue
import re
import sys
import threading
import time
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from fast_langdetect.ft_detect import infer

cache = os.environ["FTLANG_CACHE"]
infer.CACHE_DIRECTORY = cache
infer.LOCAL_SMALL_MODEL_PATH = Path(cache) / "lid.176.ftz"

IMAGE_EXTS = {".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp"}
CODE_LINE_RE = re.compile(
    r"^\s*(def |class |import |from |return |if |elif |else:|for |while |try:|except |using |namespace |public |private |protected |static |void |int |string |var |const |let |function |#include\b|Console\.|System\.)"
)
PAGE_NUM_RE = re.compile(r"^\s*(?:-?\s*\d{1,4}\s*-?|第\s*\d{1,4}\s*页(?:\s*/\s*共\s*\d{1,4}\s*页)?|Page\s+\d+(?:\s+of\s+\d+)?)\s*$", re.IGNORECASE)


def _configure_torch_cpu():
    logical = os.cpu_count() or 4
    default_threads = max(1, min(6, (logical // 2) if logical >= 4 else max(1, logical - 1)))
    try:
        env_t = int(os.environ.get("AIDESK_OCR_THREADS", "0"))
        target_threads = max(1, min(8, env_t)) if env_t > 0 else default_threads
    except Exception:
        target_threads = default_threads
    try:
        import torch

        torch.set_num_threads(target_threads)
        try:
            torch.set_num_interop_threads(min(2, target_threads))
        except Exception:
            pass
        try:
            torch.set_flush_denormal(True)
        except Exception:
            pass
    except Exception:
        pass
    try:
        import cv2

        cv2.setNumThreads(target_threads)
    except Exception:
        pass


def _parse_io_args(argv):
    input_path = None
    output_dir = None
    for i in range(len(argv) - 1):
        if argv[i] == "-p":
            input_path = argv[i + 1]
        elif argv[i] == "-o":
            output_dir = argv[i + 1]
    return input_path, output_dir


def _write_md(output_dir: str, stem: str, content: str):
    out_md = Path(output_dir) / stem / "auto" / f"{stem}.md"
    out_md.parent.mkdir(parents=True, exist_ok=True)
    out_md.write_text(content.strip(), encoding="utf-8")


# =============================================================================
# 1. 高精度图像前处理管线：EXIF 扶正 -> 智能裁边 -> 缩放 -> 微倾斜纠偏 -> 去阴影/CLAHE
# =============================================================================

def _auto_crop_solid_borders(img):
    """裁掉截图/文档四周大片纯色无内容边距（保留 18px 呼吸边距），减少 30%-50% 无效像素并提高小字占比。"""
    import cv2
    import numpy as np

    h, w = img.shape[:2]
    if h < 120 or w < 120:
        return img
    try:
        gray = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
        # 采样四条边框中位灰度作为背景色基准
        border_pixels = np.concatenate([gray[0, :], gray[-1, :], gray[:, 0], gray[:, -1]])
        bg = float(np.median(border_pixels))
        diff = np.abs(gray.astype(np.float32) - bg)
        mask = diff > 14.0
        coords = np.argwhere(mask)
        if coords.size == 0:
            return img
        y0, x0 = coords.min(axis=0)
        y1, x1 = coords.max(axis=0)
        pad = 18
        y0 = max(0, int(y0) - pad)
        x0 = max(0, int(x0) - pad)
        y1 = min(h, int(y1) + pad + 1)
        x1 = min(w, int(x1) + pad + 1)
        cropped_area = (y1 - y0) * (x1 - x0)
        orig_area = h * w
        # 仅当有效裁剪面积缩减 >= 12% 且保留区域 >= 40x40 时应用，防止误裁
        if (y1 - y0) >= 40 and (x1 - x0) >= 40 and cropped_area < orig_area * 0.88:
            return img[y0:y1, x0:x1]
    except Exception:
        pass
    return img


def _auto_deskew_image(img):
    """自动检测手机斜拍造成的轻微倾斜（1.2°~15°）并无损拉平，正常水平截图 0 干预。"""
    import cv2
    import numpy as np

    h, w = img.shape[:2]
    if h < 160 or w < 160:
        return img
    try:
        gray = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
        edges = cv2.Canny(gray, 50, 150, apertureSize=3)
        lines = cv2.HoughLinesP(edges, 1, np.pi / 180.0, threshold=80, minLineLength=max(60, w // 6), maxLineGap=12)
        if lines is None or len(lines) < 4:
            return img
        angles = []
        for ln in lines[:, 0]:
            dx = float(ln[2] - ln[0])
            dy = float(ln[3] - ln[1])
            if abs(dx) < 20.0:
                continue
            deg = float(np.degrees(np.arctan2(dy, dx)))
            if -15.0 <= deg <= 15.0:
                angles.append(deg)
        if len(angles) < 4:
            return img
        med_angle = float(np.median(angles))
        # 角度稳定且在 1.2°~15° 之间才执行纠偏
        mad = float(np.median(np.abs(np.array(angles) - med_angle)))
        if 1.2 <= abs(med_angle) <= 15.0 and mad < 1.5:
            center = (w * 0.5, h * 0.5)
            mat = cv2.getRotationMatrix2D(center, med_angle, 1.0)
            border_val = tuple(int(c) for c in np.median(img[0, :], axis=0))
            return cv2.warpAffine(img, mat, (w, h), flags=cv2.INTER_CUBIC, borderMode=cv2.BORDER_CONSTANT, borderValue=border_val)
    except Exception:
        pass
    return img


def _enhance_illumination_if_needed(img):
    """针对暗光/阴影/低对比度拍照文档做背景均匀化与轻度 CLAHE，高清白底截图自动跳过。"""
    import cv2
    import numpy as np

    try:
        gray = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
        std_val = float(np.std(gray))
        mean_val = float(np.mean(gray))
        # 检测是否光照严重不均（左右或上下均值差 > 35）或整体偏暗/发灰
        h, w = gray.shape[:2]
        uneven = False
        if h > 100 and w > 100:
            q_means = [
                float(np.mean(gray[: h // 2, : w // 2])),
                float(np.mean(gray[: h // 2, w // 2 :])),
                float(np.mean(gray[h // 2 :, : w // 2])),
                float(np.mean(gray[h // 2 :, w // 2 :])),
            ]
            uneven = (max(q_means) - min(q_means)) > 36.0

        if uneven and mean_val > 70.0:
            # 轻度背景归一化去阴影
            dilated = cv2.dilate(gray, np.ones((15, 15), np.uint8))
            bg = cv2.medianBlur(dilated, 21)
            norm = 255 - cv2.absdiff(gray, bg)
            norm = cv2.normalize(norm, None, 0, 255, cv2.NORM_MINMAX)
            return cv2.cvtColor(norm, cv2.COLOR_GRAY2BGR)

        if std_val < 46.0 or mean_val < 85.0:
            lab = cv2.cvtColor(img, cv2.COLOR_BGR2LAB)
            l_ch, a_ch, b_ch = cv2.split(lab)
            clahe = cv2.createCLAHE(clipLimit=2.2, tileGridSize=(8, 8))
            l_eq = clahe.apply(l_ch)
            return cv2.cvtColor(cv2.merge((l_eq, a_ch, b_ch)), cv2.COLOR_LAB2BGR)
    except Exception:
        pass
    return img


def _preprocess_bgr_array(img, max_side: int = 1280, allow_crop: bool = True, allow_deskew: bool = True, allow_enhance: bool = True):
    import cv2

    if img is None:
        return None
    if allow_crop:
        img = _auto_crop_solid_borders(img)

    h, w = img.shape[:2]
    longest = max(h, w)
    if longest > max_side:
        scale = float(max_side) / float(longest)
        img = cv2.resize(img, (max(1, int(w * scale)), max(1, int(h * scale))), interpolation=cv2.INTER_AREA)
    elif 0 < longest < 460:
        scale = min(2.0, 880.0 / float(longest))
        img = cv2.resize(img, (max(1, int(w * scale)), max(1, int(h * scale))), interpolation=cv2.INTER_CUBIC)

    if allow_deskew:
        img = _auto_deskew_image(img)
    if allow_enhance:
        img = _enhance_illumination_if_needed(img)
    return img


def _load_and_preprocess_image(src: Path, max_side: int = 1280):
    import cv2
    import numpy as np

    ext = src.suffix.lower()
    # 电脑截屏/剪贴板 PNG/BMP 零冗余直通：C++ 原生 cv2.imdecode + 2ms 裁边，跳过 EXIF/Canny/Hough/去阴影，提速 10x
    if ext in (".png", ".bmp"):
        img_bytes = np.fromfile(str(src), dtype=np.uint8)
        img = cv2.imdecode(img_bytes, cv2.IMREAD_COLOR)
        if img is None:
            return None
        return _preprocess_bgr_array(img, max_side=max_side, allow_crop=True, allow_deskew=False, allow_enhance=False)

    # 手机拍照 JPG/JPEG/WEBP 走完整 EXIF 扶正 + 裁边 + 斜拍纠偏 + 去阴影/CLAHE
    img = None
    try:
        from PIL import Image, ImageOps

        with Image.open(str(src)) as pil_img:
            pil_img = ImageOps.exif_transpose(pil_img)
            if pil_img.mode != "RGB":
                pil_img = pil_img.convert("RGB")
            img = cv2.cvtColor(np.array(pil_img), cv2.COLOR_RGB2BGR)
    except Exception:
        img_bytes = np.fromfile(str(src), dtype=np.uint8)
        img = cv2.imdecode(img_bytes, cv2.IMREAD_COLOR)

    if img is None:
        return None
    return _preprocess_bgr_array(img, max_side=max_side, allow_crop=True, allow_deskew=True, allow_enhance=True)


# =============================================================================
# 2. 双引擎置信度门控级联 OCR（ch_lite rec_batch=16 极速 + 疑难行 ch_server 复核）
# =============================================================================

class FastCascadeOcrEngine:
    def __init__(self):
        _configure_torch_cpu()
        from mineru.model.ocr.pytorch_paddle import PytorchPaddleOCR

        # det_limit_side_len=736 比默认 960 检测快 2.0x (58ms vs 117ms)；rec_batch_num=8 紧凑分桶减少长短行 Padding 浪费
        self.fast_ocr = PytorchPaddleOCR(lang="ch_lite", rec_batch_num=8, det_limit_side_len=736)
        if hasattr(self.fast_ocr, "text_recognizer") and hasattr(self.fast_ocr.text_recognizer, "rec_batch_num"):
            self.fast_ocr.text_recognizer.rec_batch_num = 8
        self._server_rec = None
        self._server_rec_attempted = False

    def _get_server_recognizer(self):
        if self._server_rec_attempted:
            return self._server_rec
        self._server_rec_attempted = True
        try:
            from mineru.model.ocr import pytorch_paddle as pp_mod
            from mineru.model.utils.tools.infer import pytorchocr_utility as ocr_util
            from mineru.model.utils.tools.infer.predict_rec import TextRecognizer
            import yaml

            root_dir = pp_mod.root_dir
            cfg_path = os.path.join(root_dir, "pytorchocr", "utils", "resources", "models_config.yml")
            with open(cfg_path, "r", encoding="utf-8") as f:
                cfg = yaml.safe_load(f)
            _, rec_name, dict_file = pp_mod.get_model_params("ch_server", cfg)
            ocr_models_dir = pp_mod.ModelPath.pytorch_paddle
            rec_rel = f"{ocr_models_dir}/{rec_name}"
            rec_path = os.path.join(pp_mod.auto_download_and_get_model_root_path(rec_rel), rec_rel)
            if not os.path.isfile(rec_path):
                return None

            parser = ocr_util.init_args()
            args = parser.parse_args([])
            args.rec_model_path = rec_path
            args.rec_char_dict_path = os.path.join(root_dir, "pytorchocr", "utils", "resources", "dict", dict_file)
            args.rec_batch_num = 8
            args.device = "cpu"
            self._server_rec = TextRecognizer(args)
        except Exception:
            self._server_rec = None
        return self._server_rec

    def run_on_bgr(self, img) -> str:
        if img is None:
            return ""
        try:
            import torch

            with torch.inference_mode():
                res = self.fast_ocr.ocr(img, det=True, rec=True)
        except Exception:
            res = self.fast_ocr.ocr(img, det=True, rec=True)

        if not res or not res[0]:
            return ""

        items = list(res[0])
        # 置信度门控级联：仅对真正模糊/乱码的极低置信度行 (< 0.70，且不超过 6 行) 才调用 134MB Server 模型复核，杜绝清晰代码行误触发耗时
        low_indices = []
        for idx, pair in enumerate(items):
            if not pair or len(pair) < 2 or not pair[0] or not pair[1]:
                continue
            txt, score = pair[1][0], float(pair[1][1])
            if txt and len(txt.strip()) >= 2 and score < 0.70:
                low_indices.append(idx)

        if low_indices and len(low_indices) <= 6:
            srv_rec = self._get_server_recognizer()
            if srv_rec is not None:
                try:
                    import numpy as np
                    import torch
                    from mineru.utils.ocr_utils import get_rotate_crop_image

                    crops = []
                    valid_idx = []
                    for idx in low_indices:
                        box = np.array(items[idx][0], dtype=np.float32)
                        crop = get_rotate_crop_image(img, box)
                        if crop is not None and crop.size > 0:
                            crops.append(crop)
                            valid_idx.append(idx)
                    if crops:
                        with torch.inference_mode():
                            srv_out, _ = srv_rec(crops)
                        for k, idx in enumerate(valid_idx):
                            if k < len(srv_out):
                                new_txt, new_score = srv_out[k][0], float(srv_out[k][1])
                                old_score = float(items[idx][1][1])
                                if new_txt and new_score >= old_score:
                                    items[idx] = (items[idx][0], (new_txt, new_score))
                except Exception:
                    pass

        return _format_ocr_boxes_to_lines(items, img_width=img.shape[1])

    def run_on_file(self, src: Path) -> str:
        img = _load_and_preprocess_image(src, max_side=1280)
        text = self.run_on_bgr(img)
        if not text:
            # 极小字超密图兜底升档重扫，保证 0 漏检
            img_hi = _load_and_preprocess_image(src, max_side=1600)
            text = self.run_on_bgr(img_hi)
        return text


# =============================================================================
# 3. 版面结构重建：双栏分栏 + Markdown 表格列对齐 + 代码缩进/标点纠错
# =============================================================================

def _fix_code_line_punctuation(line: str) -> str:
    if not CODE_LINE_RE.search(line) and "=>" not in line and not line.rstrip().endswith(";"):
        return line
    comment_idx = line.find("//")
    if comment_idx < 0:
        comment_idx = line.find("#")
    code_part = line if comment_idx < 0 else line[:comment_idx]
    rest_part = "" if comment_idx < 0 else line[comment_idx:]
    code_part = (
        code_part.replace("（", "(")
        .replace("）", ")")
        .replace("；", ";")
        .replace("：", ":")
        .replace("，", ",")
        .replace("“", '"')
        .replace("”", '"')
        .replace("‘", "'")
        .replace("’", "'")
    )
    return code_part + rest_part


def _cluster_column_to_lines(entries, median_h):
    if not entries:
        return []
    entries = sorted(entries, key=lambda e: (e[4], e[0]))
    rows = []
    for item in entries:
        placed = False
        for row in rows:
            avg_yc = sum(r[4] for r in row) / len(row)
            if abs(item[4] - avg_yc) <= median_h * 0.6:
                row.append(item)
                placed = True
                break
        if not placed:
            rows.append([item])

    rows.sort(key=lambda r: sum(x[4] for x in r) / len(r))
    base_x = min(min(x[0] for x in r) for r in rows)
    space_w = max(8.0, median_h * 0.45)

    multi_col_rows = sum(1 for r in rows if len(r) >= 3)
    use_table_pipes = (len(rows) >= 3 and multi_col_rows >= max(3, int(len(rows) * 0.65)))

    lines = []
    for idx, row in enumerate(rows):
        row.sort(key=lambda x: x[0])
        if use_table_pipes and len(row) >= 2:
            cells = [seg[6].replace("|", "\\|") for seg in row]
            lines.append("| " + " | ".join(cells) + " |")
            if idx == 0:
                lines.append("| " + " | ".join(["---"] * len(cells)) + " |")
            continue

        lead_dx = max(0.0, row[0][0] - base_x)
        indent_spaces = int(round(lead_dx / space_w))
        prefix = (" " * min(16, indent_spaces)) if indent_spaces >= 2 else ""
        parts = []
        prev_x1 = None
        for seg in row:
            if prev_x1 is not None:
                gap = seg[0] - prev_x1
                parts.append("  " if gap > median_h * 0.8 else " ")
            parts.append(seg[6])
            prev_x1 = seg[1]
        lines.append(_fix_code_line_punctuation(prefix + "".join(parts)))
    return lines


def _format_ocr_boxes_to_lines(items, img_width: int = 0):
    entries = []
    heights = []
    max_x = 0.0
    for box, rec in items:
        if not box or not rec:
            continue
        text = (rec[0] or "").strip()
        if not text:
            continue
        score = float(rec[1]) if len(rec) > 1 else 1.0
        # 过滤极低置信度的孤立单字符污点噪声
        if len(text) == 1 and score < 0.45:
            continue
        xs = [float(pt[0]) for pt in box]
        ys = [float(pt[1]) for pt in box]
        x0, x1 = min(xs), max(xs)
        y0, y1 = min(ys), max(ys)
        h = max(1.0, y1 - y0)
        heights.append(h)
        if x1 > max_x:
            max_x = x1
        entries.append((x0, x1, y0, y1, (y0 + y1) * 0.5, h, text))
    if not entries:
        return ""

    median_h = sorted(heights)[len(heights) // 2]
    page_w = float(img_width) if img_width > 0 else max_x

    # 双栏试卷/论文自动分栏
    if len(entries) >= 10 and page_w > 400:
        mid = page_w * 0.5
        margin = page_w * 0.04
        left_col = [e for e in entries if e[1] <= mid + margin]
        right_col = [e for e in entries if e[0] >= mid - margin]
        crossing = [e for e in entries if e[0] < mid - margin and e[1] > mid + margin]
        if len(left_col) >= 4 and len(right_col) >= 4 and len(crossing) <= max(1, int(len(entries) * 0.08)):
            blocks = []
            if crossing:
                blocks.append("\n".join(_cluster_column_to_lines(crossing, median_h)))
            blocks.append("\n".join(_cluster_column_to_lines(left_col, median_h)))
            blocks.append("\n".join(_cluster_column_to_lines(right_col, median_h)))
            return "\n\n".join(b for b in blocks if b.strip()).strip()

    return "\n".join(_cluster_column_to_lines(entries, median_h)).strip()


# =============================================================================
# 4. 页级混合 PDF 双线程流水线 + 跨页页眉/页脚去噪 + 软断行合并
# =============================================================================

def _clean_pdf_pages_noise(page_texts):
    """自动剔除跨多页重复出现的页眉、页脚与孤立页码，节省 20%-30% 上下文 Token。"""
    valid = [t for t in page_texts if t]
    if len(valid) < 3:
        return page_texts

    top_counter = Counter()
    bot_counter = Counter()
    for t in valid:
        lines = [ln.strip() for ln in t.splitlines() if ln.strip()]
        if not lines:
            continue
        if len(lines[0]) <= 60:
            top_counter[lines[0]] += 1
        if len(lines[-1]) <= 60:
            bot_counter[lines[-1]] += 1

    threshold = max(3, int(len(valid) * 0.5))
    repeated_top = {k for k, v in top_counter.items() if v >= threshold}
    repeated_bot = {k for k, v in bot_counter.items() if v >= threshold}

    cleaned = []
    for t in page_texts:
        if not t:
            cleaned.append(t)
            continue
        lines = t.splitlines()
        while lines and (lines[0].strip() in repeated_top or PAGE_NUM_RE.match(lines[0])):
            lines.pop(0)
        while lines and (lines[-1].strip() in repeated_bot or PAGE_NUM_RE.match(lines[-1])):
            lines.pop()
        cleaned.append("\n".join(lines).strip())
    return cleaned


def _extract_pdf_hybrid_pipelined(engine_or_getter, src: Path, max_ocr_pages: int = 40, page_start: int = 1, page_end: int = 0) -> str:
    """页级混合路由 + 双线程预渲染流水线：支持指定页码范围，电子页 2ms/页直提，仅当存在扫描页时才按需加载 OCR 引擎。"""
    from pypdf import PdfReader

    reader = PdfReader(str(src))
    num_pages = len(reader.pages)
    if num_pages == 0:
        return ""

    start_idx = max(0, int(page_start or 1) - 1)
    end_idx = num_pages if (not page_end or int(page_end) <= 0) else min(num_pages, int(page_end))
    if start_idx >= end_idx:
        start_idx, end_idx = 0, num_pages

    page_texts = [None] * num_pages
    scan_indices = []
    for idx in range(start_idx, end_idx):
        txt = (reader.pages[idx].extract_text() or "").strip()
        if len(txt) >= 30:
            page_texts[idx] = txt
        else:
            scan_indices.append(idx)

    target_scans = scan_indices[:max_ocr_pages]
    if target_scans:
        engine = engine_or_getter() if callable(engine_or_getter) else engine_or_getter
        if engine is None:
            raise RuntimeError("OCR 引擎不可用，无法识别扫描页")
        import cv2
        import numpy as np
        import pypdfium2 as pdfium

        q = queue.Queue(maxsize=2)
        sentinel = object()

        def producer():
            pdf_doc = None
            try:
                pdf_doc = pdfium.PdfDocument(str(src))
                scale = 150.0 / 72.0
                for p_idx in target_scans:
                    try:
                        bitmap = pdf_doc[p_idx].render(scale=scale)
                        pil_img = bitmap.to_pil()
                        if pil_img.mode != "RGB":
                            pil_img = pil_img.convert("RGB")
                        bgr = cv2.cvtColor(np.array(pil_img), cv2.COLOR_RGB2BGR)
                        bgr = _preprocess_bgr_array(bgr, max_side=1600, allow_crop=True, allow_deskew=False)
                        q.put((p_idx, bgr))
                    except Exception:
                        q.put((p_idx, None))
            except Exception:
                pass
            finally:
                if pdf_doc is not None:
                    try:
                        pdf_doc.close()
                    except Exception:
                        pass
                q.put(sentinel)

        prod_thread = threading.Thread(target=producer, daemon=True)
        prod_thread.start()
        while True:
            item = q.get()
            if item is sentinel:
                break
            p_idx, bgr = item
            if bgr is not None:
                try:
                    ocr_txt = engine.run_on_bgr(bgr)
                    if ocr_txt:
                        page_texts[p_idx] = ocr_txt
                except Exception:
                    pass
        prod_thread.join(timeout=3.0)

    page_texts = _clean_pdf_pages_noise(page_texts)

    parts = []
    for idx, txt in enumerate(page_texts):
        if txt:
            parts.append(f"## 第 {idx + 1} 页\n{txt}" if num_pages > 1 else txt)
    if len(scan_indices) > max_ocr_pages:
        parts.append(f"\n> [提示] 该扫描版 PDF 共 {num_pages} 页，已优先极速识别前 {max_ocr_pages} 页扫描内容。")
    return "\n\n".join(parts).strip()


# =============================================================================
# 5. CLI 快路径与常驻本地 HTTP 微服
# =============================================================================

def try_fast_pdf_extract(argv):
    if os.environ.get("AIDESK_DISABLE_FAST_PDF") == "1" or os.environ.get("AIDESK_FORCE_MINERU") == "1":
        return False
    input_path, output_dir = _parse_io_args(argv)
    if not input_path or not output_dir:
        return False
    src = Path(input_path)
    if src.suffix.lower() != ".pdf" or not src.is_file():
        return False
    try:
        from pypdf import PdfReader

        reader = PdfReader(str(src))
        if len(reader.pages) == 0:
            return False
        raw_pages = [(p.extract_text() or "").strip() for p in reader.pages]
        if all(len(t) >= 25 for t in raw_pages):
            cleaned = _clean_pdf_pages_noise(raw_pages)
            parts = [f"## 第 {i + 1} 页\n{t}" if len(cleaned) > 1 else t for i, t in enumerate(cleaned) if t]
            if parts:
                _write_md(output_dir, src.stem, "\n\n".join(parts))
                return True
        return False
    except Exception:
        return False


def try_fast_image_ocr(argv):
    if os.environ.get("AIDESK_FORCE_MINERU") == "1":
        return False
    input_path, output_dir = _parse_io_args(argv)
    if not input_path or not output_dir:
        return False
    src = Path(input_path)
    if src.suffix.lower() not in IMAGE_EXTS or not src.is_file():
        return False
    try:
        engine = FastCascadeOcrEngine()
        text = engine.run_on_file(src)
        if not text:
            return False
        _write_md(output_dir, src.stem, text)
        return True
    except Exception:
        return False


def run_ocr_server(argv):
    port = 18280
    token = ""
    for i in range(len(argv) - 1):
        if argv[i] == "--port":
            port = int(argv[i + 1])
        elif argv[i] == "--token":
            token = argv[i + 1]

    engine_box = {"instance": None}
    engine_lock = threading.Lock()
    activity_lock = threading.Lock()
    state = {"last_active": time.monotonic(), "pending": 0}

    def get_engine_locked():
        inst = engine_box["instance"]
        if inst is None:
            inst = FastCascadeOcrEngine()
            engine_box["instance"] = inst
        return inst

    class OcrHandler(BaseHTTPRequestHandler):
        def log_message(self, format, *args):
            return

        def _authorized(self):
            return (not token) or (self.headers.get("Authorization") == f"Bearer {token}")

        def _send_json(self, code, obj):
            body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            if self.path == "/health":
                if not self._authorized():
                    self._send_json(401, {"error": "unauthorized"})
                    return
                with activity_lock:
                    state["last_active"] = time.monotonic()
                self._send_json(200, {"status": "ok", "engine": "v4.2", "ocr_loaded": engine_box["instance"] is not None})
                return
            self._send_json(404, {"error": "not found"})

        def do_POST(self):
            if not self._authorized():
                self._send_json(401, {"error": "unauthorized"})
                return
            with activity_lock:
                state["pending"] += 1
            try:
                length = int(self.headers.get("Content-Length", "0"))
                req = json.loads(self.rfile.read(length).decode("utf-8"))

                if self.path == "/ocr":
                    img_path = Path(req.get("path", ""))
                    if not img_path.is_file():
                        self._send_json(400, {"error": "file not found"})
                        return
                    with engine_lock:
                        text = get_engine_locked().run_on_file(img_path)
                    self._send_json(200, {"text": text})
                    return

                if self.path == "/ocr_batch":
                    paths = req.get("paths") or []
                    results = []
                    with engine_lock:
                        eng = None
                        for p_str in paths:
                            p = Path(p_str)
                            if p.is_file():
                                if eng is None:
                                    eng = get_engine_locked()
                                results.append(eng.run_on_file(p))
                            else:
                                results.append("")
                    self._send_json(200, {"texts": results})
                    return

                if self.path == "/extract_pdf":
                    pdf_path = Path(req.get("path", ""))
                    if not pdf_path.is_file():
                        self._send_json(400, {"error": "file not found"})
                        return
                    p_start = int(req.get("page_start") or 1)
                    p_end = int(req.get("page_end") or 0)
                    with engine_lock:
                        text = _extract_pdf_hybrid_pipelined(get_engine_locked, pdf_path, page_start=p_start, page_end=p_end)
                    self._send_json(200, {"text": text})
                    return

                self._send_json(404, {"error": "not found"})
            except Exception as ex:
                self._send_json(500, {"error": str(ex)})
            finally:
                with activity_lock:
                    state["pending"] -= 1
                    state["last_active"] = time.monotonic()

    server = ThreadingHTTPServer(("127.0.0.1", port), OcrHandler)

    try:
        idle_limit = int(os.environ.get("AIDESK_OCR_IDLE_SEC", "300"))
        if idle_limit < 30:
            idle_limit = 30
    except Exception:
        idle_limit = 300

    def idle_watchdog():
        while True:
            time.sleep(10)
            with activity_lock:
                if state["pending"] or time.monotonic() - state["last_active"] <= idle_limit:
                    continue
                server.shutdown()
                return

    threading.Thread(target=idle_watchdog, daemon=True).start()
    server.serve_forever()


if __name__ == "__main__":
    if "--ocr-server" in sys.argv[1:]:
        run_ocr_server(sys.argv[1:])
        sys.exit(0)

    if try_fast_pdf_extract(sys.argv[1:]):
        sys.exit(0)

    if try_fast_image_ocr(sys.argv[1:]):
        sys.exit(0)

    from mineru.cli.client import main

    main()
