# Acceptance extractor business rules

Design date: 13 November 2026. These are requirements for implementation, not a claim that the current app implements them. Source documents and reviewer corrections outrank OCR guesses. Do not amend operational records during this design work.

## Evidence and scope

Reviewed visually: page 2 of both `F:\G2 and G3\Scan2026-11-06_160546.pdf` and `F:\G2 and G3\G2_G3.pdf`, plus course/subject regions on scan pages 345 and 347. These establish guide differences and A-level exceptions; this review is not a full recount of all applicant pages. Historical totals and earlier reports remain reconciliation inputs, not independent verification.

Inputs: multiple scanned PDFs, single forms, stitched forms and digitally filled DOCX. Processing and review must work offline in the packaged Windows executable without administrator access. Do not send production documents to hosted OCR/VLM services.

## BR01 - Source identity and page coverage

Identify files by content hash, forms by file hash and applicant-page identity, and fields by source region. Retain original filename/page for reviewer navigation. Detect duplicate file imports even after renaming. Every page must be classified as applicant, guide, other or unresolved. Only skip a back page after establishing its guide/template identity; even page number alone is insufficient. Cache recognized guides to avoid expensive repeated OCR, but detect a changed guide. Missing backs and inserted pages must not shift applicant indexing. Distinguish form count from unique student count; names alone are insufficient for deduplication.

## BR02 - Field ownership and offered level

Extract Institution, Correctional Unit, Name, Prison Number, Course Applied and Course Offered from their own labeled cells. Use label anchors and table geometry, not flattened text order. A wrapped name remains within its cell. Preserve raw and corrected text separately. Course Offered by Prison School governs report grouping; never substitute Course Applied when offered is missing. Display G2, G3 and A LEVEL, plus an explicit unresolved bucket. Preserve unexpected levels for review rather than silently dropping records. Consolidate A-level tracks for reporting but retain track metadata when evidenced.

The offered-course catalog also includes **Work Place Literacy and Numeracy (WPLN)**. Normalize the full name and acronym to this distinct value, preserve it through review and correction recall, and report it separately from G2/G3/A LEVEL and unresolved offers. Do not classify WPLN as G2 or G3 based on its subjects.

## BR03 - Versioned subject guides

The two page-2 guides differ; one universal hard-coded catalog is incorrect.

| Guide evidence | Core subjects | Electives/conditions |
|---|---|---|
| Scan PDF p2, G2 / N(A) | English; Mathematics; Science (Physics/Biology); Principles of Accounts | Humanities (SS/Geography) OR Mother Tongue |
| Scan PDF p2, G3 / O | English; Mathematics; Principles of Accounts; Science (Physics/Biology) OR Business Studies | Humanities OR Mother Tongue OR Additional Mathematics |
| G2_G3.pdf p2, G2 | English; Mathematics; Science (Physics/Biology); Principles of Accounts | Choose one: Humanities, Mother Tongue (language required), Additional Mathematics, Computing |
| G2_G3.pdf p2, G3 | English; Mathematics; Principles of Accounts; Business Studies | Choose one: Economics, Humanities, Mother Tongue (language required), Additional Mathematics, Computing (G2) |
| Both guides, A-level private/SUSS track | General Paper AND two H2 subjects from Accounting, Management of Business, Mathematics, Economics | Nil |
| Both guides, A-level local university track | General Paper AND three H2 subjects from the same list; one H1 subject from Economics, Mathematics, Physics | Optional H1 Chinese/Malay/Tamil; H1 and H2 cannot be the same subject |

The local-university H1 connector is AND in scan p2 but AND/OR in G2_G3 p2. Preserve the applicable guide wording and request review of ambiguous combinations; do not assume these versions are equivalent. Identify guide versions within documents, not just by filename. Guide validity is a review signal, not permission to delete a clearly written or reviewer-confirmed choice. Existing confirmed G2 Economics/Business Studies exceptions remain preserved and flagged as catalog exceptions.

## BR04 - Position-assisted handwriting recognition

User-approved principle: almost all G2/G3 forms select English first and Mathematics second. Both inspected guides support this order. Use this as a prior to improve weak handwriting recognition, not as automatic population of required subjects.

1. Establish the offered level, row boundaries and presence of handwriting/typed selection in the row.
2. Generate candidate subjects from visual recognition, raw OCR and bounded aliases.
3. For G2/G3, support English in slot 1 and Mathematics in slot 2 when there is compatible textual or visual evidence. Later slots may use guide-specific expectations, including the different G2/G3 slot 3 and 4 order.
4. Strong evidence of another subject overrides the usual row order. Blank, unreadable, failed extraction and unlocated rows must never become English or Mathematics solely from their position. Unknown levels require review before a level-dependent rule is applied.
5. Retain original output, candidates, rule identifier, rule version, scores and source crop. Label a position-assisted prediction as such. Human-confirmed values take precedence.
6. Calibrate the weight and auto-recognition threshold against reviewer-labeled rows and a held-out evaluation set. Do not invent a percentage uplift or treat an OCR score as a calibrated probability. Measure false positives on blanks, exceptions and reordered subjects before enabling automatic acceptance. Until calibrated, position-assisted matches are review suggestions.

Examples: slot 1 `Eng` -> English using alias plus position; slot 2 `Math` -> Mathematics; slot 1 weak `nalish` -> English candidate supported by handwriting and position; slot 1 clearly `POA` -> Principles of Accounts with unusual-position review; empty slot 1 -> blank/unknown as evidenced, never English. English or Mathematics elsewhere stays that subject in its actual slot.

A LEVEL does not use the English/Math first-two rule. Scan p345 shows General Paper, H2 Principles of Accounting, H2 Management of Business, H2 Mathematics, H1 Economics. Page 347 shows General Paper, H2 Principles of Accounting, H2 Management of Business, H1 Economics, H2 Mathematics, Chinese. The Chinese row does not explicitly state H1, so any H1 classification must retain guide-derived provenance or reviewer confirmation. These observed rows contradict applying the earlier blanket English/Math assertion to every accepted form.

## BR05 - Subject identity and shorthand

Canonicalize spelling and aliases while retaining verbatim evidence. Initial supported aliases: Eng/English; Math/Maths/Mathematics; Sci/Science; POA/Principles of Accounts; Add Math/A Maths/Additional Mathematics; Humanities/Hum; Computing/Comp; Business Studies/BS; Economics/Econs; General Paper/GP; Chinese/Mandarin/CL; Malay/ML; Tamil/TL. Ambiguous short strings such as A, C, MT, or single letters require supporting evidence; MT alone does not identify a language. User corrections of these strings apply to their particular source rows, not globally.

Keep Mother Tongue languages separate in subject-pax reporting. Keep H1 and H2 qualifiers and A-level Accounting distinct from G2/G3 Principles of Accounts; allow spelling and qualifier-position variants such as `Accounting H2`. Preserve Computing (G2) taken by a G3 student as subject qualification metadata while grouping the student under offered G3. Science (Physics/Biology) is one combined subject, not two selections. Unrecognized candidates appear in review, never as a subject named `Needs review: ...`.

## BR06 - Six explicit subject slots

Retain six fixed slots with raw text, canonical identity, crop coordinates, extraction score, provenance and review state. Distinguish recognized, confirmed, confirmed blank, unreadable, extraction failed and not processed. Empty OCR is not proof of blank paper. Do not discard low-score rows or compress gaps/renumber choices. Crossed-out alternatives need review when the final selection is uncertain. Preserve source repetitions but flag duplicates; count one person once for the same subject in subject-pax tables.

## BR07 - Accept/reject decisions

Use evidence around the accept/reject declaration: retained/crossed-out words, circles, ticks and context. Support black and blue ink and scan variations. A signature or date alone does not prove acceptance. Neither filled subject choices nor missing OCR determines a confirmed decision. Preserve Confirmed Accept, Confirmed Reject, Unclear and explicit inferred outcomes separately. Truly blank subject choices may suggest rejection per user experience, but the claimed 99% is not a measured model accuracy. If included in a report, label this `Rejected - inferred (Subjects left blank)` and do not silently merge it into confirmed rejections.

Existing user decision confirmations apply to the large scan only: rejects p37,107,109,171,265; accepts p39,43,113,153,183. Bind corrections to source identity, not page number alone across multiple PDFs. Existing candidate corrections and the confirmed blank slot 6 on pages 11 and 181 must survive reprocessing.

## BR08 - Review and confidence

Separate field coverage, OCR scores, rule-assisted predictions and human verification. Coverage is not accuracy. Require review for unresolved offered level/decision, unreadable or unprocessed rows, catalog conflicts, uncertain language/H1/H2 identity, potential duplicates and uncalibrated assisted matches. A high average must not hide one failed critical field. The current 80% row threshold is a tunable operational setting, not proof of correctness; calibrate against actual error rates. Keep Ready to verify separate from Verified. Reviewer confirmation must identify what was checked and preserve a timestamp and before/after audit history. Confirm blank slots explicitly rather than assuming every unfilled UI row is blank.

## BR09 - Counting and reporting contract

Use one aggregation snapshot for dashboard, CSV and PDF. Record scope (all forms or accepted; verified or provisional), duplicate resolution, rule/catalog versions and generation time. Offers count irrespective of acceptance, while accepted subject demand uses the selected accepted population. Never silently exclude a record because its level is unresolved: show the unresolved bucket and completeness warning. Reconcile each offered-level total with its disjoint decision buckets, including any explicitly reported inference category.

Subject pax = distinct included student/form identities selecting that canonical subject; distinguish forms from unique students until identity reconciliation is complete. Sum of subject pax = student-subject selections, not student headcount. Preserve subject qualification and language detail. Unresolved subject rows are reported as unresolved counts, not guessed subjects. A form must not select the same canonical subject in multiple slots: flag every repeated selection as an error, keep the source rows visible, include each selected slot in the raw selection total, and require review before marking the form verified. Do not silently deduplicate the total. Include a summed column/total when requested. Do not include a share-percentage column in the management PDF. Final reports require resolution of the fields used in their totals; provisional reports state unresolved/excluded counts. No automatic filler subjects to reach a target.

## BR10 - Expected volume is dynamic and diagnostic

Current user expectation is 4-6 subjects per included student: expected range 4N to 6N, with optional estimated midpoint 5N. N is the selected population after identity reconciliation, not just records where OCR succeeded. Make the expectation configurable and show actual average. 775 is historical context (155 x 5), never a fixed requirement. A result within range may still be wrong, and a result outside it may be valid.

Apply evidence-based exceptions: the printed A-level private/SUSS track permits three subjects (General Paper plus two H2). Use track-specific expectations when known and flag unknown-track cases rather than forcing four subjects. G2/G3 guides expect five; the operational 4-6 band accommodates reviewable variation and is not a license to ignore missing core rows. Calculate mixed-population expectations by summing applicable per-student bounds. Acceptance and subject completeness are independent.

## BR11 - Durable corrections, performance and privacy

Separate observations from confirmed values; stage re-extraction and present conflicts without overwriting corrections. Save atomically with recovery copies. Reuse source hashes, validated guide recognition and completed row results; cancellation must preserve completed work and stop workers. Collect diagnostic timing, versions, error codes and coverage without student names, prison IDs, source text or document images by default. Detailed evidence export requires deliberate user selection. Keep production data/reference sets out of Git. Follow MAINTENANCE.md: retain the latest verified publication and remove obsolete build outputs only after replacement validation.

## Implementation order and acceptance examples

1. Protect corrections, stable identities and atomic persistence before production reprocessing.
2. Version guide catalogs; introduce fixed row states and evidence-backed decisions/fields.
3. Build labeled row fixtures covering both guide versions, G2/G3 first-two patterns, blanks, POA in slot 1, reordered subjects, unknown levels, A-level p345/p347 equivalents and black-ink decisions. Use synthetic/redacted repository fixtures and local production reference data.
4. Implement position-assisted candidate ranking and measure missed choices, false auto-matches, blank false positives, per-level accuracy and review workload on held-out data. Agree release gates before enabling auto-recognition.
5. Provide six-slot evidence review, then shared reporting and duplicate reconciliation; validate offline executable and export parity.

Before release: resolve guide-version policy and the AND versus AND/OR A-level condition with the business owner; calibrate recognition thresholds; reconcile student identities and the full reference tally. These are explicit open validation tasks, not reasons to discard existing selections. No new final count is asserted by this design document.

## BR12 - Correction-driven learning and regression

A confirmed user correction must save immediately, preserve provenance and queue background regression. Exact-source correction recall and actual recognition on unseen documents are separate capabilities and must be measured separately. Only confirmed evidence is eligible for learning; inferred decisions and model suggestions are excluded. Generalized handwriting/decision changes remain candidates until they pass a versioned regression suite and held-out evaluation, including blank-row and false-decision safeguards. Keep an active model/rule version and rollback version; never overwrite confirmed records through learning. All training and evaluation remain offline, with production crops outside Git and standard logs. See implementation-plan Phase 4A for triggers, metrics, promotion gates and recovery tests.
