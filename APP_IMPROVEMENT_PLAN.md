# Acceptance Form Extractor: issues, fixes, and implementation plan

Updated: 13 November 2026
Project: `C:\Users\Prisuser\Projects\data_extractor`

## Current verified facts

- The source set has 205 forms: 174 in `F:\G2 and G3\Scan2026-11-06_160546.pdf` and 31 in `F:\G2 and G3\G2_G3.pdf`.
- The user visually verified that all 157 accepted forms have English in choice 1 and Mathematics in choice 2.
- The subject total of 708 in the latest management report is wrong/incomplete. It mixed manually verified English/Mathematics with OCR-derived counts for other subjects. The report has already been submitted; the next output must use a corrected, consistently scoped recount.
- Offer totals were reconciled separately as G2 134, G3 69, A LEVEL 2. The app still leaves 16 offer levels unclassified.
- The user corrected 323 OCR subject candidates. Two marks at source pages 11 and 181 were confirmed as blank rows.
- Local extracted records are at `%LOCALAPPDATA%\AcceptanceFormExtractor\records.json`; backups are recorded in `HANDOVER.md`.

## Issue list and recommended fixes

### P0 â€” OCR silently drops low-confidence subject rows

`Services/SubjectOcrWorker.cs` accepts a subject row only when recognizer confidence is at least 0.35. Rows below that threshold disappear from `SubjectChoices`, making â€œunreadableâ€ indistinguishable from â€œblank.â€ Only average and minimum confidence survive; there is no durable per-row confidence or status.

**Fix:** Store all six row results, including empty/low-confidence results. Give every row a state such as `Recognized`, `Needs review`, `Confirmed blank`, or `Manually corrected`. Keep raw OCR text, normalized text, confidence, page, and row number.

### P0 â€” The review screen can shift subject row numbers

`ReviewWindow.xaml.cs` uses one multiline text box and numbers only non-empty lines on save. If a blank row occurs between two choices, later choices are renumbered and lose their original row positions. One overall confirmation checkbox can mark the record verified without recording which rows were checked.

**Fix:** Display six fixed subject rows side-by-side with the source crop. Preserve each row's number. Let the reviewer enter a subject, confirm it is blank, or mark it unreadable. Record confirmation per row and do not let a blank row renumber the following rows.

### P0 â€” Subject grid detection needs measurable coverage

`tools/subject_ocr/worker.py` searches a fixed vertical band and selects seven horizontal rules using fixed gap limits. It emits a grid-found flag, but the app does not keep cell-level evidence or make missed grid/cell detection visible as a blocking review issue.

**Fix:** Keep the six detected cell crops and row boundaries for diagnostics. Add a template-specific geometry profile for the AY2027 form, validate exactly six row cells, and route failed/ambiguous segmentation to review. Skip reference guides only after validating page types or an explicitly selected two-page layout. Page parity alone is insufficient.

### P0 â€” Reports can present partial OCR as final subject counts

`Services/ReportPdfExporter.cs` excludes all subjects from records whose offered level is unclear. The dashboard does the same. The table does not show an unclassified-level subject column. The submitted management PDF also mixed verified English/Mathematics counts with OCR counts for other subjects; its total of 708 is not valid.

**Fix:** Generate reports from one structured subject-choice dataset and state the scope (all forms or accepted forms) in the title. Include an `Unclear level` column and blank/unreadable counts. Add a total row and assert that row totals equal the sum of the included choices. Mark the report as not ready while unresolved subject rows remain, or clearly identify the count as provisional.

### P1 â€” Known AY2027 accepted-form pattern is not represented

The user has visually confirmed that every accepted form in this source set has English as choice 1 and Mathematics as choice 2. The app does not validate this pattern and previously reported only OCR-detected values.

**Fix:** Add a versioned validation rule for this specific form/batch: accepted forms must have verified English at row 1 and Mathematics at row 2. Use the rule to flag omissions or conflicts for review; retain provenance that these counts were visually confirmed. Do not silently apply this rule to unrelated form versions or future batches.

### P1 â€” Subject catalog rejects user-confirmed G2 selections

The user supplied G2 Economics and G2 Business Studies corrections, but `SubjectNormalizer.Normalize(value, level)` rejects those subjects for G2. They can then be omitted from summaries even though the reviewer identified them.

**Fix:** Make subject availability a versioned catalog by academic year/form version and level. Allow reviewer-confirmed exceptions with an audit marker; do not silently discard an entered subject because it is outside the default catalog.

### P1 â€” Source verification is too slow for 205 forms

The current review dialog shows the whole form page and requires one overall confirmation. It does not jump to the selected subject row or show the OCR crop and confidence for that row.

**Fix:** Add a cropped six-row review panel, keyboard navigation, â€œconfirm visible rowsâ€ workflow, and a review queue ordered by missing rows/low confidence. Provide batch navigation while retaining per-row confirmation.

### P0 â€” Working repository has no usable Git baseline

At last inspection, the local `main` had no commits and `origin/main` was gone; all project files were untracked. Source changes made in this checkout would not be safely based on a known remote revision.

**Fix:** Before implementation, preserve this directory and local records, then restore a valid remote or create a clean tracked working branch from the correct repository. Do not clean or overwrite the only copy of the project or the records.

### P0 - Reprocessing can erase verified corrections

The current import flow replaces existing records and discards manual edits. Backups do not automatically carry those corrections into new extraction results.

**Fix:** Identify documents by content hash and retain stable form/page/row identifiers. Store original OCR observations separately from reviewer corrections, including provenance and timestamps. Stage new results, preserve confirmed values, and present conflicts for review. Save merged results atomically; cancellation or failure must leave existing data intact.

### P0 - Automatic page skipping can discard applicant forms

Automatic mode skips even pages and infers two-page forms from an even page count. Single-page form batches, missing reverse pages, or inserted covers can cause lost or mispaired records.

**Fix:** Require an explicit layout selection or validate page types before pairing and skipping guides. Record the disposition of every source page and flag ambiguous pages. Never silently skip an applicant page.

### P0 - Acceptance decisions need independent evidence

The worker detects blue ink in fixed accept/reject regions. Black pen, ticks, crossed-out words, and shifted scans may fail this heuristic. The exporter can infer rejection from missing subject text even when OCR failed.

**Fix:** Retain the decision crop, observations, confidence, and reviewer confirmation. Keep explicit, inferred, and human-confirmed decisions distinct. Missing OCR does not prove a blank source box; blank subjects alone must not establish a confirmed rejection. Review ambiguous marks independently of subject recognition.

### P1 - Counting rules need an explicit contract

The plan must define report population, duplicates, repeated subjects, and the meaning of the total. Separate dashboard and export implementations can disagree.

**Fix:** Use one aggregation service and saved report configuration. Define all-form versus accepted-form scope and verified-only versus provisional inclusion. Detect duplicate files by content and flag potential duplicate forms for review; never merge students by name alone. Preserve repeated source rows, but count each subject once per included form in the subject-pax table. Label raw row counts separately. The sum of subject-pax rows is student-subject selections, not unique students. Include unclear levels and expose excluded/unresolved counts. All outputs must use the same snapshot and filters.

### P1 - A verified reference dataset and measurable release checks are missing

Expected subject volume must be calculated for each report population: expected average subjects per student multiplied by the number of included students. The current expectation is 4-6 subjects per student, so the expected range is 4N to 6N; five subjects is only a midpoint estimate when appropriate. The earlier 775 figure came from 155 x 5 and is historical context, never a fixed threshold. A deviation flags a review; it does not prove that the extracted count is wrong or authorize adding subjects.

**Fix:** Build a reviewer-approved tally linked to document hash, page, row, subject/blank state, course, and decision. Include poor scans, handwriting, digital forms, missing pages, and confirmed blanks. Measure missed/incorrect subjects, blank-versus-unreadable errors, course and decision accuracy, review workload, and runtime. Set release thresholds before tuning and retain a separate evaluation sample. Keep production reference data local and out of Git; use synthetic or redacted repository fixtures.

## Implementation plan

### Phase 1 - Protect corrections and establish the baseline

- Preserve the source, PDFs, records, and corrections; establish a tracked Git baseline and confirm runtime versions.
- Introduce stable source identities and separate OCR observations from confirmed values.
- Implement staged reprocessing, conflict review, atomic saves, and recovery copies.
- Verify migration, reprocessing, cancellation, and failure preserve existing corrections before reprocessing production data.

### Phase 2 - Establish reference data and counting rules

- Build a source-linked, reviewer-approved tally for all 205 forms. Preserve the user's English/Mathematics confirmations as batch-specific evidence.
- Define population scope, duplicate handling, repeated-subject rules, and total meanings before comparing counts.
- Resolve subjects and offered levels against source pages; record unresolved values explicitly.
- Calculate the expected range from the selected population N and the configurable current expectation of 4-6 subjects per student: 4N to 6N. If a midpoint is displayed, label 5N as an estimate. Keep the population consistent with the subject table (for example, accepted students only); do not use the number with successful OCR as the denominator. Show actual count, expected range, and actual average per student; flag deviations for source review without padding choices.
- Set accuracy and runtime thresholds from a representative labeled sample before tuning; retain a separate evaluation sample.

### Phase 3 - Preserve rows and fix page/extraction coverage

- Introduce six fixed subject slots retaining raw/normalized text, confidence, extraction state, review state, source coordinates, and provenance.
- Migrate legacy strings without losing text or slot numbers. Missing legacy slots remain unknown until confirmed blank.
- Validate page types and pairing before skipping guides; account for every source page.
- Validate grid boundaries and retain low-confidence results and failures for every row.
- Improve decision extraction with evidence and explicit uncertainty; preserve inferred versus confirmed outcomes.
- Version the subject catalog and retain reviewer-confirmed exceptions.

### Phase 4 - Improve review and reconcile results

- Present six fixed source crops and editable choices with separate confirmed, blank, unreadable, and conflict states.
- Preserve blank gaps and row numbers. Prioritize missing rows, unclear decisions, and course-level conflicts.
- Apply the English/Mathematics expectation as a batch-specific validation with reviewer provenance, not a default for future batches.
- Reprocess safely and compare all six choices against the reference, including apparently empty forms.
- Reconcile actual subject, decision, and course counts. Investigate each discrepancy without forcing an aggregate total.

### Phase 4A - Learn from verified corrections and run regression

Implement after durable correction storage and evidence review, before releasing adaptive recognition. Learning means a controlled, versioned improvement process; saving a correction does not by itself retrain the OCR model.

**1. Capture learning evidence on user confirmation**

- Each confirmed subject or accept/reject correction creates an append-only local example: source hash, page/slot/region, cropped evidence, raw OCR, original prediction and scores, corrected label, offered level, guide version, reviewer/time, and recognition/rule versions.
- Subject labels distinguish canonical subject, confirmed blank and unreadable. Decision labels distinguish Accept, Reject and Unclear and record the relevant marked declaration region. Inferred rejection, unconfirmed suggestions and the model's own predictions cannot become training labels.
- Save the correction immediately and atomically for that record. Permit undo/revision; supersede earlier labels and invalidate dependent learning candidates. Conflicting corrections require resolution before learning.

**2. Separate immediate correction recall from generalization**

- Re-import of the identical source region reuses its confirmed correction. This is exact-source recall, not evidence of improved handwriting accuracy on new documents.
- Initially learn candidate aliases and contextual ranking patterns from confirmed examples, constrained by subject, offered level, guide, row and visual/text evidence. Do not turn a single ambiguous string such as A or MT into a global alias.
- Retain cropped handwriting and decision marks for a later offline model-training experiment. True handwriting/decision model improvement requires suitable labeled images, training tooling, sufficient diverse examples and validation; text replacement alone cannot teach visual recognition.
- For accept/reject, learn only from declaration marks and relevant layout. Test circles, strike-throughs, ticks, black/blue ink and ambiguous/double marks. Subject absence must not become the decisive feature for confirmed rejection.

**3. Trigger regression after user input without blocking review**

- Every confirmed correction queues an asynchronous targeted check for its field/row and related cases. Debounce and batch rapid edits; show pending/running/passed/failed status and persist the queue across restart.
- Evaluate the active recognizer against the new label to record its error before correction overrides. Check exact-source recall separately. Do not count replaying the saved answer as OCR success.
- Build candidate rule/ranking versions from eligible corrections; run the entire regression suite before promotion. Expensive model training runs as an explicit offline batch on supported hardware, not on every keystroke. Insufficient evidence leaves the current recognizer active and the correction saved.
- Corrections to a record may refresh current report totals immediately. Candidate learning must not silently reclassify other saved records; reprocessing produces reviewable differences and preserves human-confirmed values.

**4. Prevent learning leakage and harmful regressions**

- Separate development examples, a locked regression set and a held-out evaluation set. The current deterministic partition assigns 60%/20%/20% by stable student identity when available, otherwise source document/page. Candidate aliases and thresholds are fit only on development examples; promotion must preserve locked results and improve held-out results. The app cannot reliably identify writers or link rescans with unreadable identity, so those are explicit limitations rather than guarantees. Do not tune on held-out examples; replace evaluation cohorts with fresh labeled holdouts as development continues.
- Include English/Math in usual and unusual positions, other subjects in those positions, blanks, low-quality scans, guide variants, A-level H1/H2 choices and mother-tongue languages. Include clear Accept/Reject, unclear marks and truly blank decision regions.
- Measure subject exact-match precision/recall, false subjects on blank rows, missed filled rows, language/qualification errors and review rate. For decisions, publish an Accept/Reject/Unclear confusion matrix, both false-accept and false-reject rates, and abstention coverage. Report per-class counts, baseline deltas and runtime; aggregate accuracy alone is insufficient.
- Release gates must be recorded before tuning: all deterministic safety/correction-preservation tests pass, no newly introduced false acceptance/rejection or blank-row hallucination in the fixed safety cases, measurable improvement on the targeted errors, and no unacceptable per-class degradation on held-out data. Set numerical statistical tolerances/minimum sample sizes from the reference dataset before auto-promotion is enabled. Until those gates exist, candidates require review and remain inactive.

**5. Version, promote and roll back**

- Store a learning manifest with dataset/label versions, rule/model hashes, metrics, known limitations and promotion history. Reject failed candidates and retain their diagnostic result. Activate only a validated candidate atomically; retain the last known-good version for rollback.
- An app update or user rollback must not erase the learning examples or confirmed corrections. A model rollback changes future suggestions, not previously confirmed business data. Add tests for interrupted learning, cancellation, label revision, restart and rollback.
- Keep production crops and labels in local application data outside Git, ordinary diagnostic logs and distribution ZIPs. Use minimal subject/declaration crops, excluding identity/signature regions where possible. Do not export training data by default. Apply retention and cleanup without deleting audit-required corrections or the rollback version.

**Deliverables and completion checks**

- Durable correction/example store; background regression queue; separate active/candidate recognizer versions; evaluation report; versioned promotion and rollback; user-visible learning status.
- Demonstrate: a corrected handwritten subject and a corrected decision are saved, trigger checks, survive restart/re-import, and cannot overwrite another record's manual correction. Show genuine recognition metrics without lookup overrides.
- Demonstrate: a candidate that invents English on a blank row or reverses a known decision fails promotion. A passing candidate improves unseen labeled examples before it is released. If no improvement is proven, report that honestly and retain the active recognizer.

### Phase 4A implementation status - 13 November 2026

Implemented in the desktop app:

- Subject review rows are editable dropdowns populated from the page-2 catalog for the selected G2, G3 or A Level course. Free text remains available for unlisted/unclear entries. Changing the offered level refreshes choices while preserving row text and review states.
- The review window keeps six numbered subject slots with separate selected, confirmed blank, unreadable and unreviewed states. Confirmed blank slots persist as explicit `[BLANK]` markers so trailing empty slots survive serialization.
- Confirmed corrections are appended to the local `%LOCALAPPDATA%\\AcceptanceFormExtractor\\learning` ledger. Examples include a SHA-256 source-document identity, page/slot, observed and corrected values, original row/decision scores, source crop coordinates, offered level, guide/model/rule version fields, reviewer and timestamp. Crops and labels stay outside the repository and diagnostic logs.
- Corrections queue targeted offline OCR regression in the background. Rapid form confirmations debounce for 700 ms and coalesce into one queued pass. The queue is durable, recovers ledger entries after an interrupted queue write, reports pending/evaluated/failed counts, and lets the user retry failures. Regression work does not hold the correction-store lock while OCR runs.
- Re-importing the same PDF content, including after a rename, reapplies only confirmed page/field corrections. Recalled values remain reviewable and are not counted as a new OCR success.
- Candidate aliases and decision thresholds remain inactive until explicit promotion. Evaluation reports correction dataset hashes, locked and held-out subject results, missed-filled-row counts, Accept/Reject/Unclear confusion counts, false-decision counts, and confirmed-blank false-subject counts. Promotion is blocked by stale candidates, incomplete/failed regression, lack of held-out improvement, any increase in missed filled rows, any locked-set regression, or fewer than five confirmed blanks in either evaluation partition / any increase in blank-row false subjects. Promotion stores rollback rules; rollback is available in the UI.
- **Clear evidence images** removes retained OCR image crops after explicit confirmation while preserving correction labels, queue, manifest, active rules and rollback rules. There is no age-based automatic expiry; a retention period has not been defined. Crops stay local and are never included in package output or ordinary diagnostic logs.

Local validation on 13 November: Debug and Release builds completed with 0 warnings and 0 errors; all 15 Phase 4A xUnit tests and all 6 Python OCR decision/grid tests passed; and the Python worker syntax check passed using the repository virtual environment. A fresh offline publish is at `artifacts/phase4a-publish-20261113`. Its packaged worker found a six-row synthetic grid and returned six subject evidence crops plus a decision crop. Synthetic text recognition is not treated as an accuracy measure. Tests cover correction recovery through a new store instance, cancellation during OCR with pending work preserved, and evidence cleanup preserving correction and rollback data. Earlier isolated learning-pipeline verification queued and evaluated a corrected subject, confirmed blank, and Accept decision; saved evidence; and recalled corrections from a byte-identical renamed source. No production records were touched.

- The app detects supported page-2 guide variants from distinctive typed catalog markers and stores `unresolved` if the markers are insufficient. Synthetic detector tests pass, but real guide scans still need validation.
- Promoted subject aliases appear as explicit suggestions in the review dialog. Applying them changes only review fields; it does not silently change dashboard/PDF totals. The reviewer must compare each suggestion with the source and confirm it.
- **Undo latest label** withdraws the newest learning label using an append-only `Undone` audit entry, cancels pending work, invalidates candidates and prevents exact-source recall from restoring that label. It preserves the verified business record. Later corrections supersede prior labels; queue recovery cancels stale work.
- A conflicting revision pauses label storage and shows the prior and proposed values. The reviewer must explicitly approve replacing the earlier label; re-confirming an unchanged value does not create duplicate examples.
- Every candidate runs a deterministic safety matrix covering usual/unusual subject positions, other subjects in those positions, blank/unreadable rows, guide/level/slot isolation, G2/G3 and A-level H1/H2 options, mother tongues, low-confidence review routing, and clear/blank/ambiguous/borderline decisions. A threshold change that classifies the borderline case as Accept/Reject blocks promotion.
- Six Python worker tests cover blue circles, ticks, strike-through abstention, black-ink abstention, blank/double marks, six-row grid detection and a blurred low-quality grid. Correction-ledger updates now use atomic replacement while preserving prior labels as an append-only history; queue recovery handles an interruption between ledger and queue writes.
- The local manifest records label-ledger and correction-dataset versions/hashes, rule hashes, bundled recognition model version/hash when available, guide versions, metrics, limitations and promotion/rollback events. Missing model files produce an explicit `unavailable` hash.
- Synthetic regression coverage checks guide detection, queue recovery/reimport, undo, held-out subject improvement, rollback, blank-row hallucination rejection, and rejection of a false-Accept regression even when the subject domain improves.

Phase 4A is **implemented but not release-validated**. It provides controlled rule learning, not visual model retraining. No diverse, representative human-labeled dataset has passed the promotion gates, and no unseen-document accuracy improvement has been demonstrated. Guide detection still needs validation against actual guide scans. The current split groups by student/document only where reliable identity is available; writer-level and rescan-level isolation cannot be guaranteed without identifiers. A fixed deterministic holdout is not a substitute for fresh independent evaluation cohorts. Black-ink decision marks intentionally remain unclear pending validated recognition. Evidence crops can be cleared manually; automatic expiry awaits an agreed retention period. Keep candidates inactive until these evaluation gaps are resolved.

### Phase 5 - Unify reporting and release checks

- Build one aggregation service for dashboard, CSV, and PDF using the same snapshot, population, and filters.
- Include unclear levels, unresolved/excluded counts, and summed student-subject selections; distinguish this from unique students and raw choice rows.
- Replace temporary manually patched PDF generation with the app's report pipeline.
- Provide final versus provisional export states based on review completeness.
- Add regression checks for low-confidence retention, blank gaps, missing/inserted pages, duplicate imports, repeated subjects, correction preservation, ambiguous decisions, and report arithmetic/parity.
- Evaluate the complete offline workflow against the reference tally and check the packaged app before release. Apply MAINTENANCE.md cleanup only after the replacement package is verified.

### Completion criteria

- Every source page has a recorded disposition; applicant pages cannot disappear through parity-based skipping.
- All forms retain six explicit row states, distinguishing confirmed blank, unreadable, missing extraction, and recognized subjects.
- Migration and reprocessing preserve reviewer corrections, including on failure or cancellation.
- Decisions and offered levels retain evidence and provenance; inference cannot silently become a confirmed outcome.
- Current-batch English/Mathematics confirmations are preserved without imposing them on unrelated batches.
- Counts match the approved source tally for the selected population. Expected volume is recalculated using configurable subjects-per-student assumptions (currently 4-6) and the included student count. No fixed 775 threshold exists. Deviations prompt review, and an aggregate within range does not establish row-level accuracy.
- Duplicate and repeated-subject rules are explicit. Dashboard, CSV, and PDF totals agree for the same snapshot and scope.
- Final export requires resolved review states for its included data; provisional exports identify uncertainty.
- Accuracy/runtime results meet the predefined evaluation thresholds and the packaged app completes the offline workflow.

## Source-derived business rules - 13 November 2026

See BUSINESS_RULES.md for the extraction and reporting contract. Visual inspection found different page-2 guides in the two PDFs, so catalog rules must be versioned. G2/G3 English slot 1 and Mathematics slot 2 may support compatible weak handwriting predictions; position alone cannot populate blank or unreadable slots. Calibrate assisted matches before auto-recognition. A-level scan pages 345/347 start with General Paper and H2 Accounting, not English/Math: preserve their H1/H2 subject identities. The general 4-6 expectation needs a documented three-subject A-level private/SUSS-track exception. No operational records or submitted PDFs were changed in this design review.
