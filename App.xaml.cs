using System.Text;
using System.Text.Json;
using System.Windows;
using AcceptanceFormExtractor.Services;

namespace AcceptanceFormExtractor;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if ((e.Args.Length >= 3 && e.Args[0] == "--aggregate") || (e.Args.Length >= 4 && e.Args[0] == "--lookup") || (e.Args.Length >= 4 && e.Args[0] == "--page-course") || (e.Args.Length >= 4 && e.Args[0] == "--course-crops") || (e.Args.Length >= 3 && e.Args[0] == "--name-count") || (e.Args.Length >= 3 && e.Args[0] == "--missing-name-pages") || (e.Args.Length >= 3 && e.Args[0] == "--subject-counts") || (e.Args.Length >= 4 && e.Args[0] == "--export-json") || (e.Args.Length >= 4 && e.Args[0] == "--prison-number-pages"))
        {
            try
            {
                var extractor = new DocumentExtractor(new DiagnosticLog(), e.Args[0] == "--export-json" ? e.Args[3] : null);
                if (e.Args[0] == "--prison-number-pages")
                {
                    var pages = e.Args[2].Equals("all", StringComparison.OrdinalIgnoreCase)
                        ? null
                        : e.Args[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(int.Parse).ToArray();
                    var prisonNumbers = await extractor.ExtractPrisonNumbersAsync(e.Args[1], CancellationToken.None, pages);
                    await File.WriteAllTextAsync(e.Args[3], JsonSerializer.Serialize(prisonNumbers,
                        new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                    Shutdown();
                    return;
                }
                if (e.Args[0] == "--export-json")
                {
                    var extractedRecords = await extractor.ExtractAsync(e.Args[1], 0, CancellationToken.None);
                    var exportRecords = extractedRecords.Select(record => new
                    {
                        record.PrisonNumber,
                        record.FirstPage,
                        record.LastPage,
                        record.CourseOffered,
                        record.GuideVersion,
                        record.SubjectChoices,
                        CoreSubjects = record.SubjectChoices
                            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                            .Select((value, index) => SubjectNormalizer.Normalize(value,
                                record.CourseOffered, index + 1, record.GuideVersion))
                            .Where(subject => subject is not null && SubjectNormalizer.Category(subject, record.CourseOffered) == "Core")
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray()
                    });
                    await File.WriteAllTextAsync(e.Args[2], JsonSerializer.Serialize(exportRecords,
                        new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                    Shutdown();
                    return;
                }
                if (e.Args[0] == "--name-count")
                {
                    var count = await extractor.CountNameFieldsAsync(e.Args[1], CancellationToken.None);
                    await File.WriteAllTextAsync(e.Args[2], $"Forms: {count.Forms}\r\nName fields detected: {count.NamesDetected}\r\n", Encoding.UTF8);
                    Shutdown();
                    return;
                }
                if (e.Args[0] == "--missing-name-pages")
                {
                    var scannedRecords = await extractor.ExtractAsync(e.Args[1], 0, CancellationToken.None);
                    var missing = scannedRecords.Where(record => string.IsNullOrWhiteSpace(record.StudentName))
                        .Select(record => record.FirstPage == record.LastPage ? record.FirstPage.ToString() : $"{record.FirstPage}-{record.LastPage}");
                    await File.WriteAllLinesAsync(e.Args[2], missing, Encoding.UTF8);
                    Shutdown();
                    return;
                }
                if (e.Args[0] == "--subject-counts")
                {
                    var scannedRecords = await extractor.ExtractAsync(e.Args[1], 0, CancellationToken.None);
                    var parsed = scannedRecords.Select(record => record.SubjectChoices
                        .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(ClassifySubject).Where(subject => subject is not null).Distinct().ToArray()).ToArray();
                    var subjects = new[] { "English", "Mandarin / Chinese", "Tamil", "Malay", "Mathematics", "Science", "Principles of Accounts", "Computing", "Other / unrecognized" };
                    var lines = new List<string> { $"Forms: {scannedRecords.Count}", $"Forms with at least one subject detected: {parsed.Count(items => items.Length > 0)}", $"Total subject selections detected: {parsed.Sum(items => items.Length)}" };
                    lines.AddRange(subjects.Select(subject => $"{subject}: {parsed.Sum(items => items.Count(item => item == subject))}"));
                    await File.WriteAllLinesAsync(e.Args[2], lines, Encoding.UTF8);
                    Shutdown();
                    return;
                }
                if (e.Args[0] == "--course-crops")
                {
                    var count = await extractor.ExportCourseOfferedCropsAsync(e.Args[1], e.Args[2], CancellationToken.None);
                    await File.WriteAllTextAsync(e.Args[3], $"Course field crops created: {count}\r\n", Encoding.UTF8);
                    Shutdown();
                    return;
                }
                if (e.Args[0] == "--page-course")
                {
                    if (!int.TryParse(e.Args[2], out var pageNo)) throw new ArgumentException("Invalid page number.");
                    var course = await extractor.ExtractCourseOfferedFromPageAsync(e.Args[1], pageNo, CancellationToken.None);
                    await File.WriteAllTextAsync(e.Args[3], string.IsNullOrWhiteSpace(course) ? "UNREAD\r\n" : course + "\r\n", Encoding.UTF8);
                    Shutdown();
                    return;
                }
                var records = await extractor.ExtractAsync(e.Args[1], 0, CancellationToken.None);
                if (e.Args[0] == "--lookup")
                {
                    var matches = records.Where(record => string.Equals(Normalize(record.StudentName), Normalize(e.Args[2]), StringComparison.OrdinalIgnoreCase)).ToList();
                    var courses = matches.Select(record => record.CourseOffered).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var result = matches.Count == 0 ? "No matching name detected in this scan.\r\n" : courses.Count == 1 ? courses[0] + "\r\n" : courses.Count > 1 ? "Multiple course values detected; needs review.\r\n" : "Name detected; course offered unread.\r\n";
                    await File.WriteAllTextAsync(e.Args[3], result, Encoding.UTF8);
                    Shutdown();
                    return;
                }
                var g1 = records.Count(record => record.CourseOffered == "G1");
                var g2 = records.Count(record => record.CourseOffered == "G2");
                var g3 = records.Count(record => record.CourseOffered == "G3");
                var named = records.Count(record => !string.IsNullOrWhiteSpace(record.StudentName));
                var report = $"Forms detected: {records.Count}\r\nNames detected: {named}\r\nG1 offered: {g1}\r\nG2 offered: {g2}\r\nG3 offered: {g3}\r\nOther or missing course offered: {records.Count - g1 - g2 - g3}\r\n";
                await File.WriteAllTextAsync(e.Args[2], report, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                await File.WriteAllTextAsync(e.Args[2], $"Aggregate extraction failed: {ex.GetType().Name}\r\n", Encoding.UTF8);
            }
            Shutdown();
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private static string Normalize(string value) => string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? ClassifySubject(string value)
    {
        var subject = Normalize(System.Text.RegularExpressions.Regex.Replace(value ?? "", @"^\s*[1-6]\s*[:.)-]?\s*", "")).ToUpperInvariant();
        if (subject.Length == 0) return null;
        if (subject.Contains("ENGLISH")) return "English";
        if (subject.Contains("MANDARIN") || subject.Contains("CHINESE")) return "Mandarin / Chinese";
        if (subject.Contains("TAMIL")) return "Tamil";
        if (subject.Contains("MALAY")) return "Malay";
        if (subject.Contains("MATH")) return "Mathematics";
        if (subject.Contains("SCIENCE") || subject.Contains("PHYSIC") || subject.Contains("BIOLOGY") || subject.Contains("CHEMISTRY")) return "Science";
        if (subject.Contains("ACCOUNT") || subject.Contains("POA")) return "Principles of Accounts";
        if (subject.Contains("COMPUT")) return "Computing";
        return "Other / unrecognized";
    }
}
