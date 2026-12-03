using System.Text.RegularExpressions;
using System.Text.Json;
using AcceptanceFormExtractor.Models;

namespace AcceptanceFormExtractor.Services;

public static class SubjectNormalizer
{
    private static IReadOnlyDictionary<string, string> _activeAliases = LoadActiveAliases();
    private static SubjectMappingModel? _reviewSuggestionModel = LoadReviewSuggestionModel();
    private static readonly string[] G2Subjects = [
        "English", "Mathematics", "Science", "Principles of Accounts", "Humanities", "Additional Mathematics", "Computing", "Economics", "Business Studies",
        "Mother Tongue - Chinese", "Mother Tongue - Malay", "Mother Tongue - Tamil"];
    private static readonly string[] G3Subjects = [
        "English", "Mathematics", "Principles of Accounts", "Science", "Business Studies", "Economics", "Humanities", "Additional Mathematics", "Computing",
        "Mother Tongue - Chinese", "Mother Tongue - Malay", "Mother Tongue - Tamil"];
    private static readonly string[] ALevelSubjects = [
        "General Paper", "Principles of Accounts", "Accounting", "Management of Business", "Mathematics", "Economics",
        "H2 Principles of Accounting", "H2 Management of Business", "H2 Mathematics", "H2 Economics",
        "H1 Economics", "H1 Mathematics", "H1 Physics",
        "Mother Tongue - Chinese", "Mother Tongue - Malay", "Mother Tongue - Tamil"];

    public static void ReloadLearnedAliases()
    {
        Volatile.Write(ref _activeAliases, LoadActiveAliases());
        Volatile.Write(ref _reviewSuggestionModel, LoadReviewSuggestionModel());
    }

    public static string GetActiveRuleVersion(string? learningDirectory = null)
    {
        try
        {
            var root = learningDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AcceptanceFormExtractor", "learning");
            var path = Path.Combine(root, "active-rules.json");
            if (!File.Exists(path)) return "baseline";
            var rules = JsonSerializer.Deserialize<LearnedRules>(File.ReadAllText(path));
            return rules is { Active: true } && !string.IsNullOrWhiteSpace(rules.Version) ? rules.Version : "baseline";
        }
        catch { return "baseline"; }
    }

    /// <summary>Canonical selections transcribed from the typed subject catalog on guide page 2.</summary>
    public static IReadOnlyList<string> GetKnownSubjects(string? offeredLevel)
    {
        var level = CourseOfferNormalizer.Code(offeredLevel);
        return level switch
        {
            "G2" => G2Subjects,
            "G3" => G3Subjects,
            "A LEVEL" => ALevelSubjects,
            "WPLN" => G2Subjects.Concat(G3Subjects).Concat(ALevelSubjects).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            // An unknown or unresolved course must not hide possible catalog choices from the reviewer.
            _ => G2Subjects.Concat(G3Subjects).Concat(ALevelSubjects).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    public static IReadOnlyList<int> GetDuplicateSubjectSlots(string? subjectChoices, string? offeredLevel, string? guideVersion)
    {
        var slots = new List<(int Slot, string Subject)>();
        var fallbackSlot = 0;
        foreach (var part in (subjectChoices ?? "").Split([';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(part, @"^\s*([1-6])\s*[:.)-]?\s*(.*)$");
            var slot = match.Success && int.TryParse(match.Groups[1].Value, out var parsed) ? parsed : Math.Min(++fallbackSlot, 6);
            fallbackSlot = Math.Max(fallbackSlot, slot);
            var text = match.Success ? match.Groups[2].Value.Trim() : part.Trim();
            if (text.Length <= 1 || text.Equals("[BLANK]", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("[UNREADABLE]", StringComparison.OrdinalIgnoreCase)) continue;
            var canonical = Normalize(text, offeredLevel, slot, guideVersion);
            if (canonical is not null) slots.Add((slot, canonical));
        }

        return slots.GroupBy(item => item.Subject, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(item => item.Slot))
            .Distinct().Order().ToArray();
    }

    public static string? Normalize(string? value, string? offeredLevel, int slot, string? guideVersion = null)
    {
        var text = Regex.Replace(value ?? "", @"^\s*[1-6]\s*[:.)-]?\s*", "").Trim();
        if (text.Length == 0) return null;
        return Normalize(text, offeredLevel);
    }

    /// <summary>Returns a learned reviewer suggestion; it never changes OCR results or report normalization.</summary>
    public static bool TryGetLearnedSuggestion(string? value, string? offeredLevel, int slot, string? guideVersion, out string suggestion)
    {
        suggestion = "";
        var text = Regex.Replace(value ?? "", @"^\s*[1-6]\s*[:.)-]?\s*", "").Trim();
        var guide = (guideVersion ?? "unresolved").Trim().ToUpperInvariant();
        if (text.Length == 0 || slot is < 1 or > 6) return false;
        if (guide != "UNRESOLVED")
        {
            var key = $"{guide}|{Regex.Replace(offeredLevel ?? "", @"\s+", " ").Trim().ToUpperInvariant()}|{slot}|{Compact(text)}";
            if (Volatile.Read(ref _activeAliases).TryGetValue(key, out var learned))
            {
                suggestion = Normalize(learned, offeredLevel) ?? "";
                if (suggestion.Length > 0) return true;
            }
        }

        var model = Volatile.Read(ref _reviewSuggestionModel);
        if (model?.TrySuggest(text, offeredLevel, slot, guide, out var prediction) != true) return false;
        suggestion = prediction.Label;
        return suggestion.Length > 0;
    }

    /// <summary>Applies only strong learned subject matches to non-empty OCR rows; it never fills blanks.</summary>
    public static int ApplyAutomaticSuggestions(StudentRecord record)
    {
        var slots = new Dictionary<int, string>();
        var unnumbered = new List<string>();
        foreach (var part in (record.SubjectChoices ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(part, @"^\s*([1-6])\s*[:.)-]?\s*(.*)$");
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var slot))
            {
                unnumbered.Add(part);
                continue;
            }
            slots[slot] = match.Groups[2].Value.Trim();
        }

        var learnedSlots = new List<int>();
        foreach (var (slot, observed) in slots.ToArray())
        {
            if (observed.Length < 2 || observed.Equals("[BLANK]", StringComparison.OrdinalIgnoreCase) ||
                observed.Equals("[UNREADABLE]", StringComparison.OrdinalIgnoreCase)) continue;

            var guide = (record.GuideVersion ?? "unresolved").Trim().ToUpperInvariant();
            var key = $"{guide}|{Regex.Replace(record.CourseOffered ?? "", @"\s+", " ").Trim().ToUpperInvariant()}|{slot}|{Compact(observed)}";
            string? suggestion = null;
            if (guide != "UNRESOLVED" && Volatile.Read(ref _activeAliases).TryGetValue(key, out var learnedAlias))
                suggestion = Normalize(learnedAlias, record.CourseOffered);

            if (suggestion is null)
            {
                var prediction = Volatile.Read(ref _reviewSuggestionModel)?.Predict(observed, record.CourseOffered, slot, record.GuideVersion);
                // Use a higher bar for automatic extraction than for an optional review suggestion.
                if (prediction is { Confidence: >= 0.85, Margin: >= 0.25 })
                    suggestion = Normalize(prediction.Label, record.CourseOffered);
            }

            if (suggestion is null || string.Equals(suggestion, observed, StringComparison.OrdinalIgnoreCase)) continue;
            slots[slot] = suggestion;
            learnedSlots.Add(slot);
        }

        if (learnedSlots.Count == 0) return 0;
        record.SubjectChoices = string.Join("; ", slots.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}: {pair.Value}").Concat(unnumbered));
        record.LearnedSubjectSlots = learnedSlots.Order().ToArray();
        record.ReviewStatus = ReviewStatusEvaluator.Evaluate(record);
        return learnedSlots.Count;
    }

    private static IReadOnlyDictionary<string, string> LoadActiveAliases()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcceptanceFormExtractor", "learning", "active-rules.json");
            if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rules = JsonSerializer.Deserialize<LearnedRules>(File.ReadAllText(path));
            return rules is { Active: true } ? rules.Aliases.ToDictionary(item => item.ContextKey, item => item.CanonicalSubject, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch { return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); }
    }

    private static SubjectMappingModel? LoadReviewSuggestionModel()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AcceptanceFormExtractor", "learning", "subject-mapping-active.json");
            if (!File.Exists(path)) return null;
            var model = JsonSerializer.Deserialize<SubjectMappingModel>(File.ReadAllText(path));
            return model is { TrainingExamples: >= SubjectMappingModel.MinimumTrainingExamples, VocabularySize: > 0 }
                ? model
                : null;
        }
        catch { return null; }
    }

    private static string Compact(string value) => Regex.Replace(value.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
    private sealed record LearnedRules(string Version, bool Active, CandidateAlias[] Aliases);

    // Transcribed from the repeated, typed page 2 subject guide. Page 2 is a
    // reference catalog, not a student response page, so it is never OCR'd per form.
    private static readonly (string Canonical, string[] Aliases, int Distance)[] FuzzySubjects =
    [
        ("English", ["english"], 1),
        ("Mathematics", ["mathematics", "maths", "math"], 1),
        ("Science", ["science", "physics", "biology"], 1),
        ("Principles of Accounts", ["principlesofaccounts", "principlesofaccount", "accounting", "poa"], 2),
        ("Business Studies", ["businessstudies", "business"], 2),
        ("Humanities", ["humanities"], 2),
        ("Computing", ["computing"], 2),
        ("Economics", ["economics"], 2),
        ("Additional Mathematics", ["additionalmathematics", "additionalmaths", "addmath", "addmaths", "amaths"], 2),
        ("General Paper", ["generalpaper", "gp"], 1)
    ];

    public static string? Normalize(string? value)
    {
        var text = Regex.Replace(value ?? "", @"^\s*[1-6]\s*[:.)-]?\s*", "").Trim();
        text = Regex.Replace(text, @"\s+", " ");
        if (text.Length is < 2 or > 80 || Regex.IsMatch(text,
                @"(?i)see reverse|for guide|subject choices|request|appeal|course offered|course applied|correctional|prison no|institution|applicant|witness|signature|to be filled|expected to|course of studies|misconduct|date"))
            return null;

        if (Regex.IsMatch(text, @"(?i)\bH\s*2\b.*\b(principles? of )?(accounts?|accounting)\b")) return "H2 Principles of Accounting";
        if (Regex.IsMatch(text, @"(?i)\bH\s*2\b.*\b(management of business|mob)\b")) return "H2 Management of Business";
        if (Regex.IsMatch(text, @"(?i)\bH\s*2\b.*\b(math|mathematics)\b")) return "H2 Mathematics";
        if (Regex.IsMatch(text, @"(?i)\bH\s*2\b.*\beconomics?\b")) return "H2 Economics";
        if (Regex.IsMatch(text, @"(?i)\bH\s*1\b.*\beconomics?\b")) return "H1 Economics";
        if (Regex.IsMatch(text, @"(?i)\bH\s*1\b.*\bmaths?\b|\bH\s*1\b.*\bmathematics\b")) return "H1 Mathematics";
        if (Regex.IsMatch(text, @"(?i)\bH\s*1\b.*\bphysics\b")) return "H1 Physics";
        if (Regex.IsMatch(text, @"(?i)\b(general paper|gp)\b")) return "General Paper";
        if (Regex.IsMatch(text, @"(?i)\b(additional mathematics|additional maths|a\.?\s*maths?)\b")) return "Additional Mathematics";
        if (Regex.IsMatch(text, @"(?i)\b(science|physics|biology)\b")) return "Science";
        if (Regex.IsMatch(text, @"(?i)\b(principles? of accounts?|accounting|poa)\b")) return "Principles of Accounts";
        if (Regex.IsMatch(text, @"(?i)\b(business studies|business)\b")) return "Business Studies";
        if (Regex.IsMatch(text, @"(?i)\bhumanities\b")) return "Humanities";
        if (Regex.IsMatch(text, @"(?i)\bcomputing\b")) return "Computing";
        if (Regex.IsMatch(text, @"(?i)\beconomics?\b")) return "Economics";
        if (Regex.IsMatch(text, @"(?i)\benglish\b")) return "English";
        if (Regex.IsMatch(text, @"(?i)\b(mathematics|maths?)\b")) return "Mathematics";

        var compact = Regex.Replace(text, @"[^a-z]", "", RegexOptions.IgnoreCase).ToLowerInvariant();
        if (compact is "eng" or "engl" or "el" or "elang") return "English";
        if (compact == "sci") return "Science";
        if (compact is "hum" or "ss" or "geo" or "geog") return "Humanities";
        if (compact is "econ" or "econs") return "Economics";
        if (compact is "biz" or "bizstudies") return "Business Studies";
        if (compact is "emath" or "emaths" or "emathematics") return "Mathematics";
        if (compact is "cl" or "chi") return "Mother Tongue - Chinese";
        if (compact is "ml" or "mly") return "Mother Tongue - Malay";
        if (compact is "tl" or "tamil") return "Mother Tongue - Tamil";
        var fuzzyMatches = FuzzySubjects.Select(subject =>
                (subject.Canonical, Distance: subject.Aliases.Min(alias => EditDistance(compact, alias))))
            .Where(match => match.Distance <= FuzzySubjects.First(subject => subject.Canonical == match.Canonical).Distance)
            .OrderBy(match => match.Distance).ToList();
        if (fuzzyMatches.Count > 0 && (fuzzyMatches.Count == 1 || fuzzyMatches[0].Distance < fuzzyMatches[1].Distance))
            return fuzzyMatches[0].Canonical;

        if (compact.Contains("melayu", StringComparison.Ordinal) || compact.Contains("bahasamalay", StringComparison.Ordinal))
            return "Mother Tongue - Malay";

        var language = Regex.Match(text, @"(?i)\b(chinese|mandarin|malay|tamil|urdu)\b");
        if (!language.Success)
        {
            var words = Regex.Matches(text, @"[A-Za-z]+").Select(match => match.Value).ToArray();
            foreach (var candidate in words)
            {
                var match = new[] { "chinese", "mandarin", "malay", "tamil", "urdu" }
                    .Select(name => (Name: name, Distance: EditDistance(candidate.ToLowerInvariant(), name)))
                    .Where(item => item.Distance == 1 && candidate.Length >= 4)
                    .OrderBy(item => item.Distance).FirstOrDefault();
                if (match.Name is not null)
                {
                    language = Match.Empty;
                    var languageName = match.Name switch
                    {
                        "chinese" or "mandarin" => "Chinese",
                        "malay" => "Malay",
                        "tamil" => "Tamil",
                        _ => "Urdu"
                    };
                    return $"Mother Tongue - {languageName}";
                }
            }
        }
        if (language.Success)
        {
            var name = language.Value.ToLowerInvariant() switch
            {
                "mandarin" => "Chinese",
                "chinese" => "Chinese",
                "malay" => "Malay",
                "tamil" => "Tamil",
                "urdu" => "Urdu",
                _ => language.Value
            };
            return $"Mother Tongue - {name}";
        }

        return null;
    }

    public static string? Normalize(string? value, string? offeredLevel)
    {
        var normalized = Normalize(value);
        if (normalized is null) return null;
        var level = CourseOfferNormalizer.Code(offeredLevel);
        var allowed = level switch
        {
            "G2" or "G3" or "A LEVEL" or "WPLN" => GetKnownSubjects(level),
            _ => null
        };
        return allowed is null || allowed.Contains(normalized, StringComparer.OrdinalIgnoreCase) ? normalized : null;
    }

    public static string Category(string? subject, string? offeredLevel)
    {
        var level = CourseOfferNormalizer.Code(offeredLevel);
        var canonical = subject ?? "";
        if (level == "WPLN") return "Course subject";
        if (level == "G2")
            return canonical is "English" or "Mathematics" or "Science" or "Principles of Accounts" ? "Core" : "Elective";
        if (level == "G3")
            return canonical is "English" or "Mathematics" or "Principles of Accounts" or "Science" or "Business Studies" ? "Core" : "Elective";
        if (level == "A LEVEL")
            return canonical.StartsWith("Mother Tongue -", StringComparison.OrdinalIgnoreCase) ? "Elective" : "Core";
        return "Unclassified";
    }

    private static int EditDistance(string left, string right)
    {
        if (Math.Abs(left.Length - right.Length) > 3) return Math.Abs(left.Length - right.Length);
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        var current = new int[right.Length + 1];
        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }
}
