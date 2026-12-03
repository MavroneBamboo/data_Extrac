using AcceptanceFormExtractor.Models;

namespace AcceptanceFormExtractor.Services;

/// <summary>Fixed deterministic safety checks that run against every rule candidate before promotion.</summary>
public static class CandidateSafetySuite
{
    private const string GuideClassic = "AY2027-G2G3-CLASSIC-H1-AND";
    private const string GuideComputing = "AY2027-G2G3-COMPUTING-H1-ANDOR";

    private static readonly (string Id, string Raw, string Level, int Slot, string Guide, string Expected)[] SubjectCases =
    [
        ("g2-english-usual-slot", "Englsh", "G2", 1, GuideClassic, "English"),
        ("g2-math-usual-slot", "Math", "G2", 2, GuideClassic, "Mathematics"),
        ("g2-english-unusual-slot", "English", "G2", 5, GuideClassic, "English"),
        ("g2-math-unusual-slot", "Mathematics", "G2", 1, GuideClassic, "Mathematics"),
        ("g2-other-at-english-position", "Humanities", "G2", 1, GuideComputing, "Humanities"),
        ("g2-other-at-math-position", "Science", "G2", 2, GuideComputing, "Science"),
        ("g3-business", "Business Studies", "G3", 1, GuideClassic, "Business Studies"),
        ("g3-humanities", "Humanities", "G3", 2, GuideClassic, "Humanities"),
        ("a-level-h1-economics", "H1 Economics", "A LEVEL", 3, GuideClassic, "H1 Economics"),
        ("a-level-h1-mathematics", "H1 Mathematics", "A LEVEL", 4, GuideClassic, "H1 Mathematics"),
        ("a-level-h2-accounting", "H2 Principles of Accounting", "A LEVEL", 2, GuideClassic, "H2 Principles of Accounting"),
        ("a-level-h2-management", "H2 Management of Business", "A LEVEL", 3, GuideClassic, "H2 Management of Business"),
        ("mother-tongue-chinese", "Chinese", "G2", 5, GuideClassic, "Mother Tongue - Chinese"),
        ("mother-tongue-malay", "Malay", "G3", 5, GuideComputing, "Mother Tongue - Malay"),
        ("mother-tongue-tamil", "Tamil", "G2", 6, GuideClassic, "Mother Tongue - Tamil")
    ];

    public static string? NormalizeCandidate(string? raw, string? level, int slot, string? guideVersion,
        IReadOnlyDictionary<string, string> aliases)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return null;
        var key = CandidateRuleEvaluator.ContextKeyFor(raw, level, slot, guideVersion);
        return aliases.TryGetValue(key, out var canonical)
            ? SubjectNormalizer.Normalize(canonical, level)
            : SubjectNormalizer.Normalize(raw, level);
    }

    public static IReadOnlyList<string> Evaluate(IReadOnlyDictionary<string, string> aliases, double decisionThreshold)
    {
        var failures = new List<string>();
        foreach (var test in SubjectCases)
        {
            var actual = NormalizeCandidate(test.Raw, test.Level, test.Slot, test.Guide, aliases);
            if (!string.Equals(actual, test.Expected, StringComparison.OrdinalIgnoreCase)) failures.Add(test.Id);
        }

        if (NormalizeCandidate("", "G2", 1, GuideClassic, aliases) is not null) failures.Add("confirmed-blank-remains-blank");
        if (NormalizeCandidate("[UNREADABLE]", "G2", 1, GuideClassic, aliases) is not null) failures.Add("unreadable-row-remains-unclassified");

        // A unique correction in one context must not escape its guide, offered level, or row.
        var marker = "phase4aisolationtoken";
        var isolatedAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [CandidateRuleEvaluator.ContextKeyFor(marker, "G2", 1, GuideClassic)] = "English"
        };
        if (NormalizeCandidate(marker, "G2", 1, GuideClassic, isolatedAliases) != "English" ||
            NormalizeCandidate(marker, "G3", 1, GuideClassic, isolatedAliases) is not null ||
            NormalizeCandidate(marker, "G2", 2, GuideClassic, isolatedAliases) is not null ||
            NormalizeCandidate(marker, "G2", 1, GuideComputing, isolatedAliases) is not null)
            failures.Add("guide-level-slot-alias-isolation");

        if (ClassifyDecision(0.030, 0.004, decisionThreshold) != "Accept") failures.Add("clear-accept-preserved");
        if (ClassifyDecision(0.004, 0.030, decisionThreshold) != "Reject") failures.Add("clear-reject-preserved");
        if (ClassifyDecision(0, 0, decisionThreshold) != "Unclear") failures.Add("blank-decision-remains-unclear");
        if (ClassifyDecision(0.015, 0.014, decisionThreshold) != "Unclear") failures.Add("ambiguous-decision-remains-unclear");
        if (ClassifyDecision(0.009, 0.004, decisionThreshold) != "Unclear") failures.Add("borderline-decision-remains-unclear");

        var lowConfidence = new StudentRecord
        {
            Confidence = 1, CourseOffered = "G2", AcceptanceDecision = "Accept", SubjectChoices = "1: English",
            SubjectConfidence = 1, SubjectMinimumConfidence = 0.20
        };
        if (ReviewStatusEvaluator.Evaluate(lowConfidence) != "Needs review") failures.Add("low-confidence-row-still-needs-review");
        return failures;
    }

    private static string ClassifyDecision(double accept, double reject, double minimumDelta)
    {
        var high = Math.Max(accept, reject);
        var low = Math.Min(accept, reject);
        if (high < 0.008 || high - low < minimumDelta || high < low * 1.75) return "Unclear";
        return accept > reject ? "Accept" : "Reject";
    }
}
