using System.Text.RegularExpressions;

namespace AcceptanceFormExtractor.Services;

/// <summary>Identifies only guide variants supported by their printed catalog markers.</summary>
public static class GuideVersionDetector
{
    public static bool HasCatalogHeader(string? text)
    {
        // OCR can emit table columns in different orders.
        var compact = Regex.Replace((text ?? "").ToUpperInvariant(), @"[^A-Z]", "");
        return compact.Contains("CORESUBJECT", StringComparison.Ordinal) &&
               compact.Contains("ELECTIVE", StringComparison.Ordinal) &&
               compact.Contains("CHOICE", StringComparison.Ordinal);
    }

    public static string Detect(string? text)
    {
        var compact = Regex.Replace((text ?? "").ToUpperInvariant(), @"[^A-Z0-9]+", " ");
        var hasGceGuide = compact.Contains("G2", StringComparison.Ordinal) &&
                          compact.Contains("G3", StringComparison.Ordinal) &&
                          compact.Contains("SUBJECT", StringComparison.Ordinal);
        if (!hasGceGuide) return "unresolved";
        var catalog = compact.Contains("COMPUTING", StringComparison.Ordinal) ? "COMPUTING" :
            compact.Contains("HUMANITIES", StringComparison.Ordinal) && compact.Contains("MOTHER TONGUE", StringComparison.Ordinal) ? "CLASSIC" : "";
        if (catalog.Length == 0) return "unresolved";
        var h1AndOr = Regex.IsMatch(compact, @"H1.{0,80}AND OR|H1.{0,80}AND / OR");
        var h1And = Regex.IsMatch(compact, @"H1.{0,80}AND") && !h1AndOr;
        if (!h1And && !h1AndOr) return "unresolved";
        return $"AY2027-G2G3-{catalog}-H1-{(h1AndOr ? "ANDOR" : "AND")}";
    }
}
