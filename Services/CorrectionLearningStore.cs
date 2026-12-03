using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using AcceptanceFormExtractor.Models;

namespace AcceptanceFormExtractor.Services;

/// <summary>Local, append-only reviewer labels and durable work queue for correction regression.</summary>
public sealed class CorrectionLearningStore
{
    private readonly string _root;
    private readonly string _ledgerPath;
    private readonly string _queuePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _regressionGate = new(1, 1);
    private readonly Dictionary<string, (long Length, DateTime LastWriteUtc, string Sha256)> _sourceHashCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public CorrectionLearningStore(string? learningDirectory = null)
    {
        _root = learningDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcceptanceFormExtractor", "learning");
        _ledgerPath = Path.Combine(_root, "corrections.jsonl");
        _queuePath = Path.Combine(_root, "regression-queue.json");
    }

    /// <summary>Builds a local, reviewer-only subject suggestion model from explicitly confirmed labels.</summary>
    public async Task<SubjectMappingModel?> BuildReviewerSuggestionModelAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var examples = await ReadLedgerAsync(cancellationToken);
            var queue = await ReadQueueAsync(cancellationToken);
            var workById = queue.ToDictionary(work => work.ExampleId);
            var superseded = examples.Where(example => example.SupersedesExampleId.HasValue)
                .Select(example => example.SupersedesExampleId!.Value).ToHashSet();
            var trainingRows = new List<SubjectMappingTrainingExample>();
            var sourceRows = new List<string>();
            foreach (var example in examples.Where(example =>
                         !superseded.Contains(example.Id) && example.Label == "ConfirmedSubject" &&
                         example.Kind == "subject" && !string.IsNullOrWhiteSpace(example.CorrectedValue)))
            {
                if (!workById.TryGetValue(example.Id, out var work) || work.Status != "Evaluated" || work.Result is null)
                    continue;
                var match = Regex.Match(work.Result, @"Fresh OCR: (?<value>.*?); expected:", RegexOptions.CultureInvariant);
                if (!match.Success || match.Groups["value"].Value == "<empty>") continue;
                var observed = match.Groups["value"].Value.Trim();
                if (observed.Length < 2) continue;
                var label = SubjectNormalizer.Normalize(example.CorrectedValue, example.OfferedLevel);
                if (label is null) continue;
                var guide = string.IsNullOrWhiteSpace(example.GuideVersion) ? "unresolved" : example.GuideVersion;
                trainingRows.Add(new SubjectMappingTrainingExample(observed, example.OfferedLevel,
                    example.Slot, guide, label));
                sourceRows.Add($"{example.Id:N}|{observed}|{example.OfferedLevel}|{example.Slot}|{guide}|{label}");
            }

            var datasetHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join("\n", sourceRows.Order(StringComparer.Ordinal)))));
            var model = SubjectMappingModel.Train(trainingRows, datasetHash);
            if (model is null) return null;

            Directory.CreateDirectory(_root);
            await AtomicWriteAsync(Path.Combine(_root, "subject-mapping-active.json"), model.ToJson(), cancellationToken);
            return model;
        }
        finally { _gate.Release(); }
    }

    public async Task<int> RecordReviewAsync(StudentRecord record, string beforeSubjects, string beforeDecision,
        string[] afterSlots, string[] afterSlotStates, string afterDecision, bool resolveConflicts = false,
        CancellationToken cancellationToken = default, string beforeCourse = "", string afterCourse = "")
    {
        var changes = new List<CorrectionExample>();
        var sourcePath = Path.GetFullPath(record.SourcePath);
        var sourceDocumentHash = File.Exists(sourcePath)
            ? await Task.Run(() => GetSourceDocumentHash(sourcePath), cancellationToken)
            : "";
        var before = ParseSlots(beforeSubjects);
        for (var slot = 0; slot < 6; slot++)
        {
            var oldValue = slot < before.Length ? before[slot] : "";
            var newValue = afterSlots[slot];
            var state = afterSlotStates[slot];
            if (state == "Unreviewed") continue;
            if (state == "Selected" && string.IsNullOrWhiteSpace(newValue)) continue;
            if (state == "Confirmed blank" && string.IsNullOrWhiteSpace(oldValue) && string.IsNullOrWhiteSpace(newValue))
                changes.Add(Create(record, sourceDocumentHash, "subject", slot + 1, "", "", "ConfirmedBlank"));
            else if (state == "Unreadable" && newValue == "[UNREADABLE]")
                changes.Add(Create(record, sourceDocumentHash, "subject", slot + 1, oldValue, "[UNREADABLE]", "ConfirmedUnreadable"));
            else if (state == "Selected")
                changes.Add(Create(record, sourceDocumentHash, "subject", slot + 1, oldValue, newValue, "ConfirmedSubject"));
            else if (state == "Confirmed blank" && !string.IsNullOrWhiteSpace(oldValue))
                changes.Add(Create(record, sourceDocumentHash, "subject", slot + 1, oldValue, "", "ConfirmedBlank"));
        }
        if (afterDecision is "Accept" or "Reject" or "Unclear")
            changes.Add(Create(record, sourceDocumentHash, "decision", 0, beforeDecision, afterDecision, "ConfirmedDecision"));
        if ((afterCourse is "G1" or "G2" or "G3" or "A LEVEL") &&
            !string.Equals(beforeCourse, afterCourse, StringComparison.OrdinalIgnoreCase))
            changes.Add(Create(record, sourceDocumentHash, "course", 0, beforeCourse, afterCourse, "ConfirmedCourse"));

        if (changes.Count == 0) return 0;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_root);
            var existing = await ReadQueueAsync(cancellationToken);
            var priorExamples = await ReadLedgerAsync(cancellationToken);
            RecoverMissingQueueEntries(priorExamples, existing);
            var supersededIds = priorExamples.Where(example => example.SupersedesExampleId.HasValue)
                .Select(example => example.SupersedesExampleId!.Value).ToHashSet();
            var activeByRegion = priorExamples.Where(example => !supersededIds.Contains(example.Id) && example.Label != "Undone")
                .GroupBy(example => example.SourceRegionHash, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            var conflicts = changes.Select(change =>
                (Change: change, Prior: activeByRegion.GetValueOrDefault(change.SourceRegionHash)))
                .Where(pair => pair.Prior is not null &&
                    (!string.Equals(pair.Prior.Label, pair.Change.Label, StringComparison.Ordinal) ||
                     !string.Equals(pair.Prior.CorrectedValue, pair.Change.CorrectedValue, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (conflicts.Length > 0 && !resolveConflicts)
                throw new CorrectionConflictException(conflicts.Select(pair => new CorrectionLabelConflict(
                    pair.Change.Kind, pair.Change.Slot, pair.Prior!.CorrectedValue, pair.Change.CorrectedValue, pair.Change.Page)).ToArray());
            changes.RemoveAll(change => activeByRegion.TryGetValue(change.SourceRegionHash, out var prior) &&
                string.Equals(prior.Label, change.Label, StringComparison.Ordinal) &&
                string.Equals(prior.CorrectedValue, change.CorrectedValue, StringComparison.OrdinalIgnoreCase));
            if (changes.Count == 0)
            {
                await AtomicWriteAsync(_queuePath, JsonSerializer.Serialize(existing, JsonOptions), cancellationToken);
                return 0;
            }
            var appended = new List<CorrectionExample>(changes.Count);
            var regressionChanges = changes.Where(change => change.Kind is "subject" or "decision").ToArray();
            foreach (var item in changes)
            {
                var prior = activeByRegion.GetValueOrDefault(item.SourceRegionHash);
                var revision = item with { SupersedesExampleId = prior?.Id };
                appended.Add(revision);
                if (revision.Kind is "subject" or "decision")
                    existing.Add(new RegressionWork(revision.Id, DateTimeOffset.UtcNow, "Pending", null));
                priorExamples.Add(revision);
            }
            await AtomicAppendExamplesAsync(appended, cancellationToken);
            RecoverMissingQueueEntries(priorExamples, existing);
            await AtomicWriteAsync(_queuePath, JsonSerializer.Serialize(existing, JsonOptions), cancellationToken);
            if (regressionChanges.Length > 0)
                await AtomicWriteAsync(Path.Combine(_root, "candidate-invalidated.json"),
                    JsonSerializer.Serialize(new { InvalidatedAt = DateTimeOffset.UtcNow, Reason = "New confirmed correction" }), cancellationToken);
            return regressionChanges.Length;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Reapplies only reviewer-confirmed labels when this exact source page is imported again.</summary>
    public async Task<int> ApplyExactSourceCorrectionsAsync(StudentRecord record, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var fullPath = Path.GetFullPath(record.SourcePath);
            var documentHash = await Task.Run(() => GetSourceDocumentHash(fullPath), cancellationToken);
            var examples = await ReadLedgerAsync(cancellationToken);
            var latest = examples.Where(example =>
                    ((example.SourceDocumentSha256.Length > 0 && example.SourceDocumentSha256 == documentHash) ||
                     (example.SourceDocumentSha256.Length == 0 && string.Equals(Path.GetFullPath(example.SourcePath), fullPath, StringComparison.OrdinalIgnoreCase))) &&
                    example.Page == record.FirstPage)
                .GroupBy(example => (example.Kind, example.Slot))
                .Select(group => group.Last())
                .Where(example => example.Label != "Undone")
                .ToArray();
            var subjectRows = ParseSlots(record.SubjectChoices);
            var applied = 0;
            var correctedSlots = new HashSet<int>();
            foreach (var example in latest)
            {
                if (example.Kind == "subject" && example.Slot is >= 1 and <= 6)
                {
                    subjectRows[example.Slot - 1] = example.Label == "ConfirmedBlank" ? "[BLANK]" : example.CorrectedValue;
                    correctedSlots.Add(example.Slot);
                    applied++;
                }
                else if (example.Kind == "decision")
                {
                    record.AcceptanceDecision = example.CorrectedValue;
                    applied++;
                }
                else if (example.Kind == "course" && (example.CorrectedValue is "G1" or "G2" or "G3" or "A LEVEL"))
                {
                    record.CourseOffered = example.CorrectedValue;
                    applied++;
                }
            }
            if (applied > 0)
            {
                record.LearnedSubjectSlots = (record.LearnedSubjectSlots ?? []).Except(correctedSlots).ToArray();
                record.SubjectChoices = string.Join("; ", subjectRows.Select((value, index) => (value, index))
                    .Where(item => item.value.Length > 0 || latest.Any(example => example.Kind == "subject" && example.Slot == item.index + 1))
                    .Select(item => $"{item.index + 1}: {item.value}"));
                // Re-imported OCR remains reviewable; exact recall fills only confirmed fields.
                record.ReviewStatus = ReviewStatusEvaluator.Evaluate(record);
            }
            return applied;
        }
        finally { _gate.Release(); }
    }

    public async Task<int> RetryFailedAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var queue = await ReadQueueAsync(cancellationToken);
            var retry = queue.Select(work => work.Status == "Failed"
                ? work with { Status = "Pending", Result = null }
                : work).ToList();
            var count = queue.Count(work => work.Status == "Failed");
            if (count > 0)
                await AtomicWriteAsync(_queuePath, JsonSerializer.Serialize(retry, JsonOptions), cancellationToken);
            return count;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Deletes retained OCR image crops only; labels and recognition rules are audit data.</summary>
    public async Task<int> DeleteEvidenceImagesAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var evidenceDirectory = Path.Combine(_root, "evidence");
            if (!Directory.Exists(evidenceDirectory)) return 0;
            var files = Directory.EnumerateFiles(evidenceDirectory, "*.png", SearchOption.TopDirectoryOnly).ToArray();
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Delete(file);
            }
            return files.Length;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Withdraws the newest active label from learning while preserving the audit trail and verified record.</summary>
    public async Task<CorrectionExample?> UndoLatestLearningLabelAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_root);
            var ledger = await ReadLedgerAsync(cancellationToken);
            var superseded = ledger.Where(item => item.SupersedesExampleId.HasValue)
                .Select(item => item.SupersedesExampleId!.Value).ToHashSet();
            var target = ledger.LastOrDefault(item => !superseded.Contains(item.Id) && item.Label != "Undone" &&
                item.Label is "ConfirmedSubject" or "ConfirmedBlank" or "ConfirmedUnreadable" or "ConfirmedDecision");
            if (target is null) return null;

            var tombstone = target with
            {
                Id = Guid.NewGuid(),
                Label = "Undone",
                CorrectedValue = "",
                ConfirmedAt = DateTimeOffset.UtcNow,
                SupersedesExampleId = target.Id
            };
            await AtomicAppendExamplesAsync([tombstone], cancellationToken);
            var queue = await ReadQueueAsync(cancellationToken);
            queue = queue.Select(item => item.ExampleId == target.Id && item.Status == "Pending"
                ? item with { Status = "Cancelled", Result = "Correction label was undone before evaluation." }
                : item).ToList();
            await AtomicWriteAsync(_queuePath, JsonSerializer.Serialize(queue, JsonOptions), cancellationToken);
            await AtomicWriteAsync(Path.Combine(_root, "candidate-invalidated.json"),
                JsonSerializer.Serialize(new { InvalidatedAt = DateTimeOffset.UtcNow, Reason = "A confirmed correction label was undone" }), cancellationToken);
            await new CandidateRuleEvaluator(_root).RecordLabelUndoAsync(target, tombstone, cancellationToken);
            return target;
        }
        finally { _gate.Release(); }
    }

    public async Task<CorrectionExample?> GetLatestActiveLearningLabelAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var ledger = await ReadLedgerAsync(cancellationToken);
            var superseded = ledger.Where(item => item.SupersedesExampleId.HasValue)
                .Select(item => item.SupersedesExampleId!.Value).ToHashSet();
            return ledger.LastOrDefault(item => !superseded.Contains(item.Id) && item.Label != "Undone" &&
                item.Label is "ConfirmedSubject" or "ConfirmedBlank" or "ConfirmedUnreadable" or "ConfirmedDecision");
        }
        finally { _gate.Release(); }
    }

    public async Task<int> GetActiveLearningLabelCountAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var ledger = await ReadLedgerAsync(cancellationToken);
            var superseded = ledger.Where(item => item.SupersedesExampleId.HasValue)
                .Select(item => item.SupersedesExampleId!.Value).ToHashSet();
            return ledger.Count(item => !superseded.Contains(item.Id) &&
                item.Label is "ConfirmedSubject" or "ConfirmedBlank" or "ConfirmedUnreadable" or "ConfirmedDecision");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Re-runs the bundled offline recognizer against corrected subject rows.</summary>
    public async Task<RegressionRun> RunPendingAsync(ISubjectOcrRecognizer recognizer, CancellationToken cancellationToken = default)
    {
        await _regressionGate.WaitAsync(cancellationToken);
        try
        {
            var regressionTimer = Stopwatch.StartNew();
            List<RegressionWork> queue;
            List<CorrectionExample> ledger;
            List<RegressionWork> updated;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                queue = await ReadQueueAsync(cancellationToken);
                ledger = await ReadLedgerAsync(cancellationToken);
                RecoverMissingQueueEntries(ledger, queue);
                await AtomicWriteAsync(_queuePath, JsonSerializer.Serialize(queue, JsonOptions), cancellationToken);
            }
            finally { _gate.Release(); }

            var byId = ledger.ToDictionary(item => item.Id);
            var results = new Dictionary<Guid, RegressionWork>();
            var pageCache = new Dictionary<string, SubjectPageResult>(StringComparer.OrdinalIgnoreCase);
            var evidenceRequests = queue.Where(work => work.Status == "Pending" && byId.ContainsKey(work.ExampleId))
                .Select(work => byId[work.ExampleId]).GroupBy(example => $"{Path.GetFullPath(example.SourcePath)}|{example.Page}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Where(example => example.Slot > 0).Select(example => example.Slot).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
            // Bulk-imported reviewer labels can cover hundreds of pages. Recognize each
            // source document in batches so the offline model is loaded once per batch,
            // rather than starting a Python/model process separately for every page.
            foreach (var sourceGroup in queue.Where(work => work.Status == "Pending" && byId.ContainsKey(work.ExampleId))
                         .Select(work => byId[work.ExampleId])
                         .GroupBy(example => Path.GetFullPath(example.SourcePath), StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pages = sourceGroup.Select(example => example.Page).Where(page => page > 0).Distinct().Order().ToArray();
                if (pages.Length == 0) continue;
                var pageEvidence = pages.ToDictionary(page => page,
                    page => evidenceRequests.GetValueOrDefault($"{sourceGroup.Key}|{page}", []));
                var recognizedPages = await recognizer.RecognizeAsync(sourceGroup.Key, pages, cancellationToken, pageEvidence);
                foreach (var (pageNumber, pageResult) in recognizedPages)
                    pageCache[$"{sourceGroup.Key}|{pageNumber}"] = pageResult;
            }
            var completed = 0;
            foreach (var work in queue.Where(work => work.Status == "Pending"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!byId.TryGetValue(work.ExampleId, out var example))
                    results[work.ExampleId] = work with { Status = "Failed", Result = "Correction example is missing." };
                else if (example.Label is "ConfirmedBlank" && !string.IsNullOrEmpty(example.CorrectedValue))
                    results[work.ExampleId] = work with { Status = "Failed", Result = "Blank label contains a value." };
                else if (example.Label == "ConfirmedUnreadable" && example.CorrectedValue != "[UNREADABLE]")
                    results[work.ExampleId] = work with { Status = "Failed", Result = "Unreadable label is malformed." };
                else if (example.Kind == "decision" && example.CorrectedValue is not ("Accept" or "Reject" or "Unclear"))
                    results[work.ExampleId] = work with { Status = "Failed", Result = "Decision label is not one of Accept, Reject, or Unclear." };
                else if (!File.Exists(example.SourcePath) || example.Page < 1)
                    results[work.ExampleId] = work with { Status = "Failed", Result = "Source file or page is unavailable for OCR rerun." };
                else
                {
                    var cacheKey = $"{Path.GetFullPath(example.SourcePath)}|{example.Page}";
                    if (!pageCache.TryGetValue(cacheKey, out var page))
                    {
                        var pages = await recognizer.RecognizeAsync(example.SourcePath, [example.Page], cancellationToken,
                            new Dictionary<int, int[]> { [example.Page] = evidenceRequests.GetValueOrDefault(cacheKey, []) });
                        if (pages.TryGetValue(example.Page, out page)) pageCache[cacheKey] = page;
                    }
                    if (page is null)
                        results[work.ExampleId] = work with { Status = "Failed", Result = "Fresh OCR produced no source-page result." };
                    else
                    {
                        await SaveEvidenceAsync(example, page, cancellationToken);
                        if (example.Kind == "decision")
                        {
                            var decisionMatch = string.Equals(page.Decision, example.CorrectedValue, StringComparison.OrdinalIgnoreCase);
                            results[work.ExampleId] = work with { Status = "Evaluated", Result = $"Fresh decision output: {(string.IsNullOrWhiteSpace(page.Decision) ? "Unclear" : page.Decision)}; expected: {example.CorrectedValue}; match: {decisionMatch}; acceptScore={page.AcceptScore:F6}; rejectScore={page.RejectScore:F6}." };
                            completed++;
                            continue;
                        }
                        var prediction = page.Choices.Select(ParseRow).FirstOrDefault(row => row.Row == example.Slot).Text ?? "";
                        var expected = example.Label == "ConfirmedBlank" ? "" : example.Label == "ConfirmedUnreadable" ? "[UNREADABLE]" : SubjectNormalizer.Normalize(example.CorrectedValue) ?? example.CorrectedValue;
                        var matches = example.Label switch
                        {
                            "ConfirmedBlank" => string.IsNullOrWhiteSpace(prediction),
                            "ConfirmedUnreadable" => false,
                            _ => string.Equals(SubjectNormalizer.Normalize(prediction), SubjectNormalizer.Normalize(expected), StringComparison.OrdinalIgnoreCase)
                        };
                        var rowScore = page.RowConfidences?.GetValueOrDefault(example.Slot) ?? 0;
                        results[work.ExampleId] = work with { Status = "Evaluated", Result = $"Fresh OCR: {(string.IsNullOrWhiteSpace(prediction) ? "<empty>" : prediction)}; expected: {expected}; match: {matches}; rowScore={rowScore.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)}; minimum page score: {page.MinimumConfidence:F3}." };
                        completed++;
                    }
                }
            }
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ledger = await ReadLedgerAsync(cancellationToken);
                queue = await ReadQueueAsync(cancellationToken);
                RecoverMissingQueueEntries(ledger, queue);
                updated = queue.Select(work => results.GetValueOrDefault(work.ExampleId, work)).ToList();
                await AtomicWriteAsync(_queuePath, JsonSerializer.Serialize(updated, JsonOptions), cancellationToken);
            }
            finally { _gate.Release(); }
            regressionTimer.Stop();
            await new CandidateRuleEvaluator(_root).BuildAsync(ledger, updated, cancellationToken, regressionTimer.ElapsedMilliseconds);
            await BuildReviewerSuggestionModelAsync(cancellationToken);
            return new RegressionRun(completed, updated.Count(work => work.Status == "Failed"), updated.Count(work => work.Status == "Pending"));
        }
        finally { _regressionGate.Release(); }
    }

    private static void RecoverMissingQueueEntries(IEnumerable<CorrectionExample> ledger, List<RegressionWork> queue)
    {
        var all = ledger.ToArray();
        var superseded = all.Where(example => example.SupersedesExampleId.HasValue)
            .Select(example => example.SupersedesExampleId!.Value).ToHashSet();
        var queued = queue.Select(work => work.ExampleId).ToHashSet();
        for (var i = 0; i < queue.Count; i++)
            if (superseded.Contains(queue[i].ExampleId) && queue[i].Status is "Pending" or "Failed")
                queue[i] = queue[i] with { Status = "Cancelled", Result = "Correction label was revised or undone before evaluation." };
        foreach (var example in all.Where(example => !superseded.Contains(example.Id) && example.Label != "Undone" &&
                     (example.Kind is "subject" or "decision")))
            if (queued.Add(example.Id)) queue.Add(new RegressionWork(example.Id, DateTimeOffset.UtcNow, "Pending", null));
    }

    private static (int Row, string? Text) ParseRow(string choice)
    {
        var match = System.Text.RegularExpressions.Regex.Match(choice, @"^\s*(\d+)\s*:\s*(.*)$");
        return match.Success ? (int.Parse(match.Groups[1].Value), match.Groups[2].Value.Trim()) : (0, null);
    }

    private async Task SaveEvidenceAsync(CorrectionExample example, SubjectPageResult page, CancellationToken token)
    {
        var base64 = example.Kind == "decision" ? page.DecisionEvidencePng :
            page.EvidenceRows?.GetValueOrDefault(example.Slot);
        if (string.IsNullOrWhiteSpace(base64)) return;
        try
        {
            var evidenceRoot = Path.Combine(_root, "evidence");
            Directory.CreateDirectory(evidenceRoot);
            var bytes = Convert.FromBase64String(base64);
            var path = Path.Combine(evidenceRoot, example.Id.ToString("N") + ".png");
            await File.WriteAllBytesAsync(path, bytes, token);
        }
        catch (FormatException) { }
    }

    private CorrectionExample Create(StudentRecord record, string documentHash, string kind, int slot, string observed, string corrected, string label)
    {
        var sourcePath = Path.GetFullPath(record.SourcePath);
        var sourceIdentity = $"{(documentHash.Length > 0 ? documentHash : sourcePath)}|{record.FirstPage}|{slot}|{kind}";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceIdentity)));
        var identity = Regex.Replace(string.IsNullOrWhiteSpace(record.PrisonNumber) ? record.StudentName : record.PrisonNumber,
            @"[^\p{L}\p{N}]", "").ToUpperInvariant();
        var evaluationGroup = identity.Length > 0
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("form-owner|" + identity)))
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{documentHash}|{record.FirstPage}")));
        return new CorrectionExample(Guid.NewGuid(), digest, record.Id, record.FirstPage, slot, kind,
            observed, corrected, label, record.CourseOffered, SubjectNormalizer.GetActiveRuleVersion(_root), sourcePath, DateTimeOffset.UtcNow,
            SourceDocumentSha256: documentHash,
            OriginalRowScore: record.SubjectRowConfidences.GetValueOrDefault(slot),
            OriginalAcceptScore: record.AcceptScore,
            OriginalRejectScore: record.RejectScore,
            EvidenceBox: kind == "decision" ? record.DecisionEvidenceBox : record.SubjectRowEvidenceBoxes.GetValueOrDefault(slot) ?? [],
            RecognitionModelVersion: record.RecognitionModelVersion,
            GuideVersion: record.GuideVersion,
            EvaluationGroupHash: evaluationGroup,
            Reviewer: Environment.UserName,
            LabelVersion: "correction-ledger-v1");
    }

    private string GetSourceDocumentHash(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return "";
        if (_sourceHashCache.TryGetValue(path, out var cached) && cached.Length == info.Length && cached.LastWriteUtc == info.LastWriteTimeUtc)
            return cached.Sha256;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        _sourceHashCache[path] = (info.Length, info.LastWriteTimeUtc, hash);
        return hash;
    }

    private async Task<List<CorrectionExample>> ReadLedgerAsync(CancellationToken token)
    {
        var result = new List<CorrectionExample>();
        if (!File.Exists(_ledgerPath)) return result;
        foreach (var line in await File.ReadAllLinesAsync(_ledgerPath, token))
            if (JsonSerializer.Deserialize<CorrectionExample>(line) is { } row) result.Add(row);
        return result;
    }

    private async Task AtomicAppendExamplesAsync(IReadOnlyCollection<CorrectionExample> examples, CancellationToken token)
    {
        var previous = File.Exists(_ledgerPath) ? await File.ReadAllTextAsync(_ledgerPath, token) : "";
        var suffix = string.Join(Environment.NewLine, examples.Select(example => JsonSerializer.Serialize(example))) + Environment.NewLine;
        var separator = previous.Length > 0 && !previous.EndsWith('\n') && !previous.EndsWith('\r')
            ? Environment.NewLine
            : "";
        await AtomicWriteAsync(_ledgerPath, previous + separator + suffix, token);
    }

    private async Task<List<RegressionWork>> ReadQueueAsync(CancellationToken token) =>
        File.Exists(_queuePath)
            ? JsonSerializer.Deserialize<List<RegressionWork>>(await File.ReadAllTextAsync(_queuePath, token)) ?? []
            : [];

    private static async Task AtomicWriteAsync(string path, string content, CancellationToken token)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = new UTF8Encoding(false).GetBytes(content);
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, token);
                await stream.FlushAsync(token);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static string[] ParseSlots(string value)
    {
        var slots = Enumerable.Repeat("", 6).ToArray();
        foreach (var line in value.Split([';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = System.Text.RegularExpressions.Regex.Match(line, @"^\s*([1-6])\s*[:.)-]?\s*(.*)$");
            if (match.Success)
            {
                var text = match.Groups[2].Value.Trim();
                slots[int.Parse(match.Groups[1].Value) - 1] = text.Equals("[BLANK]", StringComparison.OrdinalIgnoreCase) ? "" : text;
            }
        }
        return slots;
    }
}

public sealed record CorrectionExample(Guid Id, string SourceRegionHash, Guid RecordId, int Page, int Slot,
    string Kind, string ObservedValue, string CorrectedValue, string Label, string OfferedLevel,
    string RuleVersion, string SourcePath, DateTimeOffset ConfirmedAt, Guid? SupersedesExampleId = null,
    string SourceDocumentSha256 = "", double OriginalRowScore = 0, double OriginalAcceptScore = 0,
    double OriginalRejectScore = 0, int[]? EvidenceBox = null, string RecognitionModelVersion = "",
    string GuideVersion = "unresolved", string EvaluationGroupHash = "", string Reviewer = "",
    string LabelVersion = "correction-ledger-v1");
public sealed record RegressionWork(Guid ExampleId, DateTimeOffset QueuedAt, string Status, string? Result);
public sealed record RegressionRun(int Passed, int Failed, int Pending);
public sealed record CorrectionLabelConflict(string Kind, int Slot, string PreviousValue, string ProposedValue, int Page);
public sealed class CorrectionConflictException(IReadOnlyList<CorrectionLabelConflict> conflicts)
    : InvalidOperationException("A confirmed learning label conflicts with an earlier correction and requires reviewer resolution.")
{
    public IReadOnlyList<CorrectionLabelConflict> Conflicts { get; } = conflicts;
}
