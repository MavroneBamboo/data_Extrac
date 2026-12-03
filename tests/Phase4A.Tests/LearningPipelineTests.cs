using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AcceptanceFormExtractor.Models;
using AcceptanceFormExtractor.Services;
using Xunit;

namespace Phase4A.Tests;

public sealed class LearningPipelineTests
{
    private const string Guide = "AY2027-G2G3-COMPUTING-H1-ANDOR";

    [Theory]
    [InlineData("G2 G3 SUBJECT CHOICES COMPUTING H1 AND/OR", "AY2027-G2G3-COMPUTING-H1-ANDOR")]
    [InlineData("G2 G3 SUBJECT CHOICES HUMANITIES MOTHER TONGUE H1 AND", "AY2027-G2G3-CLASSIC-H1-AND")]
    [InlineData("G2 G3 SUBJECT CHOICES HUMANITIES", "unresolved")]
    public void GuideDetectionRequiresDistinctiveMarkers(string text, string expected) =>
        Assert.Equal(expected, GuideVersionDetector.Detect(text));

    [Fact]
    public void FixedSafetyMatrixCoversPositionGuideQualificationBlankAndDecisionCases()
    {
        var failures = CandidateSafetySuite.Evaluate(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), 0.006);
        Assert.Empty(failures);
        Assert.Equal("English", SubjectNormalizer.Normalize("Englsh", "G2", 1, "AY2027-G2G3-CLASSIC-H1-AND"));
        Assert.Equal("Mathematics", SubjectNormalizer.Normalize("Mathematics", "G2", 1, "AY2027-G2G3-CLASSIC-H1-AND"));
        Assert.Equal("H2 Principles of Accounting", SubjectNormalizer.Normalize("H2 Principles of Accounting", "A LEVEL"));
    }

    [Fact]
    public void ReviewSubjectCatalogIsFilteredByOfferedLevelAndIncludesPageTwoChoices()
    {
        var g2 = SubjectNormalizer.GetKnownSubjects("G2");
        var g3 = SubjectNormalizer.GetKnownSubjects("G3");
        var aLevel = SubjectNormalizer.GetKnownSubjects("A LEVEL");

        Assert.Contains("Science", g2);
        Assert.Contains("Business Studies", g2);
        Assert.Contains("Economics", g2);
        Assert.Contains("Business Studies", g3);
        Assert.Contains("Economics", g3);
        Assert.Contains("Science", g3);
        Assert.Contains("H1 Economics", aLevel);
        Assert.Contains("H2 Principles of Accounting", aLevel);
        Assert.DoesNotContain("Business Studies", aLevel);
    }

    [Fact]
    public async Task ConfirmedCorrectionsRecallByContentAndRecoverLostQueueEntries()
    {
        using var temp = new TemporaryDirectory();
        var original = Path.Combine(temp.Path, "source.pdf");
        var renamed = Path.Combine(temp.Path, "renamed.pdf");
        await File.WriteAllBytesAsync(original, Encoding.UTF8.GetBytes("synthetic source identity"));
        File.Copy(original, renamed);
        var store = new CorrectionLearningStore(Path.Combine(temp.Path, "learning"));
        var record = new StudentRecord
        {
            SourcePath = original, FirstPage = 3, CourseOffered = "G2", GuideVersion = Guide,
            StudentName = "Synthetic Person", PrisonNumber = "P0001", SubjectChoices = "1: Englshh",
            AcceptanceDecision = "Unclear", SubjectRowConfidences = new() { [1] = .31 },
            SubjectRowEvidenceBoxes = new() { [1] = [1, 2, 3, 4] }
        };
        var queued = await store.RecordReviewAsync(record, record.SubjectChoices, record.AcceptanceDecision,
            ["English", "", "", "", "", ""], ["Selected", "Confirmed blank", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed"], "Accept");

        Assert.Equal(3, queued);
        var queuePath = Path.Combine(temp.Path, "learning", "regression-queue.json");
        await File.WriteAllTextAsync(queuePath, "[]"); // simulate interruption after ledger append, before queue persistence
        var secondRecord = new StudentRecord
        {
            SourcePath = renamed, FirstPage = record.FirstPage, CourseOffered = record.CourseOffered,
            GuideVersion = record.GuideVersion, StudentName = record.StudentName, PrisonNumber = record.PrisonNumber,
            SubjectChoices = record.SubjectChoices, AcceptanceDecision = record.AcceptanceDecision
        };
        await store.RecordReviewAsync(secondRecord, secondRecord.SubjectChoices, secondRecord.AcceptanceDecision,
            ["English", "", "", "", "", ""], ["Selected", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed"], "Accept");

        var recalled = new StudentRecord
        {
            SourcePath = renamed, FirstPage = 3, CourseOffered = "G2", GuideVersion = Guide,
            SubjectChoices = "1: raw OCR", AcceptanceDecision = "Unclear"
        };
        var applied = await store.ApplyExactSourceCorrectionsAsync(recalled);
        var queue = JsonSerializer.Deserialize<List<RegressionWork>>(await File.ReadAllTextAsync(queuePath))!;
        var ledger = (await File.ReadAllLinesAsync(Path.Combine(temp.Path, "learning", "corrections.jsonl")))
            .Select(line => JsonSerializer.Deserialize<CorrectionExample>(line)!).ToArray();

        Assert.Equal("1: English; 2: [BLANK]", recalled.SubjectChoices);
        Assert.Equal("Accept", recalled.AcceptanceDecision);
        Assert.Equal(3, applied);
        Assert.Equal(3, queue.Count); // repeated identical confirmations are not duplicated
        Assert.All(queue, item => Assert.Equal("Pending", item.Status));
        Assert.All(ledger, example => Assert.Equal(64, example.SourceDocumentSha256.Length));
        Assert.All(ledger, example => Assert.Equal(64, example.EvaluationGroupHash.Length));
        Assert.All(ledger, example => Assert.Equal("baseline", example.RuleVersion));
        Assert.Contains(ledger, example => example.EvidenceBox is { Length: 4 });
    }

    [Fact]
    public async Task RestartedStoreRecallsCorrectionsAndCancellationLeavesWorkPending()
    {
        using var temp = new TemporaryDirectory();
        var source = Path.Combine(temp.Path, "source.pdf");
        var learning = Path.Combine(temp.Path, "learning");
        await File.WriteAllBytesAsync(source, Encoding.UTF8.GetBytes("synthetic source page"));
        var firstStore = new CorrectionLearningStore(learning);
        var record = new StudentRecord
        {
            SourcePath = source, FirstPage = 2, CourseOffered = "G2", GuideVersion = Guide,
            StudentName = "Synthetic Person", PrisonNumber = "P0099", SubjectChoices = "1: Englshh",
            AcceptanceDecision = "Unclear"
        };
        await firstStore.RecordReviewAsync(record, record.SubjectChoices, record.AcceptanceDecision,
            ["English", "", "", "", "", ""],
            ["Selected", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed"], "Accept");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            firstStore.RunPendingAsync(new SubjectOcrWorker(null!), cancellation.Token));

        var restartedStore = new CorrectionLearningStore(learning);
        var reimported = new StudentRecord
        {
            SourcePath = source, FirstPage = 2, SubjectChoices = "1: raw OCR", AcceptanceDecision = "Unclear"
        };
        Assert.Equal(2, await restartedStore.ApplyExactSourceCorrectionsAsync(reimported));
        Assert.Equal("1: English", reimported.SubjectChoices);
        Assert.Equal("Accept", reimported.AcceptanceDecision);
        var queue = JsonSerializer.Deserialize<List<RegressionWork>>(
            await File.ReadAllTextAsync(Path.Combine(learning, "regression-queue.json")))!;
        Assert.Equal(2, queue.Count);
        Assert.All(queue, item => Assert.Equal("Pending", item.Status));
        Assert.True(File.Exists(Path.Combine(learning, "corrections.jsonl")));
    }

    [Fact]
    public async Task EvidenceCleanupPreservesLabelsQueueManifestAndRollbackRules()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "learning");
        var evidence = Path.Combine(root, "evidence");
        Directory.CreateDirectory(evidence);
        await File.WriteAllBytesAsync(Path.Combine(evidence, "confirmed-crop.png"), [1, 2, 3]);
        await File.WriteAllTextAsync(Path.Combine(root, "corrections.jsonl"), "audit-label");
        await File.WriteAllTextAsync(Path.Combine(root, "regression-queue.json"), "[]");
        await File.WriteAllTextAsync(Path.Combine(root, "learning-manifest.json"), "[]");
        await File.WriteAllTextAsync(Path.Combine(root, "active-rules.json"), "active");
        await File.WriteAllTextAsync(Path.Combine(root, "rollback-rules.json"), "rollback");

        var deleted = await new CorrectionLearningStore(root).DeleteEvidenceImagesAsync();

        Assert.Equal(1, deleted);
        Assert.Empty(Directory.EnumerateFiles(evidence));
        Assert.Equal("audit-label", await File.ReadAllTextAsync(Path.Combine(root, "corrections.jsonl")));
        Assert.True(File.Exists(Path.Combine(root, "regression-queue.json")));
        Assert.True(File.Exists(Path.Combine(root, "learning-manifest.json")));
        Assert.Equal("active", await File.ReadAllTextAsync(Path.Combine(root, "active-rules.json")));
        Assert.Equal("rollback", await File.ReadAllTextAsync(Path.Combine(root, "rollback-rules.json")));
    }

    [Fact]
    public async Task CancellationDuringFreshOcrLeavesCorrectionAndQueueRecoverable()
    {
        using var temp = new TemporaryDirectory();
        var root = Path.Combine(temp.Path, "learning");
        var source = Path.Combine(temp.Path, "source.pdf");
        await File.WriteAllBytesAsync(source, Encoding.UTF8.GetBytes("synthetic form"));
        var store = new CorrectionLearningStore(root);
        var record = new StudentRecord
        {
            SourcePath = source, FirstPage = 1, CourseOffered = "G2", GuideVersion = Guide,
            StudentName = "Synthetic Person", PrisonNumber = "P0100", SubjectChoices = "1: Englsih",
            AcceptanceDecision = "Unclear"
        };
        await store.RecordReviewAsync(record, record.SubjectChoices, record.AcceptanceDecision,
            ["English", "", "", "", "", ""],
            ["Selected", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed"], "Unclear");

        using var cancellation = new CancellationTokenSource();
        var recognizer = new BlockingRecognizer();
        var run = store.RunPendingAsync(recognizer, cancellation.Token);
        await recognizer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        var queue = JsonSerializer.Deserialize<List<RegressionWork>>(
            await File.ReadAllTextAsync(Path.Combine(root, "regression-queue.json")))!;
        Assert.Equal(2, queue.Count);
        Assert.All(queue, item => Assert.Equal("Pending", item.Status));
        Assert.Equal(2, (await File.ReadAllLinesAsync(Path.Combine(root, "corrections.jsonl"))).Length);
    }

    [Fact]
    public async Task UndoWithdrawsLatestLabelFromLearningAndExactRecallButKeepsAuditAndBusinessValue()
    {
        using var temp = new TemporaryDirectory();
        var source = Path.Combine(temp.Path, "source.pdf");
        await File.WriteAllBytesAsync(source, Encoding.UTF8.GetBytes("synthetic PDF bytes"));
        var store = new CorrectionLearningStore(Path.Combine(temp.Path, "learning"));
        var record = new StudentRecord
        {
            SourcePath = source, FirstPage = 1, CourseOffered = "G2", GuideVersion = Guide,
            StudentName = "Synthetic Person", PrisonNumber = "P0001", SubjectChoices = "1: Englsih",
            AcceptanceDecision = "Unclear", SubjectRowConfidences = new() { [1] = .3 }
        };
        await store.RecordReviewAsync(record, record.SubjectChoices, record.AcceptanceDecision,
            ["English", "", "", "", "", ""], ["Selected", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed"], "Accept");
        record.AcceptanceDecision = "Accept";

        var latest = await store.GetLatestActiveLearningLabelAsync();
        Assert.NotNull(latest);
        Assert.Equal("Accept", latest.CorrectedValue);
        var undone = await store.UndoLatestLearningLabelAsync();
        Assert.NotNull(undone);
        Assert.Equal("Accept", undone.CorrectedValue);

        var queue = JsonSerializer.Deserialize<List<RegressionWork>>(await File.ReadAllTextAsync(Path.Combine(temp.Path, "learning", "regression-queue.json")))!;
        var ledger = (await File.ReadAllLinesAsync(Path.Combine(temp.Path, "learning", "corrections.jsonl")))
            .Select(line => JsonSerializer.Deserialize<CorrectionExample>(line)!).ToArray();
        var reimport = new StudentRecord { SourcePath = source, FirstPage = 1, SubjectChoices = "1: fresh OCR", AcceptanceDecision = "Unclear" };
        var recalled = await store.ApplyExactSourceCorrectionsAsync(reimport);
        var manifest = JsonSerializer.Deserialize<List<LearningManifestEvent>>(await File.ReadAllTextAsync(Path.Combine(temp.Path, "learning", "learning-manifest.json")))!;

        Assert.Contains(queue, item => item.ExampleId == latest!.Id && item.Status == "Cancelled");
        Assert.Contains(ledger, item => item.Label == "Undone" && item.SupersedesExampleId == undone.Id);
        Assert.Equal(1, recalled);
        Assert.Equal("Accept", record.AcceptanceDecision);
        Assert.Equal("Unclear", reimport.AcceptanceDecision);
        Assert.Contains(manifest, item => item.Action == "label-undone");
        Assert.True(File.Exists(Path.Combine(temp.Path, "learning", "candidate-invalidated.json")));
    }

    [Fact]
    public async Task ConflictingRevisionRequiresExplicitResolutionAndSupersedesPriorLabels()
    {
        using var temp = new TemporaryDirectory();
        var source = Path.Combine(temp.Path, "source.pdf");
        await File.WriteAllBytesAsync(source, Encoding.UTF8.GetBytes("synthetic PDF bytes"));
        var learning = Path.Combine(temp.Path, "learning");
        var store = new CorrectionLearningStore(learning);
        var record = new StudentRecord
        {
            SourcePath = source, FirstPage = 5, CourseOffered = "G2", GuideVersion = Guide,
            StudentName = "Synthetic Person", PrisonNumber = "P0002", SubjectChoices = "1: OCR text",
            AcceptanceDecision = "Unclear", SubjectRowConfidences = new() { [1] = .2 }
        };
        await store.RecordReviewAsync(record, record.SubjectChoices, "Unclear",
            ["English", "", "", "", "", ""], ["Selected", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed"], "Accept");
        var before = await File.ReadAllLinesAsync(Path.Combine(learning, "corrections.jsonl"));

        var error = await Assert.ThrowsAsync<CorrectionConflictException>(() => store.RecordReviewAsync(record,
            "1: English", "Accept", ["Mathematics", "", "", "", "", ""],
            ["Selected", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed"], "Reject"));
        Assert.Equal(2, error.Conflicts.Count);
        Assert.Equal(before.Length, (await File.ReadAllLinesAsync(Path.Combine(learning, "corrections.jsonl"))).Length);

        await store.RecordReviewAsync(record, "1: English", "Accept", ["Mathematics", "", "", "", "", ""],
            ["Selected", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed", "Unreviewed"], "Reject", resolveConflicts: true);
        var ledger = (await File.ReadAllLinesAsync(Path.Combine(learning, "corrections.jsonl")))
            .Select(line => JsonSerializer.Deserialize<CorrectionExample>(line)!).ToArray();
        var queue = JsonSerializer.Deserialize<List<RegressionWork>>(await File.ReadAllTextAsync(Path.Combine(learning, "regression-queue.json")))!;
        var active = ledger.Where(example => !ledger.Any(other => other.SupersedesExampleId == example.Id) && example.Label != "Undone").ToArray();

        Assert.Equal(4, ledger.Length);
        Assert.Equal("Mathematics", Assert.Single(active, example => example.Kind == "subject").CorrectedValue);
        Assert.Equal("Reject", Assert.Single(active, example => example.Kind == "decision").CorrectedValue);
        Assert.Equal(2, queue.Count(item => item.Status == "Cancelled"));
        Assert.Equal(2, queue.Count(item => item.Status == "Pending"));
    }

    [Fact]
    public async Task PassingSubjectCandidateImprovesHeldOutThenCanRollback()
    {
        using var temp = new TemporaryDirectory();
        var (examples, work) = BuildSubjectDataset(temp.Path, false);
        var evaluator = new CandidateRuleEvaluator(temp.Path);
        var report = await evaluator.BuildAsync(examples, work);

        Assert.True(report.SubjectRecallCandidate > report.SubjectRecallBaseline);
        Assert.True(report.SubjectPrecisionCandidate >= report.SubjectPrecisionBaseline);
        Assert.Equal(5, report.SubjectBlankHeldOut);
        Assert.Equal(0, report.SubjectMissedFilledCandidate);
        Assert.Equal(0, report.LockedSubjectMissedFilledCandidate);
        Assert.Equal(3, report.TrainingExamples);
        Assert.Equal(5, report.LockedSubjectRows);
        Assert.Equal(5, report.SubjectBlankLocked);
        Assert.Equal(report.SubjectBlankFalseBaseline, report.SubjectBlankFalseCandidate);
        var manifest = JsonSerializer.Deserialize<List<LearningManifestEvent>>(await File.ReadAllTextAsync(Path.Combine(temp.Path, "learning-manifest.json")))!;
        Assert.Contains(manifest, item => item.Action == "candidate-built" && item.CorrectionDatasetSha256 == report.CorrectionDatasetSha256 &&
            item.RulesSha256.Length == 64 && item.MetricsSummary.Contains("subject", StringComparison.Ordinal) && item.LabelVersion == "correction-ledger-v1");
        Assert.NotEmpty(report.KnownLimitations);
        await evaluator.PromoteAsync(report.Version);
        var active = JsonSerializer.Deserialize<CandidateRules>(await File.ReadAllTextAsync(Path.Combine(temp.Path, "active-rules.json")))!;
        Assert.True(active.Active);
        Assert.Contains(active.Aliases, alias => alias.CanonicalSubject == "English");
        Assert.True(await evaluator.RollbackAsync());
        var restored = JsonSerializer.Deserialize<CandidateRules>(await File.ReadAllTextAsync(Path.Combine(temp.Path, "active-rules.json")))!;
        Assert.Equal("baseline", restored.Version);
        Assert.Empty(restored.Aliases);
    }

    [Fact]
    public async Task CandidateThatMapsBlankRowsToEnglishCannotPromote()
    {
        using var temp = new TemporaryDirectory();
        var (examples, work) = BuildSubjectDataset(temp.Path, true);
        var evaluator = new CandidateRuleEvaluator(temp.Path);
        var report = await evaluator.BuildAsync(examples, work);

        Assert.True(report.SubjectBlankFalseCandidate > report.SubjectBlankFalseBaseline,
            $"aliases={report.CandidateAliases}; training={report.TrainingExamples}; held={report.HeldOutExamples}; blanks={report.SubjectBlankHeldOut}; false={report.SubjectBlankFalseBaseline}/{report.SubjectBlankFalseCandidate}; rules={await File.ReadAllTextAsync(Path.Combine(temp.Path, "candidate-rules.json"))}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => evaluator.PromoteAsync(report.Version));
        Assert.False(File.Exists(Path.Combine(temp.Path, "active-rules.json")));
    }

    [Fact]
    public async Task SafeDecisionThresholdCandidateMustImproveDevelopmentLockedAndHeldOutSets()
    {
        using var temp = new TemporaryDirectory();
        var (examples, work) = BuildSubjectDataset(temp.Path, false);
        AddSafeImprovingDecisionDataset(examples, work);
        var evaluator = new CandidateRuleEvaluator(temp.Path);
        var report = await evaluator.BuildAsync(examples, work);

        Assert.Equal(0.008, report.DecisionDeltaCandidate, 3);
        Assert.True(report.DecisionCandidateCorrect > report.DecisionBaselineCorrect);
        Assert.True(report.DecisionLockedCandidateCorrect >= report.DecisionLockedBaselineCorrect);
        Assert.Equal(0, report.DecisionLockedFalseAcceptCandidate);
        Assert.Equal(0, report.DecisionLockedFalseRejectCandidate);
        Assert.Empty(report.DeterministicSafetyFailureIds ?? []);

        await evaluator.PromoteAsync(report.Version);
        var active = JsonSerializer.Deserialize<CandidateRules>(await File.ReadAllTextAsync(Path.Combine(temp.Path, "active-rules.json")))!;
        Assert.True(active.Active);
        Assert.Equal(0.008, active.DecisionDeltaThreshold, 3);
        Assert.True(await evaluator.RollbackAsync());
    }

    [Fact]
    public async Task DecisionCandidateWithFalseAcceptRegressionCannotRideAlongWithSubjectImprovement()
    {
        using var temp = new TemporaryDirectory();
        var (examples, work) = BuildSubjectDataset(temp.Path, false);
        AddDecisionDataset(examples, work);
        Assert.Equal(17, examples.Count(example => example.Kind == "decision" && example.Label == "ConfirmedDecision" && (example.CorrectedValue is "Accept" or "Reject" or "Unclear")));
        Assert.Equal(17, work.Count(item => item.Status == "Evaluated" && item.Result?.Contains("acceptScore=") == true));
        Assert.Equal(examples.Count, examples.Count(example => work.Any(item => item.ExampleId == example.Id)));
        Assert.Matches(@"\bacceptScore=[0-9.]+", work.First(item => item.Result?.Contains("acceptScore=") == true).Result!);
        var parseScore = typeof(CandidateRuleEvaluator).GetMethod("ParseScore", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var sampleDecisionWork = work.First(item => item.Result?.Contains("acceptScore=") == true);
        Assert.NotNull(parseScore.Invoke(null, [sampleDecisionWork.Result!, "acceptScore"]));
        Assert.True(parseScore.Invoke(null, [sampleDecisionWork.Result!, "rejectScore"]) is not null, sampleDecisionWork.Result);
        var evaluator = new CandidateRuleEvaluator(temp.Path);
        var report = await evaluator.BuildAsync(examples, work);

        Assert.True(report.CandidateCorrect > report.BaselineCorrect);
        Assert.True(report.DecisionFalseAcceptCandidate > report.DecisionFalseAcceptBaseline,
            $"examples={report.DecisionExamples}/{report.DecisionScoredExamples}; threshold={report.DecisionDeltaBaseline}->{report.DecisionDeltaCandidate}; held={report.DecisionHeldOut}; falseAccept={report.DecisionFalseAcceptBaseline}/{report.DecisionFalseAcceptCandidate}; safety={string.Join(',', report.DeterministicSafetyFailureIds ?? [])}; confusion={string.Join(';', report.DecisionConfusion.Select(pair => $"{pair.Key}={pair.Value}"))}");
        Assert.Contains("borderline-decision-remains-unclear", report.DeterministicSafetyFailureIds ?? []);
        Assert.Equal(6, report.DecisionLockedRows);
        await Assert.ThrowsAsync<InvalidOperationException>(() => evaluator.PromoteAsync(report.Version));
        Assert.False(File.Exists(Path.Combine(temp.Path, "active-rules.json")));
    }

    private static (List<CorrectionExample> Examples, List<RegressionWork> Work) BuildSubjectDataset(string root, bool poisonBlank)
    {
        var examples = new List<CorrectionExample>();
        var work = new List<RegressionWork>();
        foreach (var group in GroupsForSplit("subject-train", "development", 3)) AddSubject(examples, work, root, group, "ConfirmedSubject", "English", "Englshh");
        foreach (var group in GroupsForSplit("subject-locked", "locked", 5)) AddSubject(examples, work, root, group, "ConfirmedSubject", "English", "Englshh");
        foreach (var group in GroupsForSplit("subject-held", "held-out", 5)) AddSubject(examples, work, root, group, "ConfirmedSubject", "English", "Englshh");
        foreach (var group in GroupsForSplit("blank-locked", "locked", 5)) AddSubject(examples, work, root, group, "ConfirmedBlank", "", poisonBlank ? "Englshh" : "<empty>");
        foreach (var group in GroupsForSplit("blank-held", "held-out", 5)) AddSubject(examples, work, root, group, "ConfirmedBlank", "", poisonBlank ? "Englshh" : "<empty>");
        return (examples, work);
    }

    private static void AddSubject(List<CorrectionExample> examples, List<RegressionWork> work, string root,
        string identity, string label, string expected, string prediction)
    {
        var id = Guid.NewGuid();
        var isBlank = label == "ConfirmedBlank";
        var example = new CorrectionExample(id, id.ToString("N"), id, 1, 1, "subject", "raw original", expected,
            label, "G2", "test-rule", Path.Combine(root, "synthetic.pdf"), DateTimeOffset.UtcNow,
            SourceDocumentSha256: Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))),
            GuideVersion: Guide, EvaluationGroupHash: identity);
        examples.Add(example);
        var value = prediction == "<empty>" ? "" : prediction;
        work.Add(new RegressionWork(id, DateTimeOffset.UtcNow, "Evaluated",
            $"Fresh OCR: {value}; expected: {expected}; match: false; rowScore=0.950000; minimum page score: 0.950."));
    }

    private static void AddDecisionDataset(List<CorrectionExample> examples, List<RegressionWork> work)
    {
        void Add(string group, string actual, double accept, double reject)
        {
            var id = Guid.NewGuid();
            examples.Add(new CorrectionExample(id, id.ToString("N"), id, 1, 0, "decision", "Unclear", actual,
                "ConfirmedDecision", "G2", "test-rule", Path.Combine(group, "form.pdf"), DateTimeOffset.UtcNow,
                EvaluationGroupHash: group));
            work.Add(new RegressionWork(id, DateTimeOffset.UtcNow, "Evaluated",
                $"Fresh decision output: Unclear; expected: {actual}; match: false; acceptScore={accept:F6}; rejectScore={reject:F6}."));
        }

        var train = GroupsForSplit("decision-train", "development", 5);
        Add(train[0], "Accept", .015, .010);
        Add(train[1], "Accept", .015, .010);
        Add(train[2], "Accept", .015, .010);
        Add(train[3], "Reject", .010, .030);
        Add(train[4], "Unclear", .007, .002);
        var locked = GroupsForSplit("decision-locked", "locked", 6);
        Add(locked[0], "Accept", .030, .010);
        Add(locked[1], "Accept", .030, .010);
        Add(locked[2], "Reject", .010, .030);
        Add(locked[3], "Reject", .010, .030);
        Add(locked[4], "Unclear", .007, .002);
        Add(locked[5], "Unclear", .007, .002);
        var test = GroupsForSplit("decision-test", "held-out", 6);
        Add(test[0], "Accept", .030, .010);
        Add(test[1], "Accept", .015, .010);
        Add(test[2], "Reject", .010, .030);
        Add(test[3], "Reject", .009, .004); // lowering the threshold creates a false accept
        Add(test[4], "Reject", .010, .030);
        Add(test[5], "Unclear", .007, .002);
    }

    private static void AddSafeImprovingDecisionDataset(List<CorrectionExample> examples, List<RegressionWork> work)
    {
        void Add(string group, string actual, double accept, double reject)
        {
            var id = Guid.NewGuid();
            examples.Add(new CorrectionExample(id, id.ToString("N"), id, 1, 0, "decision", "Unclear", actual,
                "ConfirmedDecision", "G2", "test-rule", Path.Combine(group, "form.pdf"), DateTimeOffset.UtcNow,
                EvaluationGroupHash: group));
            work.Add(new RegressionWork(id, DateTimeOffset.UtcNow, "Evaluated",
                $"Fresh decision output: Unclear; expected: {actual}; match: false; acceptScore={accept:F6}; rejectScore={reject:F6}."));
        }

        var train = GroupsForSplit("safe-decision-train", "development", 5);
        Add(train[0], "Accept", .030, .010);
        Add(train[1], "Accept", .030, .010);
        Add(train[2], "Reject", .010, .030);
        Add(train[3], "Reject", .010, .030);
        Add(train[4], "Unclear", .015, .008); // the baseline threshold classifies this as Accept

        var locked = GroupsForSplit("safe-decision-locked", "locked", 6);
        Add(locked[0], "Accept", .030, .010);
        Add(locked[1], "Accept", .030, .010);
        Add(locked[2], "Reject", .010, .030);
        Add(locked[3], "Reject", .010, .030);
        Add(locked[4], "Unclear", .015, .008);
        Add(locked[5], "Unclear", .007, .002);

        var held = GroupsForSplit("safe-decision-held", "held-out", 6);
        Add(held[0], "Accept", .030, .010);
        Add(held[1], "Accept", .030, .010);
        Add(held[2], "Reject", .010, .030);
        Add(held[3], "Reject", .010, .030);
        Add(held[4], "Unclear", .015, .008);
        Add(held[5], "Unclear", .007, .002);
    }

    private static string[] GroupsForSplit(string prefix, string partition, int count)
    {
        bool InPartition(string value)
        {
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("person|" + value)));
            var bucket = Convert.ToInt32(digest[..2], 16) % 10;
            return partition switch
            {
                "development" => bucket < 6,
                "locked" => bucket is 6 or 7,
                "held-out" => bucket >= 8,
                _ => false
            };
        }
        var result = new List<string>();
        for (var candidate = 0; result.Count < count; candidate++)
        {
            var value = $"{prefix}-{candidate}";
            if (InPartition(value)) result.Add(value);
        }
        return result.ToArray();
    }

    private sealed class BlockingRecognizer : ISubjectOcrRecognizer
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyDictionary<int, SubjectPageResult>> RecognizeAsync(string pdfPath,
            IReadOnlyCollection<int> pageNumbers, CancellationToken token,
            IReadOnlyDictionary<int, int[]>? evidenceRows = null)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new Dictionary<int, SubjectPageResult>();
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "phase4a-tests-" + Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
