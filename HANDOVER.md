# Data Extractor Handover — Friday follow-up

Date saved: 11 November 2026
Project: `C:\Users\Prisuser\Projects\data_extractor`

## Priority

Recount and correct subject totals from the original PDFs before using the report for submission. The current PDF's **708 total subject selections is wrong/incomplete**. Clarified on 13 November: expected volume is dynamic, based on **4-6 subjects per included student**. For N students the expected range is 4N-6N; 5N is only a midpoint estimate. The earlier 775 was 155 x 5 for that context, never a fixed requirement. Do not present 708 as a verified total.

## Confirmed by user

- The source set is 205 forms across:
  - `F:\G2 and G3\Scan2026-11-06_160546.pdf` (174 forms)
  - `F:\G2 and G3\G2_G3.pdf` (31 forms)
- The user visually checked the first two subject-choice rows across the accepted forms and confirmed that **all 157 accepted forms have English as choice 1 and Mathematics as choice 2**. The report must show 157 for each of these among accepted forms.
- The two OCR marks on pages 11 and 181 were confirmed by the user as genuinely blank subject rows; they were removed from saved subject text.
- Confirmed decisions: pages 37, 107, 109, 171, 265 = Reject; pages 39, 43, 113, 153, 183 = Accept.
- Offer totals remain manually reconciled as G2 134, G3 69, A LEVEL 2 (205 total).

## Why the current report is not final

The saved extraction had 614 subject entries, and the prior table summed to 708 after inserting the visually confirmed English/Mathematics counts. The user disputed this total; it requires source-level reconciliation. A dynamic expected-volume check is supporting evidence, not proof of correctness. The remaining subject rows (choices 3–6) have not been comprehensively verified against all source forms, and 16 offered-level classifications remain unclear in the extractor. The previous table mixed manual English/Mathematics counts with OCR-derived counts for other subjects. The **708 figure is not an acceptable final total** and the current PDF should not be submitted as final.

Current PDF path: `C:\Users\Prisuser\Downloads\Acceptance-Forms-Management-Report-2026-11-11.pdf`

## Friday work

1. Recount all subject choices on the original 205 forms, especially rows 3–6, using page-level visual verification plus OCR assistance. Do not trust blank/missing OCR fields as blank source fields without checking the scan.
2. Reconcile the full subject-entry total to the source forms and compare against the current expected range of 4-6 subjects multiplied by the included student count. Never force the result to 775 or any expected value. Count accepted and rejected forms consistently; state the report's scope.
3. Confirm English and Mathematics totals (157 each among accepted forms) and derive level splits only where the offered level is verified. Keep unclear offered levels separate.
4. Regenerate the submission PDF with a correctly summed final row and verify the total matches the detailed rows and source-page tally.
5. Do not claim subject totals are final until the full recount is complete.

## Local state and backups

- App records: `%LOCALAPPDATA%\AcceptanceFormExtractor\records.json`
- Backups made before edits:
  - `records.json.before-subject-corrections-20261111.bak`
  - `records.json.before-blank-subject-cleanup-20261111.bak`
  - `records.json.before-decision-confirmations-20261111.bak`
- The local records contain the user's 323 subject-candidate corrections, the two confirmed blank rows removed, and the confirmed decision updates. Review these records alongside the source PDFs; do not assume their remaining OCR subject rows are complete.
- Project repository currently has no commits on local `main` (`origin/main` is gone) and its files are untracked in this checkout. `HANDOVER.md` is being added for continuity; don't assume earlier work is committed or pushed.

## 13 November 2026 - Business rules design

Read BUSINESS_RULES.md before implementation. It records the user-approved G2/G3 position-assisted handwriting rule, different source guide catalogs, A-level exceptions, evidence/review requirements and counting contract. Visual evidence: both PDF page-2 guides plus large-scan subject crops p345/p347. This was not a full recount. Position-assisted recognition is a suggestion until calibrated; no invented percentage boost, no blank-row filling. Preserve corrections and use guide versions. Operational data and reports were not changed.

## 13 November 2026 - User correction learning requested

Added APP_IMPROVEMENT_PLAN.md Phase 4A and BUSINESS_RULES.md BR12. User wants regression after verification input so handwriting and accept/reject recognition improve. At the time this note was written, the work was planned; see the implementation and completion updates below. The design distinguishes exact-source correction recall from generalization/model training, excludes inferred outcomes, and protects confirmed business data.

## 13 November 2026 - Correction-learning implementation

Implemented Phase 4A in the app source. The review dialog uses editable, offered-level-filtered page-2 subject catalog dropdowns and records six slot states, including explicit blank/unreadable; corrections and provenance are stored in a local append-only ledger with source-content hash, OCR scores, evidence crop coordinates, model/guide/rule metadata, reviewer and time. A persistent queue runs targeted OCR regression in the background, debounces rapid confirmations for 700 ms, recovers missing queue entries after interruption, supports retry, and does not hold the correction lock during OCR. Identical PDF content reuses only confirmed page/field corrections after re-import, including under a new filename; recalled values remain reviewable.

Candidates carry a correction-dataset hash and evaluation report. A stable hash assigns 60% to development, 20% to locked regression and 20% to held-out evaluation; fitting uses development only. Examples group by student identity when available, otherwise by source document/page. The report includes subject metrics, an Accept/Reject/Unclear confusion matrix, false-decision counts, confirmed-blank false-subject counts and regression completeness. Promotion requires held-out improvement, locked-set preservation, confirmed-blank safety and complete regression. Promoted subject aliases are shown only as optional suggestions in review; candidate decision thresholds apply to future OCR. Promotion records rollback rules, with promote/rollback controls in the UI.

Validation at that implementation point: Debug build 0 warnings/errors; Python worker syntax passed. Temporary isolated synthetic integration verified three queued/evaluated labels (subject correction, confirmed blank, Accept), three saved evidence crops, exact-source recall from a byte-identical renamed PDF, and promotion rejection when held-out blank evidence was insufficient. The follow-up below adds guide detection and promotion gates. No production records were touched and no package was published. Repository files in this checkout remain untracked; nothing has been committed or pushed.

## 13 November 2026 - Phase 4A completion update

The implementation now includes an explicit **Undo latest label** action. Undo appends an `Undone` audit entry, cancels queued regression for that label, invalidates stale candidates, and stops exact-source recall from applying it. It does not roll back the verified business record. Revision and queue-recovery paths also cancel stale pending work.

Promoted subject aliases are presented as optional suggestions in the review window. They do not rewrite stored rows or silently change report totals; a reviewer must apply, compare and confirm them. Candidate evaluation and the learning manifest include label/dataset versions and hashes, rule hashes, recognition model version/hash when available, guide versions, metrics, known limitations, and promotion/rollback history. Supported page-2 guide variants are detected by distinctive markers; actual guide scans still need validation.

Validation update, 13 November: all 15 Phase 4A xUnit tests and 6 Python OCR decision/grid tests pass; Debug and Release builds complete with 0 warnings and 0 errors; Python worker syntax passes via `.ocr-venv`. The offline publish is at `artifacts/phase4a-publish-20261113`; its packaged worker found a synthetic six-row grid and returned six subject evidence crops plus a decision crop. Synthetic text recognition is not treated as an accuracy measure. Tests cover blank-row hallucination, false-Accept blocking, promotion/rollback, conflict resolution, queue recovery, new-store restart recall, cancellation during OCR, evidence cleanup, renamed-source recall, undo, circles/ticks, strike-through abstention, black-ink abstention, ambiguous marks, grid detection and blur. No production data was touched. Still not release-validated: no representative real labeled set has passed the gates and no unseen-document accuracy improvement has been demonstrated. Black-ink decision marks remain unclear; writer-level grouping and fresh independent holdouts require reliable identifiers and representative data. Evidence cleanup is user-triggered; no automatic expiry is configured pending an agreed retention period. All repository files remain untracked in this checkout; nothing was committed or pushed.

## 3 December 2026 — restore cumulative 2.2.27 behavior

The first C: rebuild came from an incomplete source snapshot. Restored the E: project source at 2.2.27 as the feature baseline, retained the prison-number and JSON export diagnostics, restored the offline OCR publish target, and advanced the release version to 2.2.30. Restored behaviors include progress percentage and stage, version/logo, search, clickable dashboard review queues, subject totals and duplicate warnings, monitor-aware sizing, previous/next review navigation with a scrollable full-page source, printed-cell identity OCR, expanded subject normalization and learned suggestions, and the plain-language learning status window. The Undo, Promote, Rollback and Clear Evidence controls remain absent as previously requested. See CHANGELOG.md for the release history.

## 3 December 2026 — WPLN offered course

Added Work Place Literacy and Numeracy (WPLN) as a distinct Course Offered by Prison School value in v2.2.31. It is recognized from its acronym or printed name, selectable during verification, eligible for verified status, and counted separately in the course dashboard, subject-by-course table, and PDF report. Unknown offers remain in Unclear / other.
