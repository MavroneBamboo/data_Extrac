using System.Text.RegularExpressions;
using AcceptanceFormExtractor.Models;

namespace AcceptanceFormExtractor.Services;

public static class ReviewStatusEvaluator
{
    public const double SubjectRowReviewThreshold = 0.80;

    public static string Evaluate(StudentRecord record)
    {
        if (record.Confidence < 0.999 || !HasRequiredCourseAndDecision(record))
            return "Needs review";

        var subjects = (record.SubjectChoices ?? "")
            .Split([';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select((subject, index) => (Text: Regex.Replace(subject, @"^\s*[1-6]\s*[:.)-]?\s*", "").Trim(),
                Slot: int.TryParse(Regex.Match(subject, @"^\s*([1-6])").Groups[1].Value, out var slot) ? slot : index + 1))
            .Where(subject => subject.Text.Length > 1 && !subject.Text.Equals("[BLANK]", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (subjects.Length == 0 || subjects.Any(subject => SubjectNormalizer.Normalize(subject.Text, record.CourseOffered, subject.Slot, record.GuideVersion) is null))
            return "Needs review";
        if (SubjectNormalizer.GetDuplicateSubjectSlots(record.SubjectChoices, record.CourseOffered, record.GuideVersion).Count > 0)
            return "Needs review";

        // The existing stored average is not enough to prove every row clears
        // the threshold. A positive average with no row minimum is an older record.
        if (record.SubjectConfidence > 0 &&
            (record.SubjectMinimumConfidence <= 0 || record.SubjectMinimumConfidence < SubjectRowReviewThreshold))
            return "Needs review";

        return "Ready to verify";
    }

    private static bool HasRequiredCourseAndDecision(StudentRecord record)
    {
        var level = (record.CourseOffered ?? "").Trim().ToUpperInvariant();
        var supportedLevel = level is "G1" or "G2" or "G3" or "A LEVEL";
        var decision = record.AcceptanceDecision is "Accept" or "Reject";
        return supportedLevel && decision;
    }
}
