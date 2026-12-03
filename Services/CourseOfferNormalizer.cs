using System.Text.RegularExpressions;

namespace AcceptanceFormExtractor.Services;

public static class CourseOfferNormalizer
{
    public const string WplnLabel = "Work Place Literacy and Numeracy (WPLN)";

    public static string Normalize(string? value)
    {
        var text = value ?? "";
        if (Regex.IsMatch(text,
                @"(?i)\bW\s*P\s*L\s*N\b|\bWORK\s*PLACE\s+LITERACY\s+(?:AND|&)\s+NUMERACY\b|\bWORKPLACE\s+LITERACY\s+(?:AND|&)\s+NUMERACY\b"))
            return WplnLabel;
        if (Regex.IsMatch(text, @"(?i)\bA\s*[- ]?\s*LEVEL\b")) return "A LEVEL";
        var offered = Regex.Match(text, @"(?i)\bG\s*([123])\b");
        return offered.Success ? "G" + offered.Groups[1].Value : "";
    }

    public static string NormalizeCell(string? value, bool offeredCell = false)
    {
        var normalized = Normalize(value);
        if (normalized.Length > 0) return normalized;

        var text = value ?? "";
        var courseCellContext = offeredCell || Regex.IsMatch(text, @"(?i)course\s+offered|prison\s+school|\boffered\b");
        if (courseCellContext)
        {
            // Scanned labels can confuse a printed G with 6 in the dedicated cell.
            var confusedLevel = Regex.Match(text, @"(?i)(?<![\p{L}\p{N}])6\s*([123])(?!\d)");
            if (confusedLevel.Success) return "G" + confusedLevel.Groups[1].Value;
        }

        var hasLevel = Regex.IsMatch(text, @"(?i)\bLEVEL\b");
        var hasGLevel = Regex.IsMatch(text, @"(?i)\bG\s*[123]\b");
        return hasLevel && !hasGLevel && courseCellContext ? "A LEVEL" : "";
    }

    public static string Code(string? value)
    {
        var normalized = Normalize(value);
        return normalized == WplnLabel ? "WPLN" : normalized;
    }

    public static bool IsSupported(string? value) => Code(value) is "G1" or "G2" or "G3" or "A LEVEL" or "WPLN";

    public static bool IsClassified(string? value) => Code(value) is "G2" or "G3" or "A LEVEL" or "WPLN";
}
