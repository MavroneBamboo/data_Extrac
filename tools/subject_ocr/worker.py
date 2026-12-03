"""Offline subject-line recognition worker for Acceptance Form Extractor."""

from __future__ import annotations

import itertools
import base64
import json
import os
import sys
from pathlib import Path

# This must be set before importing PaddleX/PaddleOCR: their startup check
# otherwise attempts to contact model hosts, including when all model files are local.
os.environ["DISABLE_MODEL_SOURCE_CHECK"] = "True"
os.environ["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"

import cv2
import numpy as np


def find_subject_rows(image: np.ndarray) -> list[tuple[int, int]]:
    """Locate the six subject cells from the long horizontal table rules."""
    height, width = image.shape[:2]
    # pdfium's to_numpy() returns BGR channel order.
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    # Horizontal rules are strong across the right-hand subject grid. Vertical
    # gradients across this band keep handwriting and the left labels from
    # dominating the line score.
    x0, x1 = int(width * 0.30), int(width * 0.95)
    vertical_delta = np.abs(gray.astype(np.int16)[2:, x0:x1] - gray.astype(np.int16)[:-2, x0:x1])
    row_scores = (vertical_delta > 25).sum(axis=1).astype(np.float32)
    row_scores = np.convolve(row_scores, np.ones(5, dtype=np.float32) / 5, mode="same")

    scan_start, scan_end = int(height * 0.24), int(height * 0.48)
    minimum_strength = (x1 - x0) * 0.15
    candidate_rows = np.flatnonzero(row_scores > minimum_strength)
    groups: list[list[int]] = []
    for y in candidate_rows:
        y = int(y)
        if y < scan_start or y > scan_end:
            continue
        if not groups or y > groups[-1][-1] + 3:
            groups.append([y])
        else:
            groups[-1].append(y)

    candidates = [
        (int(round(sum(group) / len(group))), float(max(row_scores[group[0] : group[-1] + 1])))
        for group in groups
    ]
    # The form has six subject cells, so there must be seven horizontal rules.
    # If scanning artifacts add candidates, choose the seven-rule sequence with
    # the most consistent row spacing and strongest lines.
    valid_sets: list[tuple[float, tuple[int, ...]]] = []
    for sequence in itertools.combinations(candidates, 7):
        ys = tuple(item[0] for item in sequence)
        gaps = np.diff(ys)
        if np.any(gaps < height * 0.018) or np.any(gaps > height * 0.032):
            continue
        spacing_cv = float(np.std(gaps) / max(np.mean(gaps), 1))
        strength = sum(item[1] for item in sequence) / (7 * (x1 - x0))
        valid_sets.append((spacing_cv - min(strength, 1.0) * 0.1, ys))
    if not valid_sets:
        return []

    borders = min(valid_sets, key=lambda item: item[0])[1]
    pad = max(4, int(height * 0.004))
    left, right = int(width * 0.205), int(width * 0.94)
    cells = []
    for top, bottom in zip(borders, borders[1:]):
        y0, y1 = top + pad, bottom - pad
        if y1 <= y0:
            return []
        cells.append((left, y0, right, y1))
    return cells


def isolate_subject_text(row_crop: np.ndarray) -> np.ndarray | None:
    """Remove the printed row number and blank cell area before recognition.

    The recognizer accepts single text lines. Passing the whole table row makes
    its fixed-width input focus on the printed slot number and truncate the
    handwritten subject farther to the right.
    """
    height, width = row_crop.shape[:2]
    gray = cv2.cvtColor(row_crop, cv2.COLOR_BGR2GRAY)
    ink = gray < 200

    # Slot numbers sit in the left column and the rightmost edge is the cell
    # border. Ignore both when finding the written subject's bounds.
    left = int(width * 0.075)
    right = int(width * 0.96)
    ink[:, :left] = False
    ink[:, right:] = False
    ys, xs = np.where(ink)
    if len(xs) < 8:
        return None

    x0 = max(left, int(xs.min()) - 5)
    x1 = min(right, int(xs.max()) + 6)
    y0 = max(0, int(ys.min()) - 3)
    y1 = min(height, int(ys.max()) + 4)
    if x1 - x0 < 8 or y1 - y0 < 5:
        return None
    return row_crop[y0:y1, x0:x1].copy()


def detect_acceptance_decision(image: np.ndarray, minimum_delta: float = 0.006) -> tuple[str, float, float]:
    """Detect a blue pen circle around the printed accept/reject choice."""
    height, width = image.shape[:2]
    bgr = image[:, :, :3]
    hsv = cv2.cvtColor(bgr, cv2.COLOR_BGR2HSV)
    blue_ink = cv2.inRange(hsv, np.array([85, 45, 25]), np.array([145, 255, 255]))

    scores = []
    strike_through = False
    for x_start, x_end in ((0.06, 0.18), (0.18, 0.30)):
        crop = blue_ink[int(height * 0.635) : int(height * 0.69), int(width * x_start) : int(width * x_end)]
        scores.append(float(np.count_nonzero(crop)) / max(crop.size, 1))
        # A long, nearly continuous horizontal line is more consistent with
        # crossing out an option than circling/selecting it. Abstain instead
        # of converting that mark into an Accept/Reject decision.
        horizontal_kernel = cv2.getStructuringElement(cv2.MORPH_RECT, (max(12, int(crop.shape[1] * 0.45)), 1))
        horizontal_strokes = cv2.morphologyEx(crop, cv2.MORPH_OPEN, horizontal_kernel)
        if np.count_nonzero(horizontal_strokes) >= crop.shape[1] * 0.45:
            strike_through = True

    accept_score, reject_score = scores
    if strike_through:
        return "", accept_score, reject_score
    high_score = max(scores)
    low_score = min(scores)
    if high_score < 0.008 or high_score - low_score < minimum_delta or high_score < low_score * 1.75:
        return "", accept_score, reject_score
    return ("Accept" if accept_score > reject_score else "Reject"), accept_score, reject_score


def main() -> int:
    request = json.loads(sys.stdin.readline())
    pdf_path = str(Path(request["pdfPath"]).resolve())
    page_numbers = [int(value) for value in request["pageNumbers"]]
    model_dir = str(Path(request["modelDir"]).resolve())

    # Prevent attempts to contact model hosts. The caller supplies the complete
    # local model directory so inference remains entirely on this device.
    import pypdfium2 as pdfium
    from paddleocr import TextRecognition

    model = TextRecognition(
        model_name="en_PP-OCRv5_mobile_rec",
        model_dir=model_dir,
        device="cpu",
        cpu_threads=max(1, min(os.cpu_count() or 4, 4)),
    )
    document = pdfium.PdfDocument(pdf_path)
    failed_pages = 0
    for page_number in page_numbers:
        rows = []
        error_type = ""
        grid_found = False
        try:
            page = document[page_number - 1]
            image = page.render(scale=3).to_numpy()
            cells = find_subject_rows(image)
            grid_found = bool(cells)
            decision, accept_score, reject_score = detect_acceptance_decision(image, float(request.get("decisionDeltaThreshold", 0.006)))
            evidence_rows = set(request.get("evidenceRows", {}).get(str(page_number), []))
            decision_box = [int(image.shape[1] * 0.04), int(image.shape[0] * 0.60),
                            int(image.shape[1] * 0.34), int(image.shape[0] * 0.72)]
            decision_crop = image[decision_box[1]:decision_box[3], decision_box[0]:decision_box[2]]
            decision_png = ""
            if page_number in [int(value) for value in request.get("evidenceRows", {}).keys()]:
                ok, encoded = cv2.imencode(".png", decision_crop)
                if ok:
                    decision_png = base64.b64encode(encoded).decode("ascii")
            if cells:
                for row_number, (x0, y0, x1, y1) in enumerate(cells, start=1):
                    try:
                        crop = image[y0:y1, x0:x1]
                        evidence_png = ""
                        if row_number in evidence_rows:
                            ok, encoded = cv2.imencode(".png", crop)
                            if ok:
                                evidence_png = base64.b64encode(encoded).decode("ascii")
                        text_crop = isolate_subject_text(crop)
                        if text_crop is None:
                            rows.append(
                                {
                                    "row": row_number,
                                    "text": "",
                                    "confidence": 0.0,
                                    "evidencePng": evidence_png,
                                    "evidenceBox": [int(x0), int(y0), int(x1), int(y1)],
                                }
                            )
                            continue
                        prediction = model.predict(input=text_crop)[0].json["res"]
                        rows.append(
                            {
                                "row": row_number,
                                "text": str(prediction.get("rec_text", "")).strip(),
                                "confidence": float(prediction.get("rec_score", 0.0)),
                                "evidencePng": evidence_png,
                                "evidenceBox": [int(x0), int(y0), int(x1), int(y1)],
                            }
                        )
                    except Exception as error:
                        failed_pages += 1
                        error_type = type(error).__name__
                        break
        except Exception as error:
            failed_pages += 1
            error_type = type(error).__name__

        # Stream one result per page. If a native OCR error stops the process,
        # the caller can still keep all pages already completed.
        print(
            json.dumps(
                {"pageNumber": page_number, "rows": rows, "errorType": error_type, "gridFound": grid_found,
                 "acceptanceDecision": decision, "acceptScore": accept_score, "rejectScore": reject_score,
                 "decisionEvidencePng": decision_png, "decisionEvidenceBox": decision_box},
                ensure_ascii=True,
            ),
            flush=True,
        )

    document.close()
    print(json.dumps({"complete": True, "failedPages": failed_pages}), flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
