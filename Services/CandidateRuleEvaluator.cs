using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AcceptanceFormExtractor.Services;

/// <summary>Builds an inactive contextual alias candidate and scores it on documents excluded from fitting.</summary>
public sealed class CandidateRuleEvaluator
{
    private readonly string _root;
    public CandidateRuleEvaluator(string? learningDirectory = null) =>
        _root = learningDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcceptanceFormExtractor", "learning");

    public async Task<CandidateEvaluation> BuildAsync(IReadOnlyCollection<CorrectionExample> examples,
        IReadOnlyCollection<RegressionWork> regressions, CancellationToken token = default, long runtimeMilliseconds = 0)
    {
        var superseded = examples.Where(example => example.SupersedesExampleId.HasValue)
            .Select(example => example.SupersedesExampleId!.Value).ToHashSet();
        examples = examples.Where(example => !superseded.Contains(example.Id)).ToArray();
        var rows = examples.Where(e => e.Kind == "subject" && e.Label == "ConfirmedSubject" &&
                !string.IsNullOrWhiteSpace(e.CorrectedValue) && !string.Equals(e.GuideVersion, "unresolved", StringComparison.OrdinalIgnoreCase))
            .Select(example => (Example: example, Work: regressions.FirstOrDefault(work => work.ExampleId == example.Id)))
            .Where(pair => pair.Work is { Status: "Evaluated", Result: not null })
            .Select(pair => (pair.Example, Prediction: ParseFreshSubject(pair.Work!.Result!), FreshScore: ParseScore(pair.Work.Result!, "rowScore") ?? 0))
            .Where(pair => pair.Prediction is not null)
            .Select(pair => new LearningRow(pair.Example, pair.Prediction!, Compact(pair.Prediction!),
                SubjectNormalizer.Normalize(pair.Example.CorrectedValue) ?? pair.Example.CorrectedValue.Trim(),
                pair.FreshScore,
                DocumentKey(pair.Example)))
            .ToArray();

        var training = rows.Where(r => r.Observed.Length >= 3 && Partition(r.DocumentKey) == 0).ToArray();
        var lockedSubject = rows.Where(r => Partition(r.DocumentKey) == 1).ToArray();
        var heldOut = rows.Where(r => Partition(r.DocumentKey) == 2).ToArray();
        var candidates = training.GroupBy(r => Key(r), StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Key = group.Key,
                Labels = group.Select(row => row.Expected).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Count = group.Count()
            })
            .Where(item => item.Count >= 3 && item.Labels.Length == 1)
            .ToDictionary(item => item.Key, item => item.Labels[0], StringComparer.OrdinalIgnoreCase);
        var activeRules = ReadActiveRules();
        var baselineDecisionThreshold = activeRules?.DecisionDeltaThreshold ?? 0.006;
        var promotedAliases = activeRules?.Aliases.ToDictionary(alias => alias.ContextKey, alias => alias.CanonicalSubject, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changedAliases = 0;
        foreach (var pair in candidates)
        {
            if (!promotedAliases.TryGetValue(pair.Key, out var oldValue) || !string.Equals(oldValue, pair.Value, StringComparison.OrdinalIgnoreCase)) changedAliases++;
            promotedAliases[pair.Key] = pair.Value;
        }

        var predictions = heldOut.Select(row =>
        {
            token.ThrowIfCancellationRequested();
            var baseline = SubjectNormalizer.Normalize(row.RawPrediction, row.Example.OfferedLevel, row.Example.Slot, row.Example.GuideVersion);
            var candidate = CandidateSafetySuite.NormalizeCandidate(row.RawPrediction, row.Example.OfferedLevel,
                row.Example.Slot, row.Example.GuideVersion, promotedAliases);
            return (Row: row, Baseline: baseline, Candidate: candidate);
        }).ToArray();
        var baselineCorrect = predictions.Count(item => string.Equals(item.Baseline, item.Row.Expected, StringComparison.OrdinalIgnoreCase));
        var candidateCorrect = predictions.Count(item => string.Equals(item.Candidate, item.Row.Expected, StringComparison.OrdinalIgnoreCase));
        var baselineComparable = predictions.Count(item => item.Baseline is not null);

        // Score candidate decision thresholds from retained fresh OCR ink measurements.
        var decisionLabelExamples = examples.Where(example => example.Kind == "decision" && example.Label == "ConfirmedDecision" && (example.CorrectedValue is "Accept" or "Reject" or "Unclear")).ToArray();
        var decisionExamples = decisionLabelExamples
            .Select(example => (Example: example, Work: regressions.FirstOrDefault(work => work.ExampleId == example.Id)))
            .Where(pair => pair.Work?.Result is not null)
            .Select(pair => new DecisionRow(pair.Example, ParseScore(pair.Work!.Result!, "acceptScore"), ParseScore(pair.Work.Result!, "rejectScore"), DocumentKey(pair.Example)))
            .Where(row => row.AcceptScore.HasValue && row.RejectScore.HasValue).ToArray();
        var decisionTrain = decisionExamples.Where(row => Partition(row.DocumentKey) == 0).ToArray();
        var decisionLocked = decisionExamples.Where(row => Partition(row.DocumentKey) == 1).ToArray();
        var decisionTest = decisionExamples.Where(row => Partition(row.DocumentKey) == 2).ToArray();
        var blankRows = examples.Where(example => example.Kind == "subject" && example.Label == "ConfirmedBlank")
            .Select(example => (Example: example, Work: regressions.FirstOrDefault(work => work.ExampleId == example.Id)))
            .Where(pair => pair.Work?.Result is not null)
            .Select(pair => (pair.Example, Predicted: ParseFreshSubject(pair.Work!.Result!), DocumentKey: DocumentKey(pair.Example)))
            .Where(row => row.Predicted is not null).ToArray();
        var blankLocked = blankRows.Where(row => Partition(row.DocumentKey) == 1).ToArray();
        var blankTest = blankRows.Where(row => Partition(row.DocumentKey) == 2).ToArray();
        var blankFalseBaseline = blankTest.Count(row => SubjectNormalizer.Normalize(row.Predicted, row.Example.OfferedLevel, row.Example.Slot, row.Example.GuideVersion) is not null);
        var blankFalseCandidate = blankTest.Count(row =>
            CandidateSafetySuite.NormalizeCandidate(row.Predicted, row.Example.OfferedLevel, row.Example.Slot,
                row.Example.GuideVersion, promotedAliases) is not null);
        var blankFalseLockedBaseline = blankLocked.Count(row => SubjectNormalizer.Normalize(row.Predicted, row.Example.OfferedLevel, row.Example.Slot, row.Example.GuideVersion) is not null);
        var blankFalseLockedCandidate = blankLocked.Count(row => CandidateSafetySuite.NormalizeCandidate(row.Predicted,
            row.Example.OfferedLevel, row.Example.Slot, row.Example.GuideVersion, promotedAliases) is not null);
        var baselinePrecisionDenominator = baselineComparable + blankFalseBaseline;
        var candidatePrecisionDenominator = predictions.Count(item => item.Candidate is not null) + blankFalseCandidate;
        var baselinePrecision = baselinePrecisionDenominator == 0 ? 0 : (double)baselineCorrect / baselinePrecisionDenominator;
        var candidatePrecision = candidatePrecisionDenominator == 0 ? 0 : (double)candidateCorrect / candidatePrecisionDenominator;
        var baselineRecall = predictions.Length == 0 ? 0 : (double)baselineCorrect / predictions.Length;
        var candidateRecall = predictions.Length == 0 ? 0 : (double)candidateCorrect / predictions.Length;
        var lockedSubjectBaselineCorrect = lockedSubject.Count(item => string.Equals(
            SubjectNormalizer.Normalize(item.RawPrediction, item.Example.OfferedLevel, item.Example.Slot, item.Example.GuideVersion),
            item.Expected, StringComparison.OrdinalIgnoreCase));
        var lockedSubjectCandidateCorrect = lockedSubject.Count(item => string.Equals(
            CandidateSafetySuite.NormalizeCandidate(item.RawPrediction, item.Example.OfferedLevel, item.Example.Slot,
                item.Example.GuideVersion, promotedAliases), item.Expected, StringComparison.OrdinalIgnoreCase));
        var subjectMissedFilledBaseline = predictions.Count(item => item.Baseline is null);
        var subjectMissedFilledCandidate = predictions.Count(item => item.Candidate is null);
        var lockedSubjectMissedFilledBaseline = lockedSubject.Count(item =>
            SubjectNormalizer.Normalize(item.RawPrediction, item.Example.OfferedLevel, item.Example.Slot, item.Example.GuideVersion) is null);
        var lockedSubjectMissedFilledCandidate = lockedSubject.Count(item =>
            CandidateSafetySuite.NormalizeCandidate(item.RawPrediction, item.Example.OfferedLevel, item.Example.Slot,
                item.Example.GuideVersion, promotedAliases) is null);
        var lockedSubjectLanguageErrorsBaseline = lockedSubject.Count(item =>
        {
            var prediction = SubjectNormalizer.Normalize(item.RawPrediction, item.Example.OfferedLevel, item.Example.Slot, item.Example.GuideVersion);
            return !string.Equals(prediction, item.Expected, StringComparison.OrdinalIgnoreCase) && IsLanguageOrQualification(item.Expected, prediction);
        });
        var lockedSubjectLanguageErrorsCandidate = lockedSubject.Count(item =>
        {
            var prediction = CandidateSafetySuite.NormalizeCandidate(item.RawPrediction, item.Example.OfferedLevel, item.Example.Slot,
                item.Example.GuideVersion, promotedAliases);
            return !string.Equals(prediction, item.Expected, StringComparison.OrdinalIgnoreCase) && IsLanguageOrQualification(item.Expected, prediction);
        });
        var baselineReviewRate = predictions.Length == 0 ? 0 : predictions.Count(item => item.Baseline is null || item.Row.FreshScore < 0.80) / (double)predictions.Length;
        var candidateReviewRate = predictions.Length == 0 ? 0 : predictions.Count(item => item.Candidate is null || item.Row.FreshScore < 0.80) / (double)predictions.Length;
        var baselineLanguageQualificationErrors = predictions.Count(item => !string.Equals(item.Baseline, item.Row.Expected, StringComparison.OrdinalIgnoreCase) && IsLanguageOrQualification(item.Row.Expected, item.Baseline));
        var candidateLanguageQualificationErrors = predictions.Count(item => !string.Equals(item.Candidate, item.Row.Expected, StringComparison.OrdinalIgnoreCase) && IsLanguageOrQualification(item.Row.Expected, item.Candidate));
        var decisionTrainingReady = decisionTrain.Length >= 5 && new[] { "Accept", "Reject", "Unclear" }
            .All(label => decisionTrain.Any(row => row.Example.CorrectedValue == label));
        var decisionThreshold = baselineDecisionThreshold;
        if (decisionTrainingReady)
            decisionThreshold = new[] { 0.002, 0.004, 0.006, 0.008, 0.010 }
                .Select(threshold => (Threshold: threshold, Correct: decisionTrain.Count(row => DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, threshold) == row.Example.CorrectedValue)))
                .OrderByDescending(item => item.Correct).ThenBy(item => item.Threshold).First().Threshold;
        var lockedDecisionAccept = decisionLocked.Count(row => row.Example.CorrectedValue == "Accept");
        var lockedDecisionReject = decisionLocked.Count(row => row.Example.CorrectedValue == "Reject");
        var lockedDecisionUnclear = decisionLocked.Count(row => row.Example.CorrectedValue == "Unclear");
        var lockedDecisionBaselineCorrect = decisionLocked.Count(row => DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == row.Example.CorrectedValue);
        var lockedDecisionCandidateCorrect = decisionLocked.Count(row => DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == row.Example.CorrectedValue);
        var lockedFalseAcceptBaseline = decisionLocked.Count(row => row.Example.CorrectedValue == "Reject" && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == "Accept");
        var lockedFalseAcceptCandidate = decisionLocked.Count(row => row.Example.CorrectedValue == "Reject" && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == "Accept");
        var lockedFalseRejectBaseline = decisionLocked.Count(row => row.Example.CorrectedValue == "Accept" && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == "Reject");
        var lockedFalseRejectCandidate = decisionLocked.Count(row => row.Example.CorrectedValue == "Accept" && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == "Reject");
        var heldOutAccept = decisionTest.Count(row => row.Example.CorrectedValue == "Accept");
        var heldOutReject = decisionTest.Count(row => row.Example.CorrectedValue == "Reject");
        var heldOutUnclear = decisionTest.Count(row => row.Example.CorrectedValue == "Unclear");
        var decisionBaselineCorrect = decisionTest.Count(row => DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == row.Example.CorrectedValue);
        var decisionCandidateCorrect = decisionTest.Count(row => DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == row.Example.CorrectedValue);
        var decisionFalseAcceptBaseline = decisionTest.Count(row => row.Example.CorrectedValue == "Reject" && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == "Accept");
        var decisionFalseAcceptCandidate = decisionTest.Count(row => row.Example.CorrectedValue == "Reject" && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == "Accept");
        var decisionFalseRejectBaseline = decisionTest.Count(row => row.Example.CorrectedValue == "Accept" && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == "Reject");
        var decisionFalseRejectCandidate = decisionTest.Count(row => row.Example.CorrectedValue == "Accept" && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == "Reject");
        var decisionFalseAcceptRateBaseline = heldOutReject == 0 ? 0 : decisionFalseAcceptBaseline / (double)heldOutReject;
        var decisionFalseAcceptRateCandidate = heldOutReject == 0 ? 0 : decisionFalseAcceptCandidate / (double)heldOutReject;
        var decisionFalseRejectRateBaseline = heldOutAccept == 0 ? 0 : decisionFalseRejectBaseline / (double)heldOutAccept;
        var decisionFalseRejectRateCandidate = heldOutAccept == 0 ? 0 : decisionFalseRejectCandidate / (double)heldOutAccept;
        var confusion = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var actual in new[] { "Accept", "Reject", "Unclear" })
            foreach (var predicted in new[] { "Accept", "Reject", "Unclear" })
            {
                confusion[$"baseline:{actual}->{predicted}"] = decisionTest.Count(row => row.Example.CorrectedValue == actual && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == predicted);
                confusion[$"candidate:{actual}->{predicted}"] = decisionTest.Count(row => row.Example.CorrectedValue == actual && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == predicted);
            }
        var decisionAbstentions = decisionTest.Count(row => DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == "Unclear");
        var decisionBaselineAbstentions = decisionTest.Count(row => DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == "Unclear");
        var decisionClassMetrics = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var label in new[] { "Accept", "Reject", "Unclear" })
        {
            decisionClassMetrics[$"baseline:{label}"] = decisionTest.Count(row => row.Example.CorrectedValue == label && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == label);
            decisionClassMetrics[$"candidate:{label}"] = decisionTest.Count(row => row.Example.CorrectedValue == label && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == label);
            decisionClassMetrics[$"locked-baseline:{label}"] = decisionLocked.Count(row => row.Example.CorrectedValue == label && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, baselineDecisionThreshold) == label);
            decisionClassMetrics[$"locked-candidate:{label}"] = decisionLocked.Count(row => row.Example.CorrectedValue == label && DecisionFromScores(row.AcceptScore!.Value, row.RejectScore!.Value, decisionThreshold) == label);
        }
        var decisionCoverage = decisionTest.Length == 0 ? 0 : 1 - decisionAbstentions / (double)decisionTest.Length;
        var decisionCoverageBaseline = decisionTest.Length == 0 ? 0 : 1 - decisionBaselineAbstentions / (double)decisionTest.Length;

        var safetyFailures = CandidateSafetySuite.Evaluate(promotedAliases, decisionThreshold).ToList();
        if (blankLocked.Length < 5) safetyFailures.Add("insufficient-locked-confirmed-blank-rows");
        if (changedAliases > 0 && lockedSubject.Length < 5) safetyFailures.Add("insufficient-locked-subject-examples");
        if (Math.Abs(decisionThreshold - baselineDecisionThreshold) > 0.0000001 &&
            (decisionLocked.Length < 5 || lockedDecisionAccept == 0 || lockedDecisionReject == 0 || lockedDecisionUnclear == 0))
            safetyFailures.Add("insufficient-locked-decision-class-examples");
        if (lockedSubject.Length > 0 && lockedSubjectCandidateCorrect < lockedSubjectBaselineCorrect) safetyFailures.Add("locked-subject-regression");
        if (lockedSubjectMissedFilledCandidate > lockedSubjectMissedFilledBaseline) safetyFailures.Add("locked-filled-row-miss-regression");
        if (subjectMissedFilledCandidate > subjectMissedFilledBaseline) safetyFailures.Add("held-out-filled-row-miss-regression");
        if (lockedSubjectLanguageErrorsCandidate > lockedSubjectLanguageErrorsBaseline) safetyFailures.Add("locked-language-or-qualification-regression");
        if (blankFalseLockedCandidate > blankFalseLockedBaseline) safetyFailures.Add("locked-blank-row-hallucination");
        if (lockedFalseAcceptCandidate > lockedFalseAcceptBaseline) safetyFailures.Add("locked-false-accept-regression");
        if (lockedFalseRejectCandidate > lockedFalseRejectBaseline) safetyFailures.Add("locked-false-reject-regression");
        if (new[] { "Accept", "Reject", "Unclear" }.Any(label =>
            decisionClassMetrics.GetValueOrDefault($"locked-candidate:{label}") < decisionClassMetrics.GetValueOrDefault($"locked-baseline:{label}")))
            safetyFailures.Add("locked-decision-class-regression");
        var status = safetyFailures.Count > 0 ? $"Blocked by deterministic safety checks: {string.Join(", ", safetyFailures)}" :
            candidates.Count == 0 || heldOut.Length < 5 ? "Insufficient independent examples" :
            candidateCorrect > baselineCorrect ? "Candidate improves held-out examples; manual review required" :
            "No demonstrated held-out improvement";
        var version = "candidate-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
        var datasetHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(examples.OrderBy(example => example.Id)))));
        var regressionFailed = regressions.Count(work => work.Status == "Failed");
        var regressionPending = regressions.Count(work => work.Status == "Pending");
        var report = new CandidateEvaluation(version, datasetHash, status, rows.Length, training.Length, heldOut.Length,
            changedAliases, baselineComparable, baselineCorrect, candidateCorrect, predictions.Length, baselinePrecision, candidatePrecision,
            baselineRecall, candidateRecall, baselineReviewRate, candidateReviewRate, baselineLanguageQualificationErrors,
            candidateLanguageQualificationErrors, baselineDecisionThreshold, decisionLabelExamples.Length, decisionExamples.Length,
            decisionTest.Length, heldOutAccept, heldOutReject, heldOutUnclear, decisionThreshold, decisionBaselineCorrect, decisionCandidateCorrect,
            decisionFalseAcceptBaseline, decisionFalseAcceptCandidate, decisionFalseRejectBaseline, decisionFalseRejectCandidate,
            decisionAbstentions, decisionCoverageBaseline, decisionCoverage, confusion, decisionClassMetrics, blankRows.Length, blankTest.Length, blankFalseBaseline, blankFalseCandidate,
            regressionFailed, regressionPending, runtimeMilliseconds,
            "Inactive; source-document split; subject aliases require held-out blank-row safety before promotion.",
            RecognitionModelProvenance.GetSha256(),
            string.Join(", ", examples.Select(example => example.RecognitionModelVersion).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order()),
            string.Join(", ", examples.Select(example => example.GuideVersion).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order()),
            "Rule-only candidate; no visual model retraining. Groups use stable student identity when available, otherwise source document/page; writer identity and rescans with unreadable identity cannot be grouped reliably. Synthetic tests do not establish production accuracy.",
            safetyFailures.Count, safetyFailures.ToArray(),
            lockedSubject.Length, lockedSubjectBaselineCorrect, lockedSubjectCandidateCorrect,
            blankLocked.Length, blankFalseLockedBaseline, blankFalseLockedCandidate,
            decisionLocked.Length, lockedDecisionAccept, lockedDecisionReject, lockedDecisionUnclear,
            lockedDecisionBaselineCorrect, lockedDecisionCandidateCorrect, lockedFalseAcceptBaseline, lockedFalseAcceptCandidate,
            lockedFalseRejectBaseline, lockedFalseRejectCandidate,
            lockedSubjectLanguageErrorsBaseline, lockedSubjectLanguageErrorsCandidate,
            decisionFalseAcceptRateBaseline, decisionFalseAcceptRateCandidate,
            decisionFalseRejectRateBaseline, decisionFalseRejectRateCandidate,
            subjectMissedFilledBaseline, subjectMissedFilledCandidate,
            lockedSubjectMissedFilledBaseline, lockedSubjectMissedFilledCandidate);

        Directory.CreateDirectory(_root);
        var candidateRules = new CandidateRules(version, false,
            promotedAliases.Select(pair => new CandidateAlias(pair.Key, pair.Value)).ToArray(), decisionThreshold, datasetHash);
        var candidateRulesJson = JsonSerializer.Serialize(candidateRules, new JsonSerializerOptions { WriteIndented = true });
        await AtomicWriteAsync(Path.Combine(_root, "candidate-rules.json"), candidateRulesJson, token);
        await AtomicWriteAsync(Path.Combine(_root, "candidate-evaluation.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), token);
        var invalidationPath = Path.Combine(_root, "candidate-invalidated.json");
        if (regressionFailed == 0 && regressionPending == 0 && File.Exists(invalidationPath)) File.Delete(invalidationPath);
        await RecordManifestEventAsync("candidate-built", version, report.Status,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidateRulesJson))), token,
            datasetHash, report.RecognitionModelVersions, report.RecognitionModelSha256,
            $"subject development={training.Length}; locked={lockedSubjectBaselineCorrect}/{lockedSubjectCandidateCorrect} on {lockedSubject.Length}; held-out={baselineCorrect}/{candidateCorrect} on {predictions.Length}; decision locked={lockedDecisionBaselineCorrect}/{lockedDecisionCandidateCorrect} on {decisionLocked.Length}; held-out={decisionBaselineCorrect}/{decisionCandidateCorrect} on {decisionTest.Length}; false-accept-rate={decisionFalseAcceptRateBaseline:P1}/{decisionFalseAcceptRateCandidate:P1}; false-reject-rate={decisionFalseRejectRateBaseline:P1}/{decisionFalseRejectRateCandidate:P1}; blank false held/locked={blankFalseBaseline}/{blankFalseCandidate}/{blankFalseLockedBaseline}/{blankFalseLockedCandidate}; safety failures={safetyFailures.Count}; pending={regressionPending}; failed={regressionFailed}; limitations: {report.KnownLimitations}", "correction-ledger-v1");
        return report;
    }

    public async Task RecordLabelUndoAsync(CorrectionExample original, CorrectionExample tombstone, CancellationToken token = default)
    {
        var activeRulesPath = Path.Combine(_root, "active-rules.json");
        var activeRulesHash = File.Exists(activeRulesPath) ? await FileHashAsync(activeRulesPath, token) : "";
        await RecordManifestEventAsync("label-undone", tombstone.Id.ToString("N"),
            $"Withdrawn confirmed {original.Kind} label; verified business record was preserved.",
            activeRulesHash, token,
            recognitionModelVersion: original.RecognitionModelVersion,
            recognitionModelSha256: RecognitionModelProvenance.GetSha256());
    }

    public async Task PromoteAsync(string version, CancellationToken token = default)
    {
        var evaluationPath = Path.Combine(_root, "candidate-evaluation.json");
        var rulesPath = Path.Combine(_root, "candidate-rules.json");
        if (File.Exists(Path.Combine(_root, "candidate-invalidated.json")))
            throw new InvalidOperationException("A newer confirmed correction invalidated this candidate. Wait for regression to rebuild it.");
        var report = JsonSerializer.Deserialize<CandidateEvaluation>(await File.ReadAllTextAsync(evaluationPath, token))
            ?? throw new InvalidDataException("Candidate evaluation is missing.");
        var rules = JsonSerializer.Deserialize<CandidateRules>(await File.ReadAllTextAsync(rulesPath, token))
            ?? throw new InvalidDataException("Candidate rules are missing.");
        if (report.Version != version || rules.Version != version || report.CorrectionDatasetSha256 != rules.CorrectionDatasetSha256)
            throw new InvalidOperationException("The requested candidate version is not the evaluated candidate.");
        var subjectImprovement = report.HeldOutExamples >= 5 && report.LockedSubjectRows >= 5 &&
            report.LockedSubjectCandidateCorrect >= report.LockedSubjectBaselineCorrect &&
            report.CandidateAliases > 0 && report.CandidateCorrect > report.BaselineCorrect &&
            report.SubjectPrecisionCandidate >= report.SubjectPrecisionBaseline &&
            report.SubjectLanguageQualificationErrorsCandidate <= report.SubjectLanguageQualificationErrorsBaseline;
        var decisionImprovement = report.DecisionHeldOut >= 5 && report.DecisionHeldOutAccept > 0 && report.DecisionHeldOutReject > 0 &&
            report.DecisionHeldOutUnclear > 0 &&
            report.DecisionLockedRows >= 5 && report.DecisionLockedAccept > 0 && report.DecisionLockedReject > 0 && report.DecisionLockedUnclear > 0 &&
            report.DecisionCandidateCorrect > report.DecisionBaselineCorrect &&
            report.DecisionLockedCandidateCorrect >= report.DecisionLockedBaselineCorrect &&
            report.DecisionLockedFalseAcceptCandidate <= report.DecisionLockedFalseAcceptBaseline &&
            report.DecisionLockedFalseRejectCandidate <= report.DecisionLockedFalseRejectBaseline &&
            report.DecisionFalseAcceptCandidate <= report.DecisionFalseAcceptBaseline &&
            report.DecisionFalseRejectCandidate <= report.DecisionFalseRejectBaseline &&
            new[] { "Accept", "Reject", "Unclear" }.All(label => report.DecisionPerClassCorrect.GetValueOrDefault($"candidate:{label}") >= report.DecisionPerClassCorrect.GetValueOrDefault($"baseline:{label}"));
        var blankSafety = report.SubjectBlankHeldOut >= 5 && report.SubjectBlankFalseCandidate <= report.SubjectBlankFalseBaseline &&
            report.SubjectBlankLocked >= 5 && report.SubjectBlankFalseLockedCandidate <= report.SubjectBlankFalseLockedBaseline;
        var subjectRulesChanged = report.CandidateAliases > 0;
        var decisionRulesChanged = Math.Abs(report.DecisionDeltaCandidate - report.DecisionDeltaBaseline) > 0.0000001;
        if ((!subjectRulesChanged && !decisionRulesChanged) ||
            (subjectRulesChanged && !subjectImprovement) || (decisionRulesChanged && !decisionImprovement) ||
            !blankSafety || report.DeterministicSafetyFailures > 0 || report.RegressionFailed > 0 || report.RegressionPending > 0)
            throw new InvalidOperationException($"Promotion is blocked until the candidate improves held-out results, passes the deterministic safety suite (failures: {report.DeterministicSafetyFailures}: {string.Join(", ", (report.DeterministicSafetyFailureIds ?? []).Take(8))}), preserves the locked regression set, has at least five confirmed blank rows in both locked and held-out sets with no increase in false subjects, and has no failed or pending regression items.");

        var activePath = Path.Combine(_root, "active-rules.json");
        var rollbackPath = Path.Combine(_root, "rollback-rules.json");
        if (File.Exists(activePath))
            await AtomicWriteAsync(rollbackPath, await File.ReadAllTextAsync(activePath, token), token);
        else
            await AtomicWriteAsync(rollbackPath, JsonSerializer.Serialize(new CandidateRules("baseline", true, [], 0.006), new JsonSerializerOptions { WriteIndented = true }), token);
        await AtomicWriteAsync(activePath, JsonSerializer.Serialize(rules with { Active = true }, new JsonSerializerOptions { WriteIndented = true }), token);
        await RecordManifestEventAsync("candidate-promoted", version, "explicit reviewer action", await FileHashAsync(activePath, token), token,
            report.CorrectionDatasetSha256, report.RecognitionModelVersions, report.RecognitionModelSha256,
            $"subject held-out {report.BaselineCorrect}/{report.CandidateCorrect}; subject locked {report.LockedSubjectBaselineCorrect}/{report.LockedSubjectCandidateCorrect}; decision held-out {report.DecisionBaselineCorrect}/{report.DecisionCandidateCorrect}; decision locked {report.DecisionLockedBaselineCorrect}/{report.DecisionLockedCandidateCorrect}; blank false held/locked {report.SubjectBlankFalseBaseline}/{report.SubjectBlankFalseCandidate}/{report.SubjectBlankFalseLockedBaseline}/{report.SubjectBlankFalseLockedCandidate}", "correction-ledger-v1");
    }

    public async Task<bool> RollbackAsync(CancellationToken token = default)
    {
        var activePath = Path.Combine(_root, "active-rules.json");
        var rollbackPath = Path.Combine(_root, "rollback-rules.json");
        if (!File.Exists(rollbackPath)) return false;
        await AtomicWriteAsync(activePath, await File.ReadAllTextAsync(rollbackPath, token), token);
        var restored = JsonSerializer.Deserialize<CandidateRules>(await File.ReadAllTextAsync(activePath, token));
        File.Delete(rollbackPath);
        await RecordManifestEventAsync("rollback", restored?.Version ?? "unknown", "explicit reviewer action", await FileHashAsync(activePath, token), token);
        return true;
    }

    private async Task RecordManifestEventAsync(string action, string version, string detail, string rulesHash, CancellationToken token,
        string correctionDatasetSha256 = "", string recognitionModelVersion = "", string recognitionModelSha256 = "unavailable", string metricsSummary = "", string labelVersion = "correction-ledger-v1")
    {
        var path = Path.Combine(_root, "learning-manifest.json");
        List<LearningManifestEvent> events = [];
        if (File.Exists(path)) events = JsonSerializer.Deserialize<List<LearningManifestEvent>>(await File.ReadAllTextAsync(path, token)) ?? [];
        events.Add(new LearningManifestEvent(DateTimeOffset.UtcNow, action, version, detail, rulesHash,
            correctionDatasetSha256, recognitionModelVersion, recognitionModelSha256, metricsSummary, labelVersion));
        await AtomicWriteAsync(path, JsonSerializer.Serialize(events, new JsonSerializerOptions { WriteIndented = true }), token);
    }

    private static async Task<string> FileHashAsync(string path, CancellationToken token) =>
        Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, token)));

    private static string Key(LearningRow row) => ContextKey(row.Example.GuideVersion, row.Example.OfferedLevel, row.Example.Slot, row.Observed);
    private static string ContextKey(string guideVersion, string level, int slot, string observed) =>
        $"{guideVersion.Trim().ToUpperInvariant()}|{level.Trim().ToUpperInvariant()}|{slot}|{observed}";
    public static string ContextKeyFor(string? raw, string? level, int slot, string? guideVersion) =>
        ContextKey(guideVersion ?? "unresolved", level ?? "", slot,
            Compact(Regex.Replace(raw ?? "", @"^\s*[1-6]\s*[:.)-]?\s*", "").Trim()));
    private static double? ParseScore(string text, string key)
    {
        var match = Regex.Match(text, $@"{Regex.Escape(key)}\s*=\s*(?<score>\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && double.TryParse(match.Groups["score"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var score) ? score : null;
    }
    private static string? ParseFreshSubject(string text)
    {
        var match = Regex.Match(text, @"Fresh OCR: (?<value>.*?); expected:");
        return match.Success && match.Groups["value"].Value != "<empty>" ? match.Groups["value"].Value.Trim() : match.Success ? "" : null;
    }
    private static string DecisionFromScores(double accept, double reject, double minimumDelta)
    {
        var high = Math.Max(accept, reject); var low = Math.Min(accept, reject);
        if (high < 0.008 || high - low < minimumDelta || high < low * 1.75) return "Unclear";
        return accept > reject ? "Accept" : "Reject";
    }
    private CandidateRules? ReadActiveRules()
    {
        var path = Path.Combine(_root, "active-rules.json");
        if (!File.Exists(path)) return null;
        try
        {
            var rules = JsonSerializer.Deserialize<CandidateRules>(File.ReadAllText(path));
            return rules is { Active: true } ? rules : null;
        }
        catch (JsonException) { return null; }
    }
    private static bool IsLanguageOrQualification(string expected, string? predicted) =>
        expected.Contains("Mother Tongue", StringComparison.OrdinalIgnoreCase) ||
        (predicted?.Contains("Mother Tongue", StringComparison.OrdinalIgnoreCase) ?? false) ||
        Regex.IsMatch(expected + " " + predicted, @"\bH[12]\b", RegexOptions.IgnoreCase);
    private static string Compact(string value) => Regex.Replace(value.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
    // Keep all labels from the same form page together. A stitched PDF contains many forms;
    // splitting only by file would place the entire batch in one partition.
    private static string DocumentKey(CorrectionExample example)
    {
        var identity = example.EvaluationGroupHash.Length > 0
            ? $"person|{example.EvaluationGroupHash}"
            : $"form|{(example.SourceDocumentSha256.Length > 0 ? example.SourceDocumentSha256 : Path.GetFullPath(example.SourcePath).ToLowerInvariant())}|{example.Page}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }
    private static int Partition(string key)
    {
        var bucket = Convert.ToInt32(key[..2], 16) % 10;
        return bucket < 6 ? 0 : bucket < 8 ? 1 : 2; // 60% development, 20% locked regression, 20% held-out evaluation.
    }

    private static async Task AtomicWriteAsync(string path, string text, CancellationToken token)
    {
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false), token);
        File.Move(temp, path, true);
    }

    private sealed record LearningRow(CorrectionExample Example, string RawPrediction, string Observed, string Expected, double FreshScore, string DocumentKey);
    private sealed record DecisionRow(CorrectionExample Example, double? AcceptScore, double? RejectScore, string DocumentKey);
}

public sealed record CandidateAlias(string ContextKey, string CanonicalSubject);
public sealed record CandidateRules(string Version, bool Active, CandidateAlias[] Aliases, double DecisionDeltaThreshold = 0.006, string CorrectionDatasetSha256 = "");
public sealed record CandidateEvaluation(string Version, string CorrectionDatasetSha256, string Status, int ConfirmedCorrections, int TrainingExamples,
    int HeldOutExamples, int CandidateAliases, int BaselineComparable, int BaselineCorrect, int CandidateCorrect, int SubjectHeldOutRows,
    double SubjectPrecisionBaseline, double SubjectPrecisionCandidate, double SubjectRecallBaseline, double SubjectRecallCandidate,
    double SubjectReviewRateBaseline, double SubjectReviewRateCandidate, int SubjectLanguageQualificationErrorsBaseline,
    int SubjectLanguageQualificationErrorsCandidate, double DecisionDeltaBaseline,
    int DecisionExamples, int DecisionScoredExamples, int DecisionHeldOut, int DecisionHeldOutAccept, int DecisionHeldOutReject, int DecisionHeldOutUnclear,
    double DecisionDeltaCandidate, int DecisionBaselineCorrect,
    int DecisionCandidateCorrect, int DecisionFalseAcceptBaseline, int DecisionFalseAcceptCandidate,
    int DecisionFalseRejectBaseline, int DecisionFalseRejectCandidate, int DecisionAbstentions,
    double DecisionCoverageBaseline, double DecisionCoverage,
    IReadOnlyDictionary<string, int> DecisionConfusion, IReadOnlyDictionary<string, int> DecisionPerClassCorrect,
    int SubjectBlankExamples, int SubjectBlankHeldOut, int SubjectBlankFalseBaseline, int SubjectBlankFalseCandidate,
    int RegressionFailed, int RegressionPending, long RuntimeMilliseconds, string Promotion,
    string RecognitionModelSha256 = "unavailable", string RecognitionModelVersions = "", string GuideVersions = "", string KnownLimitations = "",
    int DeterministicSafetyFailures = 0, string[]? DeterministicSafetyFailureIds = null,
    int LockedSubjectRows = 0, int LockedSubjectBaselineCorrect = 0, int LockedSubjectCandidateCorrect = 0,
    int SubjectBlankLocked = 0, int SubjectBlankFalseLockedBaseline = 0, int SubjectBlankFalseLockedCandidate = 0,
    int DecisionLockedRows = 0, int DecisionLockedAccept = 0, int DecisionLockedReject = 0, int DecisionLockedUnclear = 0,
    int DecisionLockedBaselineCorrect = 0, int DecisionLockedCandidateCorrect = 0,
    int DecisionLockedFalseAcceptBaseline = 0, int DecisionLockedFalseAcceptCandidate = 0,
    int DecisionLockedFalseRejectBaseline = 0, int DecisionLockedFalseRejectCandidate = 0,
    int LockedSubjectLanguageQualificationErrorsBaseline = 0, int LockedSubjectLanguageQualificationErrorsCandidate = 0,
    double DecisionFalseAcceptRateBaseline = 0, double DecisionFalseAcceptRateCandidate = 0,
    double DecisionFalseRejectRateBaseline = 0, double DecisionFalseRejectRateCandidate = 0,
    int SubjectMissedFilledBaseline = 0, int SubjectMissedFilledCandidate = 0,
    int LockedSubjectMissedFilledBaseline = 0, int LockedSubjectMissedFilledCandidate = 0);
public sealed record LearningManifestEvent(DateTimeOffset At, string Action, string Version, string Detail, string RulesSha256,
    string CorrectionDatasetSha256 = "", string RecognitionModelVersion = "", string RecognitionModelSha256 = "unavailable", string MetricsSummary = "",
    string LabelVersion = "correction-ledger-v1");
