using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using AcceptanceFormExtractor.Models;
using AcceptanceFormExtractor.Services;

namespace AcceptanceFormExtractor;

public partial class MainWindow : Window
{
    public ObservableCollection<StudentRecord> Records { get; } = [];
    private readonly List<string> _files = [];
    private readonly DiagnosticLog _log = new();
    private readonly DocumentExtractor _extractor;
    private readonly CorrectionLearningStore _learningStore = new();
    private readonly string _dataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AcceptanceFormExtractor", "records.json");
    private bool _isProcessing;
    private CancellationTokenSource? _regressionDebounce;
    private int _debouncedCorrectionCount;

    public MainWindow()
    {
        InitializeComponent();
        _extractor = new DocumentExtractor(_log);
        DataContext = this;
        LoadSavedRecords();
        RefreshDashboard();
    }

    private void ChooseFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose completed acceptance forms",
            Filter = "Acceptance forms (*.pdf;*.docx)|*.pdf;*.docx|PDF files (*.pdf)|*.pdf|Word documents (*.docx)|*.docx",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true) AddFiles(dialog.FileNames);
    }

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder containing completed PDF or DOCX forms" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            AddFiles(Directory.EnumerateFiles(dialog.FolderName, "*.*", SearchOption.AllDirectories)
                .Where(file => Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
                               Path.GetExtension(file).Equals(".docx", StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex)
        {
            _log.Write($"Folder scan failed ({ex.GetType().Name}).");
            MessageBox.Show(this, "The selected folder could not be scanned. Check folder access and try again.",
                "Folder unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddFiles(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var path in paths.Where(File.Exists))
            if (!_files.Contains(path, StringComparer.OrdinalIgnoreCase)) { _files.Add(path); added++; }
        InputSummary.Text = _files.Count == 1 ? "1 document selected" : $"{_files.Count:N0} documents selected";
        StatusText.Text = $"Added {added:N0} document(s). Files remain on this computer.";
        _log.Write($"Input selection updated: {_files.Count} document(s) queued.");
    }

    private async void Process_Click(object sender, RoutedEventArgs e)
    {
        if (_isProcessing) return;
        if (_files.Count == 0)
        {
            MessageBox.Show(this, "Add one or more completed PDF or DOCX forms first.", "No forms selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _isProcessing = true;
        ProcessButton.IsEnabled = ChooseFilesButton.IsEnabled = ChooseFolderButton.IsEnabled = false;
        ExtractionProgressBar.IsIndeterminate = false;
        ExtractionProgressBar.Value = 0;
        ProgressPercentText.Text = "0%";
        ProgressLabel.Text = "Preparing extraction";
        var ok = 0;
        var failed = 0;
        var skipped = 0;
        var paths = _files.ToArray();
        try
        {
            var pagesPerForm = (PagesPerFormBox.SelectedItem as ComboBoxItem)?.Tag is string tag && int.TryParse(tag, out var parsed) ? parsed : 0;
            foreach (var (path, documentIndex) in paths.Select((path, index) => (path, index)))
            {
                var extension = Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "PDF" : "DOCX";
                StatusText.Text = $"Processing {documentIndex + 1:N0} of {paths.Length:N0} ({extension})...";
                var fullPath = Path.GetFullPath(path);
                var priorRecords = Records.Where(item => string.Equals(item.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase)).ToList();
                if (priorRecords.Count > 0)
                {
                    var answer = MessageBox.Show(this,
                        $"This document already has {priorRecords.Count:N0} saved form record(s). Reprocessing will replace them and discard any manual edits to those records. Continue?",
                        "Replace saved extraction?", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (answer != MessageBoxResult.Yes) { skipped++; continue; }
                }
                try
                {
                    var fileIndex = documentIndex;
                    var extractionProgress = new Progress<ExtractionProgress>(update =>
                    {
                        var overallPercent = Math.Clamp((fileIndex + update.Percent / 100d) * 100d / paths.Length, 0, 100);
                        ExtractionProgressBar.IsIndeterminate = update.IsIndeterminate && paths.Length == 1;
                        ExtractionProgressBar.Value = overallPercent;
                        ProgressPercentText.Text = $"{overallPercent:0}%";
                        ProgressLabel.Text = paths.Length == 1
                            ? update.Stage
                            : $"Document {fileIndex + 1:N0} of {paths.Length:N0} · {update.Stage}";
                        StatusText.Text = ProgressLabel.Text;
                    });
                    var extracted = await _extractor.ExtractAsync(path, pagesPerForm, CancellationToken.None, extractionProgress);
                    var recalled = 0;
                    foreach (var record in extracted)
                        recalled += await _learningStore.ApplyExactSourceCorrectionsAsync(record);
                    foreach (var previous in priorRecords) Records.Remove(previous);
                    foreach (var record in extracted) Records.Add(record);
                    ok++;
                    _log.Write($"Document processed: {extension}; {extracted.Count} form(s) found; {recalled} exact-source reviewer correction(s) recalled; methods: {string.Join(", ", extracted.Select(r => r.ExtractionMethod).Distinct())}.");
                    var offeredCounts = new[] { "G1", "G2", "G3", "A LEVEL" }.Select(code => $"{code} {extracted.Count(r => r.CourseOffered.Equals(code, StringComparison.OrdinalIgnoreCase))}");
                    var otherOrMissing = extracted.Count(r => r.CourseOffered is not ("G1" or "G2" or "G3" or "A LEVEL"));
                    var decisionsRead = extracted.Count(r => r.AcceptanceDecision is "Accept" or "Reject");
                    var acceptCount = extracted.Count(r => r.AcceptanceDecision == "Accept");
                    var rejectCount = extracted.Count(r => r.AcceptanceDecision == "Reject");
                    _log.Write($"Field completeness (count only): name {extracted.Count(r => !string.IsNullOrWhiteSpace(r.StudentName))}/{extracted.Count}; prison number {extracted.Count(r => !string.IsNullOrWhiteSpace(r.PrisonNumber))}/{extracted.Count}; unit {extracted.Count(r => !string.IsNullOrWhiteSpace(r.CorrectionalUnit))}/{extracted.Count}; course applied {extracted.Count(r => !string.IsNullOrWhiteSpace(r.CourseApplied))}/{extracted.Count}; course offered {extracted.Count(r => !string.IsNullOrWhiteSpace(r.CourseOffered))}/{extracted.Count} ({string.Join(", ", offeredCounts)}; other/missing {otherOrMissing}); subjects {extracted.Count(r => !string.IsNullOrWhiteSpace(r.SubjectChoices))}/{extracted.Count}; decision read {decisionsRead}/{extracted.Count} (accept {acceptCount}; reject {rejectCount}; needs review {extracted.Count - decisionsRead}).");
                    _files.RemoveAll(item => string.Equals(Path.GetFullPath(item), fullPath, StringComparison.OrdinalIgnoreCase));
                    InputSummary.Text = _files.Count == 0 ? "No files selected" : $"{_files.Count:N0} document(s) queued";
                    SaveRecords();
                    RefreshDashboard();
                }
                catch (Exception ex)
                {
                    failed++;
                    _log.Write($"Document processing failed: {extension}; {ex.GetType().Name}.");
                }
            }
            SaveRecords();
            RefreshDashboard();
            StatusText.Text = $"Finished: {ok:N0} document(s) processed, {failed:N0} failed, {skipped:N0} skipped, {Records.Count:N0} student form(s) in the dashboard.";
            ExtractionProgressBar.IsIndeterminate = false;
            ExtractionProgressBar.Value = 100;
            ProgressPercentText.Text = "100%";
            ProgressLabel.Text = $"Finished · {ok:N0} processed · {failed:N0} failed · {skipped:N0} skipped";
            _log.Write($"Run completed: {ok} document(s) succeeded, {failed} failed, {skipped} skipped; {Records.Count} record(s) total.");
            if (failed > 0)
                MessageBox.Show(this, $"{failed} document(s) could not be processed. Download the diagnostic log for troubleshooting.", "Some documents need attention", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isProcessing = false;
            ExtractionProgressBar.IsIndeterminate = false;
            ProcessButton.IsEnabled = ChooseFilesButton.IsEnabled = ChooseFolderButton.IsEnabled = true;
        }
    }
    private void RefreshDashboard()
    {
        TotalText.Text = Records.Count.ToString("N0");
        var verified = Records.Where(IsVerified).ToList();
        var pending = Records.Count - verified.Count;
        VerifiedText.Text = verified.Count.ToString("N0");
        G2Text.Text = Records.Count(record => LevelCode(record.CourseOffered) == "G2").ToString("N0");
        G3Text.Text = Records.Count(record => LevelCode(record.CourseOffered) == "G3").ToString("N0");
        ALevelText.Text = Records.Count(record => LevelCode(record.CourseOffered) == "A LEVEL").ToString("N0");
        AcceptedText.Text = Records.Count(record => DecisionCode(record.AcceptanceDecision) == "Accept").ToString("N0");
        RejectedText.Text = Records.Count(record => DecisionCode(record.AcceptanceDecision) == "Reject").ToString("N0");
        ReviewText.Text = pending.ToString("N0");
        CoursesGrid.ItemsSource = new[] { "G2", "G3", "A LEVEL", "Unclear / other" }
            .Select(level =>
            {
                var records = level == "Unclear / other"
                    ? Records.Where(record => LevelCode(record.CourseOffered) is not ("G2" or "G3" or "A LEVEL")).ToList()
                    : Records.Where(record => LevelCode(record.CourseOffered) == level).ToList();
                return new CourseDecisionRow(level, records.Count,
                    records.Count(record => DecisionCode(record.AcceptanceDecision) == "Accept"),
                    records.Count(record => DecisionCode(record.AcceptanceDecision) == "Reject"),
                    records.Count(record => DecisionCode(record.AcceptanceDecision) == "Unclear"),
                    records.Count(record => !IsVerified(record)));
            }).ToList();

        var subjectEntries = Records.SelectMany(record =>
        {
            var raw = GetRawSubjectNames(record.SubjectChoices).ToList();
            return raw.Select((value, index) =>
            {
                var normalized = SubjectNormalizer.Normalize(value, LevelCode(record.CourseOffered), ExtractSlot(value, index + 1), record.GuideVersion);
                return (RecordId: record.Id, Raw: value, Subject: normalized,
                    IsRecognized: normalized is not null, Level: LevelCode(record.CourseOffered));
            });
        }).ToList();
        var unrecognizedEntries = subjectEntries.Where(item => !item.IsRecognized)
            .DistinctBy(item => (item.RecordId, item.Raw, item.Level)).ToList();
        var unrecognizedSubjects = unrecognizedEntries.Count;
        var subjectsWithoutCourseLevel = subjectEntries.Count(item => item.Level is not ("G2" or "G3" or "A LEVEL"));
        SubjectReviewText.Text = unrecognizedSubjects == 0
            ? $"All extracted subject text matched a known label; {subjectsWithoutCourseLevel:N0} item(s) have no G2/G3/A LEVEL classification. Verify pending forms before relying on totals."
            : $"{unrecognizedSubjects:N0} unrecognized candidate(s) are grouped below rather than shown as subject names; {subjectsWithoutCourseLevel:N0} candidate(s) have no G2/G3/A LEVEL classification. Verify them in the record review.";

        var subjectCounts = subjectEntries.Where(item => item.IsRecognized && item.Level is "G2" or "G3" or "A LEVEL")
            .Select(item => (item.RecordId, Subject: item.Subject!, item.Level,
                Category: SubjectNormalizer.Category(item.Subject, item.Level)))
            .DistinctBy(item => (item.RecordId, item.Subject, item.Level, item.Category))
            .GroupBy(item => (item.Subject, item.Category))
            .Select(group => new SubjectLevelRow(group.Key.Subject, group.Key.Category,
                group.Count(item => item.Level == "G2"), group.Count(item => item.Level == "G3"),
                group.Count(item => item.Level == "A LEVEL")))
            .OrderByDescending(row => row.G2 + row.G3 + row.ALevel)
            .ThenBy(row => row.Subject, StringComparer.OrdinalIgnoreCase).ToList();
        if (unrecognizedEntries.Count > 0)
        {
            subjectCounts.Add(new SubjectLevelRow("Unrecognized candidates (review)", "Needs review",
                unrecognizedEntries.Count(item => item.Level == "G2"),
                unrecognizedEntries.Count(item => item.Level == "G3"),
                unrecognizedEntries.Count(item => item.Level == "A LEVEL")));
        }
        SubjectsGrid.ItemsSource = subjectCounts;
        var needsReview = Records.Count(record => record.ReviewStatus == "Needs review");
        var readyToVerify = Records.Count(record => record.ReviewStatus == "Ready to verify");
        StatusText.Text = $"{Records.Count:N0} forms loaded · {verified.Count:N0} verified · {needsReview:N0} need review · {readyToVerify:N0} ready to verify.";
    }

    private async void ReviewSelected_Click(object sender, RoutedEventArgs e)
    {
        if (RecordsGrid.SelectedItem is not StudentRecord selected)
        {
            MessageBox.Show(this, "Select a form row first, then open its source page for verification.",
                "No form selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await ReviewRecordAsync(selected);
    }

    private async void ReviewNext_Click(object sender, RoutedEventArgs e)
    {
        var next = Records.FirstOrDefault(record => record.ReviewStatus == "Needs review")
            ?? Records.FirstOrDefault(record => !IsVerified(record));
        if (next is null)
        {
            MessageBox.Show(this, "All loaded forms have been verified.", "Review complete", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        RecordsGrid.SelectedItem = next;
        RecordsGrid.ScrollIntoView(next);
        await ReviewRecordAsync(next);
    }

    private async Task ReviewRecordAsync(StudentRecord record)
    {
        var current = record;
        while (true)
        {
            var reviewNext = await ReviewRecordOnceAsync(current);
            if (!reviewNext) return;

            var next = Records.FirstOrDefault(item => !ReferenceEquals(item, current) && item.ReviewStatus == "Needs review")
                ?? Records.FirstOrDefault(item => !ReferenceEquals(item, current) && !IsVerified(item));
            if (next is null)
            {
                MessageBox.Show(this, "All loaded forms have been verified.", "Review complete", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            RecordsGrid.SelectedItem = next;
            RecordsGrid.ScrollIntoView(next);
            current = next;
        }
    }

    private async Task<bool> ReviewRecordOnceAsync(StudentRecord record)
    {
        string? preview = null;
        try { preview = await _extractor.RenderPagePreviewAsync(record.SourcePath, record.FirstPage, CancellationToken.None); }
        catch (Exception ex) { _log.Write($"Source preview could not be rendered ({ex.GetType().Name}); the open-source action remains available."); }

        var originalReviewStatus = record.ReviewStatus;
        var dialog = new ReviewWindow(record, preview) { Owner = this };
        if (dialog.ShowDialog() != true) return false;
        int queued;
        try
        {
            queued = await _learningStore.RecordReviewAsync(record, dialog.OriginalSubjects,
                dialog.OriginalDecision, dialog.ReviewedSlots, dialog.ReviewedSlotStates, record.AcceptanceDecision);
        }
        catch (CorrectionConflictException conflict)
        {
            var details = string.Join("\n", conflict.Conflicts.Select(item =>
                $"{item.Kind}{(item.Slot > 0 ? $" row {item.Slot}" : "")}: '{item.PreviousValue}' → '{item.ProposedValue}'"));
            if (MessageBox.Show(this,
                    $"This review changes a previously confirmed correction. Resolve and replace the earlier learning label?\n\n{details}\n\nThe earlier label will remain in the audit history, and pending work/candidates will be invalidated.",
                    "Resolve conflicting correction", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                record.SubjectChoices = dialog.OriginalSubjects;
                record.AcceptanceDecision = dialog.OriginalDecision;
                record.CourseOffered = dialog.OriginalCourseOffered;
                record.ReviewStatus = originalReviewStatus;
                return false;
            }
            queued = await _learningStore.RecordReviewAsync(record, dialog.OriginalSubjects,
                dialog.OriginalDecision, dialog.ReviewedSlots, dialog.ReviewedSlotStates, record.AcceptanceDecision,
                resolveConflicts: true);
        }
        SaveRecords();
        RefreshDashboard();
        if (queued > 0)
        {
            StatusText.Text = $"Review saved. {queued} correction(s) recorded; regression queued in the background.";
            ScheduleCorrectionRegression(queued);
        }
        else StatusText.Text = "Review saved. No new field corrections were needed.";
        _log.Write($"Form verified: source page {record.PageLabel}; level {LevelCode(record.CourseOffered)}; decision {DecisionCode(record.AcceptanceDecision)}.");
        return dialog.ReviewNextRequested;
    }

    private async Task RunCorrectionRegressionAsync(int queuedCount)
    {
        try
        {
            if (IsLoaded) StatusText.Text = $"Learning regression running in background ({queuedCount} queued item(s)).";
            var regression = await Task.Run(() => _learningStore.RunPendingAsync(new SubjectOcrWorker(_log)));
            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsLoaded) return;
                StatusText.Text = $"Learning regression complete: {regression.Passed} evaluated, {regression.Failed} failed, {regression.Pending} pending. Corrections remain saved.";
            });
            _log.Write($"Correction regression completed: triggered by {queuedCount} queued item(s); evaluated {regression.Passed}; failed {regression.Failed}; pending {regression.Pending}.");
        }
        catch (Exception ex)
        {
            _log.Write($"Correction regression could not finish ({ex.GetType().Name}); queued corrections remain saved for retry.");
            await Dispatcher.InvokeAsync(() =>
            {
                if (IsLoaded) StatusText.Text = "Correction saved. Regression did not finish; it will remain queued for the next run.";
            });
        }
    }

    private void ScheduleCorrectionRegression(int queuedCount)
    {
        _debouncedCorrectionCount += queuedCount;
        _regressionDebounce?.Cancel();
        var debounce = new CancellationTokenSource();
        _regressionDebounce = debounce;
        _ = RunDebouncedCorrectionRegressionAsync(debounce);
    }

    private async Task RunDebouncedCorrectionRegressionAsync(CancellationTokenSource debounce)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(700), debounce.Token);
            if (!ReferenceEquals(_regressionDebounce, debounce)) return;
            _regressionDebounce = null;
            var queued = _debouncedCorrectionCount;
            _debouncedCorrectionCount = 0;
            await RunCorrectionRegressionAsync(queued);
        }
        catch (OperationCanceledException) { }
        finally { debounce.Dispose(); }
    }

    private static bool IsVerified(StudentRecord record) =>
        string.Equals(record.ReviewStatus, "Verified", StringComparison.OrdinalIgnoreCase);

    private static string LevelCode(string? value)
    {
        var normalized = (value ?? "").Trim().ToUpperInvariant().Replace('-', ' ');
        if (System.Text.RegularExpressions.Regex.IsMatch(normalized, @"\bA\s*LEVEL\b")) return "A LEVEL";
        var match = System.Text.RegularExpressions.Regex.Match(normalized, @"\bG\s*([123])\b");
        return match.Success ? "G" + match.Groups[1].Value : "";
    }

    private static string DecisionCode(string? value)
    {
        var normalized = (value ?? "").Trim();
        if (normalized.Equals("Accept", StringComparison.OrdinalIgnoreCase)) return "Accept";
        if (normalized.Equals("Reject", StringComparison.OrdinalIgnoreCase)) return "Reject";
        return "Unclear";
    }

    private static IEnumerable<string> GetRawSubjectNames(string? value) =>
        (value ?? "").Split(new[] { ';', '\r', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(choice => System.Text.RegularExpressions.Regex.Replace(choice, @"^\s*[1-6]\s*[:.)-]?\s*", "").Trim())
            .Where(choice => choice.Length > 1 && !choice.Equals("Unclear", StringComparison.OrdinalIgnoreCase))
            .Select(choice => choice.Length > 60 ? choice[..60].Trim() : choice);

    private void ExportPdfReport_Click(object sender, RoutedEventArgs e)
    {
        if (Records.Count == 0)
        {
            MessageBox.Show(this, "Extract at least one form before downloading a report.", "No extracted forms",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var dialog = new SaveFileDialog
        {
            Title = "Download aggregate acceptance form report",
            Filter = "PDF report (*.pdf)|*.pdf",
            FileName = $"Acceptance-Forms-Report-{DateTime.Now:yyyy-MM-dd}.pdf",
            InitialDirectory = Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            AddExtension = true,
            DefaultExt = ".pdf"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            ReportPdfExporter.Export(dialog.FileName, Records.ToList());
            StatusText.Text = $"PDF report saved: {Path.GetFileName(dialog.FileName)}";
            MessageBox.Show(this, "The aggregate PDF report was saved. It contains counts only, with no names or prison numbers.",
                "Report downloaded", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _log.Write($"PDF report export failed ({ex.GetType().Name}).");
            MessageBox.Show(this, "The report could not be saved. Check the destination folder and try again.",
                "PDF export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        var verified = Records.Where(IsVerified).ToList();
        if (verified.Count == 0)
        {
            MessageBox.Show(this, "Verify at least one form before exporting. Unverified records are kept out of the export.", "No verified forms", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog { Title = "Export verified form data", Filter = "CSV file (*.csv)|*.csv", FileName = "AcceptanceFormData.csv", AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        var columns = new[] { "Source file", "First page", "Last page", "Institution", "Correctional unit", "Student name", "Prison number", "Course applied", "Course offered", "Subject choices", "Requests / appeals", "Acceptance decision", "Applicant date", "Witness", "Witness date", "Extraction method", "Field coverage", "Subject OCR confidence", "Review status" };
        var lines = new List<string> { string.Join(",", columns.Select(Csv)) };
        lines.AddRange(verified.Select(record => string.Join(",", new[]
        {
            record.SourceFile, record.FirstPage.ToString(), record.LastPage.ToString(), record.Institution, record.CorrectionalUnit,
            record.StudentName, record.PrisonNumber, record.CourseApplied, record.CourseOffered, record.SubjectChoices,
            record.RequestsAppeals, record.AcceptanceDecision, record.ApplicantDate, record.WitnessName, record.WitnessDate, record.ExtractionMethod,
            record.Confidence.ToString("P0"), record.SubjectConfidence.ToString("P0"), record.ReviewStatus
        }.Select(Csv))));
        File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true));
        StatusText.Text = $"Exported {verified.Count:N0} verified record(s) to CSV.";
    }

    private void ClearData_Click(object sender, RoutedEventArgs e)
    {
        if (Records.Count == 0) return;
        var confirm = MessageBox.Show(this,
            $"Remove all {Records.Count:N0} locally saved records from this dashboard? This does not delete the original PDF or DOCX files.",
            "Clear extracted records", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        var count = Records.Count;
        Records.Clear();
        _files.Clear();
        InputSummary.Text = "No files selected";
        SaveRecords();
        RefreshDashboard();
        StatusText.Text = "Local extracted records cleared. Original documents were not changed.";
        _log.Write($"User cleared {count} locally saved record(s); original source documents were not changed.");
    }

    private void DownloadLog_Click(object sender, RoutedEventArgs e)
    {        if (_isProcessing)
        {
            MessageBox.Show(this, "Wait for extraction to finish before downloading the diagnostic log so it includes the complete run.", "Extraction still running", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog { Title = "Save diagnostic log", Filter = "Log file (*.log)|*.log|Text file (*.txt)|*.txt", FileName = $"AcceptanceExtractor_{DateTime.Now:yyyyMMdd_HHmmss}.log" };
        if (dialog.ShowDialog(this) != true) return;
        _log.Export(dialog.FileName);
        StatusText.Text = "Diagnostic log saved. It contains no extracted student details.";
    }

    private async void LearningStatus_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcceptanceFormExtractor", "learning", "candidate-evaluation.json");
            var queuePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcceptanceFormExtractor", "learning", "regression-queue.json");
            var queue = File.Exists(queuePath)
                ? JsonSerializer.Deserialize<List<RegressionWork>>(await File.ReadAllTextAsync(queuePath)) ?? []
                : [];
            var summary = $"Regression queue: {queue.Count(work => work.Status == "Pending")} pending; {queue.Count(work => work.Status == "Evaluated")} evaluated; {queue.Count(work => work.Status == "Failed")} failed.\n\n";
            if (File.Exists(path)) summary += await File.ReadAllTextAsync(path);
            else summary += "No correction-derived candidate evaluation exists yet.";
            MessageBox.Show(this, summary, "Learning status (local)", MessageBoxButton.OK, MessageBoxImage.Information);
            var failed = queue.Count(work => work.Status == "Failed");
            if (failed > 0 && MessageBox.Show(this, $"Retry {failed} failed regression item(s)? This reruns local OCR against their source pages.", "Retry regression", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                var retried = await _learningStore.RetryFailedAsync();
                StatusText.Text = $"Retrying {retried} failed regression item(s) in the background.";
                _ = RunCorrectionRegressionAsync(retried);
            }
        }
        catch (Exception ex) { _log.Write($"Learning status unavailable ({ex.GetType().Name})."); }
    }

    private async void UndoLatestLearningLabel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var latest = await _learningStore.GetLatestActiveLearningLabelAsync();
            if (latest is null)
            {
                MessageBox.Show(this, "There is no active confirmed learning label to undo.", "Undo learning label", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (MessageBox.Show(this,
                    $"Undo the newest learning label?\n\nField: {latest.Kind}, row {latest.Slot}\nLabel: {latest.CorrectedValue}\nSource page: {latest.Page}\n\nThis withdraws the label from future candidate learning and exact-source recall. The already verified business record remains unchanged.",
                    "Undo newest learning label", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            var undone = await _learningStore.UndoLatestLearningLabelAsync();
            StatusText.Text = undone is null ? "No active correction label was available to undo." : "Learning label withdrawn. The verified record was preserved; any candidate is invalidated.";
        }
        catch (Exception ex) { MessageBox.Show(this, $"The learning label could not be undone ({ex.GetType().Name}).", "Undo failed", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async void ClearLearningEvidence_Click(object sender, RoutedEventArgs e)
    {
        var evidencePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AcceptanceFormExtractor", "learning", "evidence");
        var count = Directory.Exists(evidencePath)
            ? Directory.EnumerateFiles(evidencePath, "*.png", SearchOption.TopDirectoryOnly).Count()
            : 0;
        if (count == 0)
        {
            MessageBox.Show(this, "There are no stored OCR evidence images to clear.", "Learning evidence", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show(this,
                $"Permanently delete {count} stored OCR evidence image(s)?\n\nThis removes the crops needed for future visual model training. Confirmed labels, correction history, regression results, active rules and rollback rules will remain.",
                "Clear stored evidence images", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            var deleted = await _learningStore.DeleteEvidenceImagesAsync();
            _log.Write($"User cleared {deleted} stored OCR evidence image(s); correction labels and recognition rules were preserved.");
            StatusText.Text = $"Deleted {deleted} evidence image(s). Correction history and rollback rules were preserved.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Evidence images could not be fully cleared ({ex.GetType().Name}).", "Evidence cleanup failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PromoteCandidate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcceptanceFormExtractor", "learning", "candidate-evaluation.json");
            if (!File.Exists(path)) throw new InvalidOperationException("No evaluated candidate is available.");
            var report = JsonSerializer.Deserialize<CandidateEvaluation>(await File.ReadAllTextAsync(path))
                ?? throw new InvalidDataException("Candidate evaluation is invalid.");
            if (MessageBox.Show(this, $"Promote {report.Version} as active recognition rules?\n\nSubject development rows: {report.TrainingExamples}\nSubject locked baseline/candidate: {report.LockedSubjectBaselineCorrect}/{report.LockedSubjectCandidateCorrect} correct of {report.LockedSubjectRows}; missed filled rows {report.LockedSubjectMissedFilledBaseline}/{report.LockedSubjectMissedFilledCandidate}\nSubject held-out baseline/candidate: {report.BaselineCorrect}/{report.CandidateCorrect} correct of {report.HeldOutExamples}; missed filled rows {report.SubjectMissedFilledBaseline}/{report.SubjectMissedFilledCandidate}\nDecision locked baseline/candidate: {report.DecisionLockedBaselineCorrect}/{report.DecisionLockedCandidateCorrect} of {report.DecisionLockedRows}\nDecision held-out baseline/candidate: {report.DecisionBaselineCorrect}/{report.DecisionCandidateCorrect} of {report.DecisionHeldOut}\nHeld-out false-accept rate: {report.DecisionFalseAcceptRateBaseline:P1} → {report.DecisionFalseAcceptRateCandidate:P1}\nHeld-out false-reject rate: {report.DecisionFalseRejectRateBaseline:P1} → {report.DecisionFalseRejectRateCandidate:P1}\nSafety suite failures: {report.DeterministicSafetyFailures}\n\nPromoted subject aliases appear only as optional suggestions for a reviewer. They do not silently change existing records or report totals. Decision thresholds apply to future OCR results. A rollback snapshot will be kept.", "Promote learning candidate", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await new CandidateRuleEvaluator().PromoteAsync(report.Version);
            SubjectNormalizer.ReloadLearnedAliases();
            MessageBox.Show(this, "Candidate promoted. The previous active rules were saved for rollback. Subject aliases are available as reviewer suggestions; the validated decision threshold applies to future OCR runs.", "Candidate promoted", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Candidate not promoted", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void RollbackLearning_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var restored = await new CandidateRuleEvaluator().RollbackAsync();
            if (restored) SubjectNormalizer.ReloadLearnedAliases();
            MessageBox.Show(this, restored ? "Previous active rules restored." : "No rollback snapshot is available.", "Learning rollback", MessageBoxButton.OK, restored ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex) { MessageBox.Show(this, $"Rollback failed ({ex.GetType().Name}).", "Learning rollback", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void LoadSavedRecords()
    {
        try
        {
            if (!File.Exists(_dataPath)) return;
            var saved = JsonSerializer.Deserialize<List<StudentRecord>>(File.ReadAllText(_dataPath)) ?? [];
            foreach (var record in saved)
            {
                if (!IsVerified(record)) record.ReviewStatus = ReviewStatusEvaluator.Evaluate(record);
                Records.Add(record);
            }
            _log.Write($"Loaded {saved.Count} locally saved record(s).");
        }
        catch (Exception ex) { _log.Write($"Saved data could not be loaded ({ex.GetType().Name})."); }
    }

    private void SaveRecords()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_dataPath)!);
            File.WriteAllText(_dataPath, JsonSerializer.Serialize(Records, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { _log.Write($"Could not save the local record store ({ex.GetType().Name})."); }
    }

    private static string Csv(string value) => "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";
    private static int ExtractSlot(string value, int fallback) =>
        int.TryParse(System.Text.RegularExpressions.Regex.Match(value, @"^\s*([1-6])\s*:").Groups[1].Value, out var slot) ? slot : fallback;
    private sealed record CourseDecisionRow(string Level, int Offered, int Accepted, int Rejected, int Unclear, int Pending);
    private sealed record SubjectLevelRow(string Subject, string Category, int G2, int G3, int ALevel);
}
