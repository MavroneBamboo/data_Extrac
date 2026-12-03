# Changelog

## 2.2.31 — 2026-12-03

- Recognize Work Place Literacy and Numeracy (WPLN) as a distinct Course Offered by Prison School value, including its acronym and common printed-name variants.
- Add WPLN to course verification, dashboard and PDF offer counts, and subject-by-course summaries without grouping it under Unclear / other.

## 2.2.30 — 2026-12-03

- Restored the complete 2.2.27 feature baseline: live extraction progress, version and app branding, record search, clickable dashboard review queues, subject totals and duplicate warnings, monitor-aware sizing, and full-page review navigation.
- Restored field-anchored OCR for Institution, Correctional Unit, Student Name, Prison No., and Course Applied, plus the improved subject normalization and reviewer-learning workflow.
- Preserved the newer prison-number and JSON export diagnostics.

## 2.2.27

- Anchor Prison No. crops only to the actual “Prison No.” label, not “Prison School” in the heading, which could shift the crop onto the Correctional Unit row.

## 2.2.26

- Widen Institution, Student Name, and Course Applied crops to retain leading characters near the printed column divider.
- Read Prison No. through two overlapping crops and choose a complete format-valid value only when independent readings do not conflict.
- Normalize OCR spacing and common separator variants in Correctional Unit codes before format validation.

## 2.2.25

- Validate Institution, Correctional Unit, and Student Name independently across their cell crop, OCR word coordinates, and page text so a bad first read does not mask a better candidate.
- Reject partial or malformed Prison No. values, widen its crop to preserve leading characters, and apply constrained O/Q/I-to-digit corrections.
- Keep Course Applied and Course Offered on their own field-specific cell extraction paths.

## 2.2.24

- Widen the Prison No. crop leftward and vertically to preserve the full typed identifier despite small scan shifts.
- Validate Prison No. candidates across the dedicated crop, spatial OCR, and page text; reject partial fragments and prefer a complete formatted value.
- Correct common OCR O/Q/I substitutions only within the nine-digit portion of a structurally valid identifier.

## 2.2.23

- Move right-side identity crops to the actual value-cell boundary to exclude the trailing `t` in the Correctional Unit label.
- Remove label-pair skew shifting after source-page inspection showed the sample pages are level and the estimate displaced the page 45–46 unit crop.
- Keep the Institution row as the shared anchor for Institution and Correctional Unit; preserve independent row anchors for Name, Prison No., and Course Applied.

## 2.2.22

- Align Institution, Correctional Unit, Student Name, Prison No., and Course Applied crops to the fixed printed table cells instead of OCR label-box edges.
- Use the Institution row as the shared first-row anchor for Institution and Correctional Unit, so a missed or wrapped unit label does not blank the unit field.
- Estimate small page skew from paired printed labels and shift each cell crop to its value-column position; ignore implausibly large estimates.
- Use the first line of the wrapped Correctional Unit label for alignment so the crop is not shifted down by the second line.

## 2.2.21

- Add a live search to filter extracted records by Prison No., institution, unit, student name, source file, page, and other extracted fields.
- Normalize search text so punctuation and spaces in identifiers do not prevent a match; show the visible result count and provide a clear action.
- Align each identity crop to the detected field label and accept Institution only as a letter-plus-number code, correcting a final OCR I/L to 1.

## 2.2.20

- Start each printed identity-value crop immediately after that field's detected label, using label-specific horizontal and vertical alignment.
- Accept Institution only as a letter-plus-number site code, correcting a final OCR I/L to 1 and sending other candidates to review.
- Include Institution coverage in privacy-safe extraction logs.

## 2.2.19

- Read Correctional Unit using its own label position, centered across the label when it wraps to two lines.
- Keep Institution and Prison No. anchored to their own labels; do not use the Student Name position to align these fields.

## 2.2.18

- Use alternate printed-label anchors and row-spacing estimates when a scanned page misses the Name or Institution label.
- Do not use fixed page coordinates when a row anchor is missing; leave the field for review instead of copying a neighboring row.
- Reject institution-code-sized OCR fragments as student names.

## 2.2.17

- Anchor identity-field OCR crops to the detected printed labels on each scanned page instead of fixed page coordinates.
- Leave student name or prison number blank for review if it duplicates the institution code, including common I/1 and O/0 OCR substitutions.

## 2.2.16

- Lower and tighten the Institution and Correctional Unit OCR crops to stay within their printed value row.
- Reject Prison School and form-heading text if it appears in any extracted identity field.

## 2.2.15

- Read Institution, Correctional Unit, Student Name, Prison No., and Course Applied from separate printed cells on each form's first page.
- Reject field OCR that includes neighboring printed labels or exceeds reasonable field lengths.

## 2.2.14

- Read Institution and Correctional Unit from their dedicated printed cells on each form's first page.
- Reject identity-field OCR that spills across printed labels or neighboring rows instead of saving it as a valid value.

## 2.2.13

- Widen and raise the Course Offered OCR crop so typed levels at the top of the cell are captured.
- Save reviewer-confirmed course levels as exact-source corrections and reapply them on later extractions without queueing handwriting regression.

## 2.2.12

- Fall back to recognized page text per field when spatial OCR misses a printed label, so typed identity and course fields are not discarded.

## 2.2.11

- Widen the Course Offered OCR crop and correct the common G-to-6 misread within that labeled cell.
- Keep verified records with an unresolved course offer in Needs review, and prevent confirming them as verified.

## 2.2.10

- Expand and reposition the dedicated Course Offered OCR crop so printed G2/G3 levels are not clipped on scanned forms.
- Later confirmed blank subject labels supersede earlier labels for the same source page.

## 2.2.9 — 2026-11-17

- Count every recognized selected subject row, including repeated choices, in the dashboard total.
- Detect repeated canonical subjects per form, flag the affected record for review, highlight duplicate rows, and block verification until the repeat is corrected.
- Add a clickable Duplicate selections (review) row and a visible error notice with the affected-form count.

## 2.2.8 — 2026-11-17

- Fit the main window to the active monitor work area when opened or moved, including monitors with different DPI scaling.
- Add a save-and-review-previous action for form verification.
- Remove the Undo latest label, Promote candidate, Rollback learning, and Clear evidence images controls from the main screen.

## 2.2.7 — 2026-11-17

- Apply high-confidence learned subject mappings to non-empty OCR rows during extraction; confirmed exact-source corrections remain the final override.
- Preserve blank and unreadable rows, keep model-assisted records reviewable, and show which rows received learned suggestions.
- Use a stricter confidence threshold for automatic mapping than for optional reviewer suggestions.

## 2.2.6 — 2026-11-17

- Added Science to the G3 review catalog and classify it as a G3 core subject, matching the classic guide's Science / Business Studies option.

## 2.2.5 — 2026-11-17

- Added an offline character n-gram model trained from explicitly confirmed subject rows. It provides optional subject suggestions in the review window; suggestions never change extracted records or report totals without human confirmation.
- Refreshes the local suggestion model after review regression and when the app starts, using evaluated corrections already in the local learning store.

## 2.2.4 — 2026-11-17

- Added Economics and Business Studies to the G2 review catalog so reviewers can select confirmed G2 choices and have them normalized and counted.

## 2.2.3 — 2026-11-17

- Fixed subject review queues so the Unclear column opens every record included in that dashboard bucket, including records with non-empty but unclassified course values. Subject matching now uses each record's actual offered level, so reviewed Humanities and other subjects can leave the unclassified count when the course level is corrected.

## 2.2.2 — 2026-11-13

- Added Focus area and Full page views in the verification panel. The full-page source image can be scrolled to inspect the rest of the form.

## 2.2.1 — 2026-11-13

- Kept review available for Word forms and added a full-page image fallback when a focused PDF crop cannot be rendered.

## 2.2.0 — 2026-11-13

- Added per-subject totals by G2, G3, A Level, and unclear level, with an overall total row. Confirmed blank rows are excluded and unrecognized candidates remain included for review.
- Made subject and course/decision count cells open a filtered review queue, with the relevant source area and matching entry field highlighted. **Review next document** advances within the selected queue.

## 2.1.0 — 2026-11-13

- Added extraction progress with an overall percentage, current stage, and page/form progress for PDF and Word files.

## 2.0.0 — 2026-11-13

- Added a release version badge to the application header and aligned executable and manifest version metadata.
- Added a plain-language learning progress dashboard with review and check counts, guidance, and retry for checks needing attention.
- Added source PDF recovery during review. When a saved source location is unavailable, users can locate the PDF; the app validates the page preview and updates records that refer to that same file.
- Preserved the **Review next document** flow, which saves a verified form and opens the next form needing review.
