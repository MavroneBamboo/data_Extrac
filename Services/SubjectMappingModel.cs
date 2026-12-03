using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AcceptanceFormExtractor.Services;

/// <summary>Offline character n-gram Naive Bayes model for mapping OCR text to catalog subjects.</summary>
public sealed record SubjectMappingModel(
    string Version,
    string Algorithm,
    int TrainingExamples,
    int VocabularySize,
    Dictionary<string, int> LabelCounts,
    Dictionary<string, Dictionary<string, int>> FeatureCountsByLabel,
    Dictionary<string, int> FeatureTotals,
    string CorrectionDatasetSha256)
{
    public const int MinimumTrainingExamples = 30;
    public const int MinimumExamplesPerSubject = 3;
    public const double MinimumConfidence = 0.70;
    public const double MinimumMargin = 0.15;

    public static SubjectMappingModel? Train(IEnumerable<SubjectMappingTrainingExample> source, string datasetSha256)
    {
        var rows = source
            .Select(row => row with
            {
                Text = CleanText(row.Text),
                Label = SubjectNormalizer.Normalize(row.Label, row.OfferedLevel) ?? ""
            })
            .Where(row => row.Text.Length >= 2 && row.Slot is >= 1 and <= 6 && row.Label.Length > 0)
            .ToArray();

        var eligibleLabels = rows.GroupBy(row => row.Label, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= MinimumExamplesPerSubject)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        rows = rows.Where(row => eligibleLabels.Contains(row.Label)).ToArray();
        if (rows.Length < MinimumTrainingExamples || eligibleLabels.Count < 3) return null;

        var labelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var featureCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var featureTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var vocabulary = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in rows)
        {
            labelCounts[row.Label] = labelCounts.GetValueOrDefault(row.Label) + 1;
            if (!featureCounts.TryGetValue(row.Label, out var counts))
                featureCounts[row.Label] = counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var feature in Features(row.Text, row.OfferedLevel, row.Slot, row.GuideVersion))
            {
                counts[feature] = counts.GetValueOrDefault(feature) + 1;
                featureTotals[row.Label] = featureTotals.GetValueOrDefault(row.Label) + 1;
                vocabulary.Add(feature);
            }
        }

        return new SubjectMappingModel(
            "char-ngram-nb-v1",
            "Multinomial Naive Bayes; character 2-4 grams plus course, row and guide context",
            rows.Length,
            vocabulary.Count,
            labelCounts,
            featureCounts,
            featureTotals,
            datasetSha256);
    }

    public SubjectMappingPrediction? Predict(string? text, string? offeredLevel, int slot, string? guideVersion)
    {
        var clean = CleanText(text ?? "");
        if (clean.Length < 2 || LabelCounts.Count < 2 || VocabularySize < 1) return null;
        var guide = NormalizeContext(guideVersion);
        var hasGuideFeature = guide.Length > 0 && guide != "unresolved" &&
            FeatureCountsByLabel.Values.Any(counts => counts.ContainsKey($"guide:{guide}"));
        var features = Features(clean, offeredLevel ?? "", slot, hasGuideFeature ? guideVersion ?? "" : "unresolved");
        if (features.Count == 0) return null;

        var totalExamples = LabelCounts.Values.Sum();
        var logScores = new List<(string Label, double Score)>(LabelCounts.Count);
        foreach (var (label, labelCount) in LabelCounts)
        {
            var counts = FeatureCountsByLabel.GetValueOrDefault(label) ?? [];
            var denominator = FeatureTotals.GetValueOrDefault(label) + VocabularySize;
            var score = Math.Log((labelCount + 1d) / (totalExamples + LabelCounts.Count));
            foreach (var feature in features)
                score += Math.Log((counts.GetValueOrDefault(feature) + 1d) / denominator);
            logScores.Add((label, score));
        }

        var ordered = logScores.OrderByDescending(item => item.Score).ToArray();
        var max = ordered[0].Score;
        var probabilities = ordered.Select(item => Math.Exp(item.Score - max)).ToArray();
        var probabilityTotal = probabilities.Sum();
        var confidence = probabilities[0] / probabilityTotal;
        var runnerUp = ordered.Length > 1 ? probabilities[1] / probabilityTotal : 0;
        return new SubjectMappingPrediction(ordered[0].Label, confidence, confidence - runnerUp);
    }

    public bool TrySuggest(string? text, string? offeredLevel, int slot, string? guideVersion,
        out SubjectMappingPrediction prediction)
    {
        prediction = null!;
        var result = Predict(text, offeredLevel, slot, guideVersion);
        if (result is null || result.Confidence < MinimumConfidence || result.Margin < MinimumMargin)
            return false;

        var catalogMatch = SubjectNormalizer.Normalize(result.Label, offeredLevel);
        if (catalogMatch is null) return false;
        prediction = result with { Label = catalogMatch };
        return true;
    }

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });

    private static HashSet<string> Features(string value, string level, int slot, string guide)
    {
        var compact = CleanText(value);
        var padded = $"^{compact}$";
        var features = new HashSet<string>(StringComparer.Ordinal)
        {
            $"level:{NormalizeContext(level)}",
            $"slot:{slot}",
        };
        var normalizedGuide = NormalizeContext(guide);
        if (normalizedGuide.Length > 0 && normalizedGuide != "unresolved")
            features.Add($"guide:{normalizedGuide}");

        for (var size = 2; size <= 4; size++)
            for (var index = 0; index <= padded.Length - size; index++)
                features.Add($"char{size}:{padded.Substring(index, size)}");
        return features;
    }

    private static string CleanText(string value) =>
        Regex.Replace(value.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), @"[^\p{L}\p{N}]", "");

    private static string NormalizeContext(string? value) =>
        Regex.Replace((value ?? "").Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
}

public sealed record SubjectMappingTrainingExample(string Text, string OfferedLevel, int Slot, string GuideVersion, string Label);
public sealed record SubjectMappingPrediction(string Label, double Confidence, double Margin);
