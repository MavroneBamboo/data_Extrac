using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AcceptanceFormExtractor.Models;

namespace AcceptanceFormExtractor.Services;

public interface ISubjectOcrRecognizer
{
    Task<IReadOnlyDictionary<int, SubjectPageResult>> RecognizeAsync(
        string pdfPath, IReadOnlyCollection<int> pageNumbers, CancellationToken token,
        IReadOnlyDictionary<int, int[]>? evidenceRows = null);
}

public sealed class SubjectOcrWorker : ISubjectOcrRecognizer
{
    private readonly DiagnosticLog _log;
    private readonly string _runtimeDirectory;
    public SubjectOcrWorker(DiagnosticLog log, string? runtimeDirectory = null)
    {
        _log = log;
        _runtimeDirectory = runtimeDirectory ?? Path.Combine(AppContext.BaseDirectory, "subject-ocr");
    }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<IReadOnlyDictionary<int, SubjectPageResult>> RecognizeAsync(
        string pdfPath, IReadOnlyCollection<int> pageNumbers, CancellationToken token,
        IReadOnlyDictionary<int, int[]>? evidenceRows = null) =>
        RecognizeWithProgressAsync(pdfPath, pageNumbers, token, evidenceRows);

    public async Task<IReadOnlyDictionary<int, SubjectPageResult>> RecognizeWithProgressAsync(
        string pdfPath, IReadOnlyCollection<int> pageNumbers, CancellationToken token,
        IReadOnlyDictionary<int, int[]>? evidenceRows = null,
        IProgress<ExtractionProgress>? progress = null)
    {
        var baseDirectory = _runtimeDirectory;
        var python = Path.Combine(baseDirectory, "python", "python.exe");
        var worker = Path.Combine(baseDirectory, "worker.py");
        var model = Path.Combine(baseDirectory, "models", "en_PP-OCRv5_mobile_rec");
        if (!File.Exists(python) || !File.Exists(worker) || !Directory.Exists(model))
        {
            _log.Write("Offline handwriting model is not installed beside the app; subject fields need manual review.");
            return new Dictionary<int, SubjectPageResult>();
        }

        var result = new Dictionary<int, SubjectPageResult>();
        var failedPages = 0;
        var pagesWithoutGrid = 0;
        var batchIndex = 0;
        foreach (var batch in pageNumbers.Order().Chunk(20))
        {
            var start = new ProcessStartInfo(python)
            {
                WorkingDirectory = baseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            start.ArgumentList.Add(worker);
            start.Environment["DISABLE_MODEL_SOURCE_CHECK"] = "True";
            start.Environment["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True";
            start.Environment["PADDLE_PDX_HOME"] = Path.Combine(baseDirectory, "cache");
            start.Environment["PYTHONNOUSERSITE"] = "1";
            start.Environment["PYTHONHOME"] = Path.Combine(baseDirectory, "python");
            start.Environment["PYTHONPATH"] = Path.Combine(baseDirectory, "python", "Lib", "site-packages");

            using var process = new Process { StartInfo = start };
            process.Start();
            var errorTask = process.StandardError.ReadToEndAsync(token);
            var request = new SubjectRequest(Path.GetFullPath(pdfPath), batch, model, GetActiveDecisionThreshold(),
                evidenceRows?.Where(pair => batch.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value) ?? new Dictionary<int, int[]>());
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, JsonOptions).AsMemory(), token);
            process.StandardInput.Close();
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(token)) is not null)
            {
                try
                {
                    using var json = JsonDocument.Parse(line);
                    if (!json.RootElement.TryGetProperty("pageNumber", out _)) continue;

                    var page = JsonSerializer.Deserialize<SubjectPage>(line, JsonOptions);
                    if (page is null) continue;
                    if (!string.IsNullOrWhiteSpace(page.ErrorType)) failedPages++;
                    if (!page.GridFound) pagesWithoutGrid++;
                    var acceptedRows = page.Rows
                        .Where(row => !string.IsNullOrWhiteSpace(row.Text) && row.Confidence >= 0.35)
                        .Select(row => $"{row.Row}: {NormalizeOcrText(row.Text)}")
                        .Where(row => row.Length > 3)
                        .ToArray();
                    var acceptedScores = page.Rows.Where(row => !string.IsNullOrWhiteSpace(row.Text) && row.Confidence >= 0.35)
                        .Select(row => row.Confidence).ToArray();
                    result[page.PageNumber] = new SubjectPageResult(acceptedRows,
                        acceptedScores.DefaultIfEmpty(0).Average(), acceptedScores.DefaultIfEmpty(0).Min(),
                        page.AcceptanceDecision, page.AcceptScore, page.RejectScore,
                        page.Rows.ToDictionary(row => row.Row, row => row.Confidence),
                        page.Rows.ToDictionary(row => row.Row, row => row.EvidenceBox ?? []),
                        page.DecisionEvidenceBox,
                        page.Rows.Where(row => !string.IsNullOrEmpty(row.EvidencePng)).ToDictionary(row => row.Row, row => row.EvidencePng),
                        page.DecisionEvidencePng);
                    var completed = Math.Min(pageNumbers.Count, result.Count);
                    progress?.Report(new ExtractionProgress((int)Math.Round(completed * 100.0 / Math.Max(1, pageNumbers.Count)),
                        $"Reading handwritten subjects {completed:N0} of {pageNumbers.Count:N0} forms"));
                }
                catch (JsonException)
                {
                    // Paddle libraries can emit non-JSON status lines to stdout.
                }
            }
            await process.WaitForExitAsync(token);
            var error = await errorTask;
            var completedAfterBatch = Math.Min(pageNumbers.Count, (batchIndex * 20) + batch.Length);
            progress?.Report(new ExtractionProgress((int)Math.Round(completedAfterBatch * 100.0 / Math.Max(1, pageNumbers.Count)),
                $"Reading handwritten subjects {completedAfterBatch:N0} of {pageNumbers.Count:N0} forms"));
            batchIndex++;
            if (process.ExitCode != 0)
                _log.Write($"Offline handwriting OCR stopped in page batch {batch[0]}-{batch[^1]} (exit {process.ExitCode}); retained {result.Keys.Count(page => page >= batch[0] && page <= batch[^1]):N0}/{batch.Length:N0} page result(s); {SummarizeError(error)}.");
        }

        var populated = result.Values.Count(page => page.Choices.Count > 0);
        var averageConfidence = result.Values.Where(page => page.Choices.Count > 0)
            .Select(page => page.Confidence).DefaultIfEmpty(0).Average();
        _log.Write($"Offline handwriting OCR processed {result.Count:N0}/{pageNumbers.Count:N0} form page(s): {populated:N0} with subject candidates; {pagesWithoutGrid:N0} grid not found; {failedPages:N0} page error(s); mean recognizer score {averageConfidence:P0}.");
        return result;
    }

    private static string NormalizeOcrText(string value)
    {
        var normalized = Regex.Replace(value, @"\s+", " ").Trim();
        return Regex.Replace(normalized, @"^\s*[1-6]\s*[:.)-]?\s*", "");
    }

    private static double GetActiveDecisionThreshold()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcceptanceFormExtractor", "learning", "active-rules.json");
            if (!File.Exists(path)) return 0.006;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var found = root.TryGetProperty("DecisionDeltaThreshold", out var value) || root.TryGetProperty("decisionDeltaThreshold", out value);
            return found && value.TryGetDouble(out var threshold) ? Math.Clamp(threshold, 0.002, 0.02) : 0.006;
        }
        catch { return 0.006; }
    }

    private static string SummarizeError(string error)
    {
        var lines = error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var finalLine = lines.LastOrDefault(line => line.Contains("Error:", StringComparison.Ordinal) ||
                                                    line.Contains("Exception:", StringComparison.Ordinal));
        if (finalLine is null) return "check the local model/runtime files.";
        var exceptionType = Regex.Match(finalLine, @"(?<type>[A-Za-z_][A-Za-z0-9_.]*(?:Error|Exception)):");
        return exceptionType.Success ? exceptionType.Groups["type"].Value : "worker exception (details omitted)";
    }

    private sealed record SubjectRequest(string PdfPath, int[] PageNumbers, string ModelDir, double DecisionDeltaThreshold,
        Dictionary<int, int[]> EvidenceRows);
    private sealed record SubjectPage(int PageNumber, List<SubjectRow> Rows, string ErrorType = "", bool GridFound = false,
        string AcceptanceDecision = "", double AcceptScore = 0, double RejectScore = 0, string DecisionEvidencePng = "", int[]? DecisionEvidenceBox = null);
    private sealed record SubjectRow(int Row, string Text, double Confidence, string EvidencePng = "", int[]? EvidenceBox = null);
}

public sealed record SubjectPageResult(IReadOnlyList<string> Choices, double Confidence, double MinimumConfidence,
    string Decision, double AcceptScore = 0, double RejectScore = 0,
    IReadOnlyDictionary<int, double>? RowConfidences = null,
    IReadOnlyDictionary<int, int[]>? RowEvidenceBoxes = null, int[]? DecisionEvidenceBox = null,
    IReadOnlyDictionary<int, string>? EvidenceRows = null, string DecisionEvidencePng = "");
