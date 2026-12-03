# AY2027 GCE Acceptance Form Extractor

Standalone Windows desktop application for the AY2027 GCE acceptance form. PDF and DOCX processing is local. Scanned PDF subject rows use PaddleOCR PP-OCRv5 English handwriting recognition with OpenCV row isolation; the model and Python runtime are bundled for offline use. Digitally completed Word forms and PDFs with text layers are read directly.

The dashboard shows student totals, G2/G3/A LEVEL counts, course demand and subject counts. Records are editable for review and can be exported to CSV. **Download PDF report** saves a two-page aggregate report with form totals, offer and decision breakdowns, and subject counts by level. Blank-subject unclear decisions appear as inferred rejections in a separate count and do not change the extracted record. The PDF contains aggregate counts only, not names or prison numbers. The app keeps its working record store in `%LOCALAPPDATA%\AcceptanceFormExtractor\records.json`.

Use **Clear data** to remove the app's locally saved records after synthetic testing; it does not delete source documents and asks for confirmation.

## Batch extraction and user verification

Use **Add files** to select multiple PDF/DOCX documents in one run, or **Add folder** to scan a folder and its subfolders. A PDF may contain one form or many forms stitched together; each extracted record keeps its source filename and page range. Each form is two pages: page 1 is OCR'd for student fields and handwritten choices, while repeated even-numbered guide pages are skipped. The typed page 2 catalog is built into the app for Core/Elective classification.

After extraction, choose a row and select **Review selected**, or use **Review next** to work through pending forms. The review window displays the source PDF page beside the extracted **Course offered by Prison School**, **Subject choices**, and **Accept / Reject** decision. Correct the values, compare them with the form, and check the confirmation box before marking the record verified. If no subject choices were extracted, the app reminds the reviewer that this can be a clue to rejection, but asks them to check the actual decision mark; it does not infer a rejection automatically.

The dashboard reports G2, G3 and consolidated A LEVEL offers, accept/reject/unclear totals by offered level, and subject selections by level and type (Core or Elective). Page 2's typed subject guide is the allowed-subject catalog used to normalize page 1 handwriting. Subject totals exclude records without a classified G2, G3 or A LEVEL offer; unresolved subjects and level-less entries remain visible as review counts. Extracted dashboard totals include pending forms and show a pending-verification count, so users can see results immediately. A form is marked **Needs review** if a core field is missing, its subject choices are blank or unrecognized, or any recognized handwriting row scores below 80%. Other complete forms are marked **Ready to verify**. This status is a review-routing aid, not an approval; a person must still compare the form and explicitly verify it. The current OCR score is not a calibrated probability, and course-level/decision field confidence is not available, so those fields are checked for missing or unclear values. Calibrate thresholds against manually labeled forms before using them to reduce review effort. CSV export includes **verified forms only**. Each verified form can remain explicitly marked Unclear when its decision or level cannot be read confidently.

## Correction learning and regression

Each verified subject/decision label is stored locally in `%LOCALAPPDATA%\AcceptanceFormExtractor\learning` with source identity, evidence coordinates, raw observation, reviewer label and recognition provenance. The app debounces rapid confirmations for 700 ms, then queues fresh offline OCR checks in a background batch; re-importing identical source content can recall confirmed labels. This exact-source recall is separate from recognition performance on new forms.

In the verification dialog, each subject row is an editable dropdown populated from the typed page-2 subject catalog for the selected G2, G3 or A Level offer. If an entry is absent from the list, reviewers can type it in.

Use **Learning status** to inspect queue and candidate metrics. Candidate fitting uses development examples only. A stable hash assigns 60% to development, 20% to locked regression and 20% to held-out evaluation, grouped by student when available or otherwise by source document/page. Candidate aliases remain inactive until their promotion checks pass. The active subject mapper can apply only high-confidence matches to non-empty OCR rows during extraction; blanks and unreadable rows are never filled. Model-assisted rows are labeled in the verification dialog and remain subject to review. This may improve extracted subject counts, but it is not a guarantee that every batch will be more accurate. Candidate decision thresholds affect future OCR only. **Undo latest label** withdraws the newest label from learning and exact-source recall while preserving the verified record. **Rollback learning** restores the prior rules. **Clear evidence images** deletes only stored OCR crops after confirmation; the correction ledger and rule snapshots remain. There is no automatic age-based expiry until a retention period is defined. These rule candidates do not retrain the visual handwriting model.

If a verified correction changes a previously confirmed label, the app shows the old and proposed values and requires explicit approval before superseding the earlier learning label. Re-confirming an unchanged value does not add duplicate examples. Run the local suites with `dotnet test .\tests\Phase4A.Tests\Phase4A.Tests.csproj -c Debug` and `.\.ocr-venv\Scripts\python.exe -m unittest discover -s tests -p test_decision_detector.py -v`.

## Diagnostic logs

Use **Download diagnostic log** to save a log for troubleshooting. Logs include page and form counts, extraction method and error types. They intentionally omit names, prison numbers, answer text and source paths. The extracted student data remains in the local record store and is never uploaded.

## Build an offline package

Prepare a user-local Python 3.13 x64 environment and the OCR model once while connected:

```powershell
python -m venv .ocr-venv
.\.ocr-venv\Scripts\python.exe -m pip install -r .\tools\subject_ocr\requirements-win-x64.txt
.\.ocr-venv\Scripts\python.exe -c "from paddleocr import TextRecognition; TextRecognition(model_name='en_PP-OCRv5_mobile_rec', device='cpu')"
```

Publish and bundle the runtime and model beside the executable:

```powershell
dotnet publish .\AcceptanceFormExtractor.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish\win-x64-catalog-review
.\tools\subject_ocr\package.ps1 -PublishDirectory .\publish\win-x64-catalog-review
```

The executable is `publish\win-x64-catalog-review\AcceptanceFormExtractor.exe`. Keep the full `subject-ocr` folder beside it when copying the package to the air-gapped computer. The full package is approximately 1 GB. Runtime inference uses CPU, requires no administrator installation and makes no network requests.

## Synthetic OCR samples

`sample-pdfs\individual` contains 10 two-page, image-only PDFs with synthetic test identities. `sample-pdfs\stitched\Stitched_10_Forms.pdf` contains 10 synthetic forms across 20 pages. The image-only PDFs exercise the offline OCR path and automatic form grouping. Test the `individual` folder and stitched PDF separately to avoid counting the same synthetic forms twice. No real student data is included.

The source used to regenerate these samples is in `tools\SampleGenerator`.

## Current extraction behavior

- Accepts completed `.pdf` and `.docx` files, singly or by folder.
- Scanned PDF pages use Windows OCR for general printed fields and the bundled PP-OCRv5 recognizer for handwritten subject rows. OpenCV locates the six table rows from their horizontal rules before recognition.
- Auto grouping starts a new form where the AY2027 acceptance heading is detected. Select a fixed page count if a scan's page layout needs it.
- Extracts institution, correctional unit, student name, prison number, course applied/offered, subject-choice text, requests/appeals, acceptance decision, applicant/witness dates and witness name where text is legible.
- Marks all rows for manual review. The diagnostic log reports field-completeness counts without exposing any values. Review each record before using the exported data.

Handwriting recognition is a candidate, not a verified result. The sortable Subject OCR column shows the recognizer score for non-empty rows; correct uncertain entries in the verification window before using totals or exporting. The model is English-focused, so other scripts and unusually faint or distorted handwriting may need manual entry.
