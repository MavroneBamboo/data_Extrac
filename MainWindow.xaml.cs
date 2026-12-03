using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Data;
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
    private ICollectionView? _recordsView;
    private bool _isProcessing;
    private CancellationTokenSource? _regressionDebounce;
    private int _debouncedCorrectionCount;
    private IntPtr _lastMonitor;
    private bool _adjustingMonitorBounds;

    private enum ReviewNavigation { Stop, Previous, Next }

    public MainWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => FitToCurrentMonitor();
        LocationChanged += MainWindow_LocationChanged;
        var release = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        VersionText.Text = $"v{release?.Split('+', 2)[0] ?? "2.0.0"}";
        _extractor = new DocumentExtractor(_log);
        DataContext = this;
        _recordsView = CollectionViewSource.GetDefaultView(Records);
        _recordsView.Filter = RecordSearchFilter;
        RecordsGrid.ItemsSource = _recordsView;
        LoadSavedRecords();
        RefreshDashboard();
        _ = BuildReviewerSuggestionModelAtStartupAsync();
    }

    private void MainWindow_LocationChanged(object? sender, EventArgs e)
    {
        if (_adjustingMonitorBounds || !IsLoaded) return;
        Dispatcher.BeginInvoke(FitToCurrentMonitor, DispatcherPriority.Background);
    }

    private void FitToCurrentMonitor()
    {
        if (!IsLoaded || _adjustingMonitorBounds) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero || monitor == _lastMonitor) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;

        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var topLeft = transform.Transform(new Point(info.Work.Left, info.Work.Top));
        var bottomRight = transform.Transform(new Point(info.Work.Right, info.Work.Bottom));
        var workWidth = Math.Max(1, bottomRight.X - topLeft.X);
        var workHeight = Math.Max(1, bottomRight.Y - topLeft.Y);

        _adjustingMonitorBounds = true;
        try
        {
            MinWidth = Math.Min(780, workWidth);
            MinHeight = Math.Min(560, workHeight);
            MaxWidth = workWidth;
            MaxHeight = workHeight;
            if (Width > workWidth) Width = workWidth;
            if (Height > workHeight) Height = workHeight;
            Left = Math.Clamp(Left, topLeft.X, Math.Max(topLeft.X, bottomRight.X - Width));
            Top = Math.Clamp(Top, topLeft.Y, Math.Max(topLeft.Y, bottomRight.Y - Height));
            _lastMonitor = monitor;
        }
        finally { _adjustingMonitorBounds = false; }
    }

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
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
        ExtractionProgressPanel.Visibility = Visibility.Visible;
        var ok = 0;
        var failed = 0;
        var skipped = 0;
        var paths = _files.ToArray();
        SetExtractionProgress(0, paths.Length, new ExtractionProgress(0, "Preparing extraction"));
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
                    if (answer != MessageBoxResult.Yes)
                    {
                        skipped++;
                        SetExtractionProgress(documentIndex, paths.Length, new ExtractionProgress(100, "Document skipped"));
                        continue;
                    }
                }
                try
                {
                    SetExtractionProgress(documentIndex, paths.Length, new ExtractionProgress(0, $"Starting document {documentIndex + 1:N0} of {paths.Length:N0}"));
                    var documentProgress = new Progress<ExtractionProgress>(item => SetExtractionProgress(documentIndex, paths.Length, item));
                    var extracted = await _extractor.ExtractAsync(path, pagesPerForm, CancellationToken.None, documentProgress);
                    if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) && Directory.Exists(GuideExclusionsDirectory))
                    {
                        var exclusionsPath = await Task.Run(() => GuideExclusionsPath(path));
                        if (File.Exists(exclusionsPath))
                        {
                            var excluded = (await File.ReadAllLinesAsync(exclusionsPath)).ToHashSet(StringComparer.Ordinal);
                            extracted = extracted.Where(record => !excluded.Contains(record.FirstPage.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList();
                        }
                    }
                    var learnedSuggestions = extracted.Sum(SubjectNormalizer.ApplyAutomaticSuggestions);
                    var recalled = 0;
                    foreach (var record in extracted)
                        recalled += await _learningStore.ApplyExactSourceCorrectionsAsync(record);
                    foreach (var previous in priorRecords) Records.Remove(previous);
                    foreach (var record in extracted) Records.Add(record);
                    ok++;
                    _log.Write($"Document processed: {extension}; {extracted.Count} form(s) found; {learnedSuggestions} high-confidence learned subject suggestion(s) applied; {recalled} exact-source reviewer correction(s) recalled; methods: {string.Join(", ", extracted.Select(r => r.ExtractionMethod).Distinct())}.");
                    var offeredCounts = new[] { "G1", "G2", "G3", "A LEVEL", "WPLN" }.Select(code => $"{code} {extracted.Count(r => LevelCode(r.CourseOffered) == code)}");
                    var otherOrMissing = extracted.Count(r => !CourseOfferNormalizer.IsSupported(r.CourseOffered));
                    var decisionsRead = extracted.Count(r => r.AcceptanceDecision is "Accept" or "Reject");
                    var acceptCount = extracted.Count(r => r.AcceptanceDecision == "Accept");
                    var rejectCount = extracted.Count(r => r.AcceptanceDecision == "Reject");
                    _log.Write($"Field completeness (count only): institution {extracted.Count(r => !string.IsNullOrWhiteSpace(r.Institution))}/{extracted.Count}; unit {extracted.Count(r => !string.IsNullOrWhiteSpace(r.CorrectionalUnit))}/{extracted.Count}; name {extracted.Count(r => !string.IsNullOrWhiteSpace(r.StudentName))}/{extracted.Count}; prison number {extracted.Count(r => !string.IsNullOrWhiteSpace(r.PrisonNumber))}/{extracted.Count}; course applied {extracted.Count(r => !string.IsNullOrWhiteSpace(r.CourseApplied))}/{extracted.Count}; course offered {extracted.Count(r => !string.IsNullOrWhiteSpace(r.CourseOffered))}/{extracted.Count} ({string.Join(", ", offeredCounts)}; other/missing {otherOrMissing}); subjects {extracted.Count(r => !string.IsNullOrWhiteSpace(r.SubjectChoices))}/{extracted.Count}; decision read {decisionsRead}/{extracted.Count} (accept {acceptCount}; reject {rejectCount}; needs review {extracted.Count - decisionsRead}).");
                    _files.RemoveAll(item => string.Equals(Path.GetFullPath(item), fullPath, StringComparison.OrdinalIgnoreCase));
                    InputSummary.Text = _files.Count == 0 ? "No files selected" : $"{_files.Count:N0} document(s) queued";
                    SaveRecords();
                    RefreshDashboard();
                    SetExtractionProgress(documentIndex, paths.Length, new ExtractionProgress(100, $"Finished document {documentIndex + 1:N0} of {paths.Length:N0}"));
                }
                catch (Exception ex)
                {
                    failed++;
                    SetExtractionProgress(documentIndex, paths.Length, new ExtractionProgress(100, $"Could not process document {documentIndex + 1:N0} of {paths.Length:N0}"));
                    _log.Write($"Document processing failed: {extension}; {ex.GetType().Name}.");
                }
            }
            SaveRecords();
            RefreshDashboard();
            ExtractionProgressBar.Value = 100;
            ExtractionPercentText.Text = "100%";
            ExtractionProgressText.Text = "Extraction complete";
            StatusText.Text = $"Finished: {ok:N0} document(s) processed, {failed:N0} failed, {skipped:N0} skipped, {Records.Count:N0} student form(s) in the dashboard.";
            _log.Write($"Run completed: {ok} document(s) succeeded, {failed} failed, {skipped} skipped; {Records.Count} record(s) total.");
            if (failed > 0)
                MessageBox.Show(this, $"{failed} document(s) could not be processed. Download the diagnostic log for troubleshooting.", "Some documents need attention", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isProcessing = false;
            ProcessButton.IsEnabled = ChooseFilesButton.IsEnabled = ChooseFolderButton.IsEnabled = true;
        }
    }

    private void SetExtractionProgress(int documentIndex, int pathsCount, ExtractionProgress progress)
    {
        var fileFraction = Math.Clamp(progress.Percent, 0, 100) / 100.0;
        var overallPercent = Math.Clamp((documentIndex + fileFraction) / Math.Max(1, pathsCount) * 100, 0, 100);
        ExtractionProgressBar.Value = overallPercent;
        ExtractionPercentText.Text = $"{(int)Math.Floor(overallPercent)}%";
        ExtractionProgressText.Text = pathsCount > 1
            ? $"Document {documentIndex + 1:N0} of {pathsCount:N0} · {progress.Message}"
            : progress.Message;
    }

    private void RefreshDashboard()
    {
        for (var index = 0; index < Records.Count; index++)
            Records[index].SerialNumber = index + 1;
        _recordsView?.Refresh();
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
        CoursesGrid.ItemsSource = new (string Label, string Code)[]
            { ("G2", "G2"), ("G3", "G3"), ("A LEVEL", "A LEVEL"), (CourseOfferNormalizer.WplnLabel, "WPLN"), ("Unclear / other", "") }
            .Select(item =>
            {
                var records = item.Code.Length == 0
                    ? Records.Where(record => !CourseOfferNormalizer.IsClassified(record.CourseOffered)).ToList()
                    : Records.Where(record => LevelCode(record.CourseOffered) == item.Code).ToList();
                return new CourseDecisionRow(item.Label, item.Code, records.Count,
                    records.Count(record => DecisionCode(record.AcceptanceDecision) == "Accept"),
                    records.Count(record => DecisionCode(record.AcceptanceDecision) == "Reject"),
                    records.Count(record => DecisionCode(record.AcceptanceDecision) == "Unclear"),
                    records.Count(record => !IsVerified(record)));
            }).ToList();

        var subjectEntries = Records.SelectMany(record =>
        {
            var raw = GetRawSubjectEntries(record.SubjectChoices).ToList();
            return raw.Select(item =>
            {
                var normalized = SubjectNormalizer.Normalize(item.Text, LevelCode(record.CourseOffered), item.Slot, record.GuideVersion);
                return (RecordId: record.Id, Slot: item.Slot, Raw: item.Text, Subject: normalized,
                    IsRecognized: normalized is not null, Level: LevelCode(record.CourseOffered));
            });
        }).ToList();
        var unrecognizedEntries = subjectEntries.Where(item => !item.IsRecognized)
            .DistinctBy(item => (item.RecordId, item.Slot, item.Level)).ToList();
        var unrecognizedSubjects = unrecognizedEntries.Count;
        var duplicateEntries = subjectEntries.Where(item => item.IsRecognized)
            .Select(item => (item.RecordId, item.Slot, Subject: item.Subject!, item.Level))
            .GroupBy(item => (item.RecordId, item.Subject, item.Level))
            .SelectMany(group => group.OrderBy(item => item.Slot).Skip(1)).ToList();
        var duplicateFormCount = Records.Count(record => SubjectNormalizer.GetDuplicateSubjectSlots(
            record.SubjectChoices, LevelCode(record.CourseOffered), record.GuideVersion).Count > 0);
        var subjectsWithoutCourseLevel = subjectEntries.Count(item => item.Level is not ("G2" or "G3" or "A LEVEL" or "WPLN"));
        SubjectReviewText.Text = unrecognizedSubjects == 0
            ? $"All extracted subject text matched a known label; {subjectsWithoutCourseLevel:N0} item(s) have no recognized course classification. Verify pending forms before relying on totals."
            : $"{unrecognizedSubjects:N0} unrecognized candidate(s) are grouped below rather than shown as subject names; {subjectsWithoutCourseLevel:N0} candidate(s) have no recognized course classification. Verify them in the record review.";

        var subjectCounts = subjectEntries.Where(item => item.IsRecognized)
            .Select(item => (item.RecordId, Subject: item.Subject!, item.Level,
                Category: SubjectNormalizer.Category(item.Subject, item.Level)))
            .GroupBy(item => (item.Subject, item.Category))
            .Select(group => new SubjectLevelRow(group.Key.Subject, group.Key.Category,
                group.Count(item => item.Level == "G2"), group.Count(item => item.Level == "G3"),
                group.Count(item => item.Level == "A LEVEL"),
                group.Count(item => item.Level == "WPLN"),
                group.Count(item => item.Level is not ("G2" or "G3" or "A LEVEL" or "WPLN"))))
            .OrderByDescending(row => row.Total)
            .ThenBy(row => row.Subject, StringComparer.OrdinalIgnoreCase).ToList();
        if (unrecognizedEntries.Count > 0)
        {
            subjectCounts.Add(new SubjectLevelRow("Unrecognized candidates (review)", "Needs review",
                unrecognizedEntries.Count(item => item.Level == "G2"),
                unrecognizedEntries.Count(item => item.Level == "G3"),
                unrecognizedEntries.Count(item => item.Level == "A LEVEL"),
                unrecognizedEntries.Count(item => item.Level == "WPLN"),
                unrecognizedEntries.Count(item => item.Level is not ("G2" or "G3" or "A LEVEL" or "WPLN"))));
        }
        if (duplicateEntries.Count > 0)
        {
            subjectCounts.Add(new SubjectLevelRow("Duplicate selections (review)", "Error",
                duplicateEntries.Count(item => item.Level == "G2"),
                duplicateEntries.Count(item => item.Level == "G3"),
                duplicateEntries.Count(item => item.Level == "A LEVEL"),
                duplicateEntries.Count(item => item.Level == "WPLN"),
                duplicateEntries.Count(item => item.Level is not ("G2" or "G3" or "A LEVEL" or "WPLN"))));
        }
        subjectCounts.Add(new SubjectLevelRow("TOTAL SUBJECTS", "All subjects",
            subjectCounts.Where(row => !row.IsDuplicateWarning).Sum(row => row.G2),
            subjectCounts.Where(row => !row.IsDuplicateWarning).Sum(row => row.G3),
            subjectCounts.Where(row => !row.IsDuplicateWarning).Sum(row => row.ALevel),
            subjectCounts.Where(row => !row.IsDuplicateWarning).Sum(row => row.Wpln),
            subjectCounts.Where(row => !row.IsDuplicateWarning).Sum(row => row.Unclear)));
        var expectedAccepted = Records.Count(record => DecisionCode(record.AcceptanceDecision) == "Accept");
        var totalSubjectSelections = subjectCounts[^1].Total;
        SubjectReviewText.Text = $"{totalSubjectSelections:N0} total subject selections, including unrecognized candidates; confirmed blank rows are excluded. {expectedAccepted:N0} forms are marked accepted. Compare with about {expectedAccepted * 4:N0}–{expectedAccepted * 6:N0} selections (4–6 per accepted form)." +
            (unrecognizedSubjects > 0 ? $" {unrecognizedSubjects:N0} candidate(s) need review." : "") +
            (duplicateEntries.Count > 0 ? $" ERROR: {duplicateEntries.Count:N0} repeated subject selection(s) found in {duplicateFormCount:N0} form(s). Review the Duplicate selections row." : "");
        SubjectReviewText.Foreground = duplicateEntries.Count > 0
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(180, 35, 24))
            : (System.Windows.Media.Brush)FindResource("Muted");
        SubjectsGrid.ItemsSource = subjectCounts;
        var needsReview = Records.Count(record => record.ReviewStatus == "Needs review");
        var readyToVerify = Records.Count(record => record.ReviewStatus == "Ready to verify");
        StatusText.Text = $"{Records.Count:N0} forms loaded · {verified.Count:N0} verified · {needsReview:N0} need review · {readyToVerify:N0} ready to verify.";
        UpdateRecordSearchCount();
    }

    private bool RecordSearchFilter(object item)
    {
        if (item is not StudentRecord record) return false;
        var query = SearchKey(RecordSearchBox.Text);
        if (query.Length == 0) return true;

        var fields = new[]
        {
            record.PrisonNumber, record.Institution, record.CorrectionalUnit, record.StudentName,
            record.SourceFile, record.PageLabel, record.CourseApplied, record.CourseOffered,
            record.SubjectChoices, record.AcceptanceDecision, record.ReviewStatus
        };
        return fields.Any(value => SearchKey(value).Contains(query, StringComparison.Ordinal));
    }

    private static string SearchKey(string? value) =>
        string.Concat((value ?? "").Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private void RecordSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_recordsView is null) return;
        _recordsView.Refresh();
        UpdateRecordSearchCount();
    }

    private void ClearRecordSearch_Click(object sender, RoutedEventArgs e)
    {
        RecordSearchBox.Clear();
        RecordSearchBox.Focus();
    }

    private void UpdateRecordSearchCount()
    {
        if (RecordSearchCountText is null) return;
        var visibleCount = _recordsView?.Cast<object>().Count() ?? Records.Count;
        RecordSearchCountText.Text = string.IsNullOrWhiteSpace(RecordSearchBox?.Text)
            ? $"{Records.Count:N0} records"
            : $"{visibleCount:N0} of {Records.Count:N0} records";
    }

    private async void SubjectCount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SubjectLevelRow row, Tag: string level } || row.IsTotal || row.Total == 0)
            return;

        // The dashboard's Unclear column includes every level outside G2/G3/A LEVEL
        // (including G1 and other non-empty values), so the review queue must use the
        // same bucket predicate. Normalize against each record's actual level so a
        // valid subject such as Humanities is still found for an unresolved offer.
        var matching = Records.Where(record =>
        {
            var recordLevel = LevelCode(record.CourseOffered);
            var levelMatches = level == "Unclear"
                ? recordLevel is not ("G2" or "G3" or "A LEVEL" or "WPLN")
                : recordLevel == level;
            if (!levelMatches) return false;
            if (row.IsDuplicateWarning)
                return SubjectNormalizer.GetDuplicateSubjectSlots(record.SubjectChoices, recordLevel, record.GuideVersion).Count > 0;
            return GetRawSubjectEntries(record.SubjectChoices).Any(item =>
            {
                var normalized = SubjectNormalizer.Normalize(item.Text, recordLevel, item.Slot, record.GuideVersion);
                return row.IsUnrecognized
                    ? normalized is null
                    : string.Equals(normalized, row.Subject, StringComparison.OrdinalIgnoreCase);
            });
        })
            .DistinctBy(record => record.Id).ToList();
        if (matching.Count == 0)
        {
            MessageBox.Show(this, "No matching forms are available to review.", "Subject review", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await ReviewRecordQueueAsync(matching, row.IsDuplicateWarning ? "__DUPLICATE__" : row.IsUnrecognized ? null : row.Subject, row.IsUnrecognized,
            $"{level} · {row.Subject}", "subject");
    }

    private async void CourseCount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CourseDecisionRow row, Tag: string kind }) return;
        var expectedLevel = row.CourseCode;
        var matching = Records.Where(record => LevelCode(record.CourseOffered) == expectedLevel && (kind switch
        {
            "Offered" => true,
            "Accept" => DecisionCode(record.AcceptanceDecision) == "Accept",
            "Reject" => DecisionCode(record.AcceptanceDecision) == "Reject",
            "Unclear" => DecisionCode(record.AcceptanceDecision) == "Unclear",
            "Pending" => !IsVerified(record),
            _ => false
        })).DistinctBy(record => record.Id).ToList();
        if (matching.Count == 0) return;

        var focusField = kind switch
        {
            "Offered" => "course",
            "Accept" or "Reject" or "Unclear" => "decision",
            _ => ""
        };
        var description = kind switch
        {
            "Offered" => "course offered",
            "Accept" => "accepted decision",
            "Reject" => "rejected decision",
            "Unclear" => "unclear decision",
            _ => "pending verification"
        };
        await ReviewRecordQueueAsync(matching, null, false, $"{row.Level} · {description}", focusField);
    }

    private async Task ReviewRecordQueueAsync(IReadOnlyList<StudentRecord> queue, string? focusSubject,
        bool focusUnrecognized, string label, string? focusField = null)
    {
        var index = 0;
        while (index < queue.Count)
        {
            var record = queue[index];
            RecordsGrid.SelectedItem = record;
            RecordsGrid.ScrollIntoView(record);
            var navigation = await ReviewRecordOnceAsync(record, focusSubject, focusUnrecognized,
                $"{label} · form {index + 1:N0} of {queue.Count:N0}", focusField);
            if (navigation == ReviewNavigation.Stop) return;
            if (navigation == ReviewNavigation.Previous)
            {
                if (index == 0)
                {
                    StatusText.Text = "This is the first form in this review list.";
                    return;
                }
                index--;
            }
            else index++;
        }

        MessageBox.Show(this, $"Review complete. You reached the end of the {queue.Count:N0} matching form(s) for {label}.",
            "Subject review complete", MessageBoxButton.OK, MessageBoxImage.Information);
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
            var navigation = await ReviewRecordOnceAsync(current);
            if (navigation == ReviewNavigation.Stop) return;

            if (navigation == ReviewNavigation.Previous)
            {
                var currentIndex = Records.IndexOf(current);
                if (currentIndex <= 0)
                {
                    StatusText.Text = "This is the first form; there is no previous form to review.";
                    return;
                }
                current = Records[currentIndex - 1];
                RecordsGrid.SelectedItem = current;
                RecordsGrid.ScrollIntoView(current);
                continue;
            }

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

    private async Task<ReviewNavigation> ReviewRecordOnceAsync(StudentRecord record, string? focusSubject = null,
        bool focusUnrecognized = false, string? queueLabel = null, string? focusField = null)
    {
        var previousSourcePath = record.SourcePath;
        var sourcePath = previousSourcePath;
        if (!File.Exists(sourcePath))
        {
            var locate = new OpenFileDialog
            {
                Title = $"Locate the source document for page {record.PageLabel}",
                Filter = "Source documents (*.pdf;*.docx)|*.pdf;*.docx",
                FileName = record.SourceFile,
                CheckFileExists = true,
                Multiselect = false
            };
            if (locate.ShowDialog(this) != true) return ReviewNavigation.Stop;
            sourcePath = locate.FileName;
        }

        string? focusedPreview = null;
        string? fullPagePreview = null;
        if (!string.IsNullOrWhiteSpace(focusField))
        {
            try { focusedPreview = await _extractor.RenderReviewAreaPreviewAsync(sourcePath, record.FirstPage, focusField, CancellationToken.None); }
            catch (Exception ex) { _log.Write($"Focused source preview could not be rendered ({ex.GetType().Name})."); }
        }
        try { fullPagePreview = await _extractor.RenderPagePreviewAsync(sourcePath, record.FirstPage, CancellationToken.None); }
        catch (Exception ex)
        {
            var hresult = ex.HResult == 0 ? "" : $" (0x{ex.HResult:X8})";
            _log.Write($"Source preview could not be rendered ({ex.GetType().Name}{hresult}); the open-source action remains available.");
        }

        if (!File.Exists(sourcePath))
        {
            MessageBox.Show(this, "The selected source document is no longer available. Choose it again to continue.",
                "Source unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return ReviewNavigation.Stop;
        }
        if (!string.Equals(sourcePath, previousSourcePath, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var related in Records.Where(item => string.Equals(item.SourcePath, previousSourcePath, StringComparison.OrdinalIgnoreCase)))
                related.SourcePath = sourcePath;
            SaveRecords();
            _log.Write("A missing source document was relinked to a file selected by the user.");
        }
        if ((string.IsNullOrWhiteSpace(focusedPreview) || !File.Exists(focusedPreview)) &&
            (string.IsNullOrWhiteSpace(fullPagePreview) || !File.Exists(fullPagePreview)))
            MessageBox.Show(this, "The source page preview is unavailable. You can still review the form by opening the source document from the review window.",
                "Preview unavailable", MessageBoxButton.OK, MessageBoxImage.Information);

        var originalReviewStatus = record.ReviewStatus;
        var dialog = new ReviewWindow(record, focusedPreview, fullPagePreview, focusSubject, focusUnrecognized, queueLabel, focusField) { Owner = this };
        if (dialog.ShowDialog() != true) return ReviewNavigation.Stop;
        if (dialog.ExcludeGuidePage)
        {
            try
            {
                var exclusionsPath = await Task.Run(() => GuideExclusionsPath(sourcePath));
                Directory.CreateDirectory(GuideExclusionsDirectory);
                await File.AppendAllLinesAsync(exclusionsPath, [record.FirstPage.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not save the guide exclusion ({ex.GetType().Name}).", "Guide page", MessageBoxButton.OK, MessageBoxImage.Warning);
                return ReviewNavigation.Stop;
            }
            Records.Remove(record);
            SaveRecords();
            RefreshDashboard();
            StatusText.Text = $"Subject guide page {record.FirstPage} removed from extracted records.";
            return dialog.ReviewNextRequested ? ReviewNavigation.Next : ReviewNavigation.Stop;
        }
        var courseCorrected = !string.Equals(dialog.OriginalCourseOffered, record.CourseOffered, StringComparison.OrdinalIgnoreCase);
        int queued;
        try
        {
            queued = await _learningStore.RecordReviewAsync(record, dialog.OriginalSubjects,
                dialog.OriginalDecision, dialog.ReviewedSlots, dialog.ReviewedSlotStates, record.AcceptanceDecision,
                beforeCourse: dialog.OriginalCourseOffered, afterCourse: record.CourseOffered);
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
                return ReviewNavigation.Stop;
            }
            queued = await _learningStore.RecordReviewAsync(record, dialog.OriginalSubjects,
                dialog.OriginalDecision, dialog.ReviewedSlots, dialog.ReviewedSlotStates, record.AcceptanceDecision,
                resolveConflicts: true, beforeCourse: dialog.OriginalCourseOffered, afterCourse: record.CourseOffered);
        }
        SaveRecords();
        RefreshDashboard();
        if (queued > 0)
        {
            StatusText.Text = $"Review saved. {queued} correction(s) recorded; regression queued in the background.";
            ScheduleCorrectionRegression(queued);
        }
        else StatusText.Text = courseCorrected
            ? "Review saved. Course offer correction saved for this source form."
            : "Review saved. No new field corrections were needed.";
        _log.Write($"Form verified: source page {record.PageLabel}; level {LevelCode(record.CourseOffered)}; decision {DecisionCode(record.AcceptanceDecision)}.");
        return dialog.ReviewPreviousRequested ? ReviewNavigation.Previous :
            dialog.ReviewNextRequested ? ReviewNavigation.Next : ReviewNavigation.Stop;
    }

    private async Task RunCorrectionRegressionAsync(int queuedCount)
    {
        try
        {
            if (IsLoaded) StatusText.Text = $"Learning regression running in background ({queuedCount} queued item(s)).";
            var regression = await Task.Run(() => _learningStore.RunPendingAsync(new SubjectOcrWorker(_log)));
            SubjectNormalizer.ReloadLearnedAliases();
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

    private async Task BuildReviewerSuggestionModelAtStartupAsync()
    {
        try
        {
            var model = await _learningStore.BuildReviewerSuggestionModelAsync();
            if (model is null) return;
            SubjectNormalizer.ReloadLearnedAliases();
            _log.Write($"Learned subject mapping loaded from {model.TrainingExamples} confirmed row(s); high-confidence matches can now be applied to non-empty rows during extraction and remain reviewable.");
        }
        catch (Exception ex)
        {
            _log.Write($"Reviewer suggestion model could not be refreshed ({ex.GetType().Name}).");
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
        return CourseOfferNormalizer.Code(value);
    }

    private static string DecisionCode(string? value)
    {
        var normalized = (value ?? "").Trim();
        if (normalized.Equals("Accept", StringComparison.OrdinalIgnoreCase)) return "Accept";
        if (normalized.Equals("Reject", StringComparison.OrdinalIgnoreCase)) return "Reject";
        return "Unclear";
    }

    private static IEnumerable<(string Text, int Slot)> GetRawSubjectEntries(string? value)
    {
        var fallbackSlot = 0;
        foreach (var part in (value ?? "").Split(new[] { ';', '\r', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = System.Text.RegularExpressions.Regex.Match(part, @"^\s*([1-6])\s*[:.)-]?\s*(.*)$");
            var slot = match.Success ? int.Parse(match.Groups[1].Value) : Math.Min(++fallbackSlot, 6);
            fallbackSlot = Math.Max(fallbackSlot, slot);
            var text = match.Success ? match.Groups[2].Value.Trim() : part.Trim();
            if (text.Length <= 1 || text.Equals("Unclear", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("[BLANK]", StringComparison.OrdinalIgnoreCase)) continue;
            yield return (text.Length > 60 ? text[..60].Trim() : text, slot);
        }
    }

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
        var columns = new[] { "S/N", "Source file", "First page", "Last page", "Institution", "Correctional unit", "Student name", "Prison number", "Course applied", "Course offered", "Subject choices", "Requests / appeals", "Acceptance decision", "Applicant date", "Witness", "Witness date", "Extraction method", "Field coverage", "Subject OCR confidence", "Review status" };
        var lines = new List<string> { string.Join(",", columns.Select(Csv)) };
        lines.AddRange(verified.Select(record => string.Join(",", new[]
        {
            record.SerialNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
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
            var learningDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcceptanceFormExtractor", "learning");
            var queuePath = Path.Combine(learningDirectory, "regression-queue.json");
            var reportPath = Path.Combine(learningDirectory, "candidate-evaluation.json");
            var queue = File.Exists(queuePath)
                ? JsonSerializer.Deserialize<List<RegressionWork>>(await File.ReadAllTextAsync(queuePath)) ?? []
                : [];
            var failed = queue.Count(work => work.Status == "Failed");
            var completed = queue.Count(work => work.Status == "Evaluated");
            var waiting = queue.Count(work => work.Status == "Pending");
            var confirmed = await _learningStore.GetActiveLearningLabelCountAsync();
            var explanation = "Keep reviewing forms. Each correction you confirm is saved and checked against the OCR result. The app will not change its suggestions until an update passes its safety checks and is approved.";

            if (File.Exists(reportPath))
            {
                var report = JsonSerializer.Deserialize<CandidateEvaluation>(await File.ReadAllTextAsync(reportPath));
                if (report is not null && report.Status.Contains("insufficient-locked-confirmed-blank-rows", StringComparison.OrdinalIgnoreCase))
                    explanation = "The app needs more confirmed examples of blank subject rows before it can safely prepare an update. Continue reviewing forms, including forms with no subjects filled in.";
                else if (report is not null && report.DeterministicSafetyFailures > 0)
                    explanation = "A possible update did not pass all safety checks, so it has not been applied. Continue reviewing forms; your confirmed corrections are saved.";
                else if (report is not null && report.Promotion.Contains("eligible", StringComparison.OrdinalIgnoreCase))
                    explanation = "A possible update passed its checks and is ready for an administrator to review before use.";
            }

            var dialog = new LearningStatusWindow(confirmed, completed, waiting, failed, explanation) { Owner = this };
            if (dialog.ShowDialog() != true || !dialog.RetryRequested) return;
            var retried = await _learningStore.RetryFailedAsync();
            StatusText.Text = retried == 0 ? "There were no failed checks to retry." : $"Retrying {retried} failed check(s).";
            if (retried > 0) _ = RunCorrectionRegressionAsync(retried);
        }
        catch (Exception ex)
        {
            _log.Write($"Learning status unavailable ({ex.GetType().Name}).");
            MessageBox.Show(this, "Learning progress is temporarily unavailable. Your saved reviews are unchanged.", "Learning progress", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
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
            var statusChanged = false;
            foreach (var record in saved)
            {
                if (!IsVerified(record) || LevelCode(record.CourseOffered).Length == 0 ||
                    SubjectNormalizer.GetDuplicateSubjectSlots(record.SubjectChoices, record.CourseOffered, record.GuideVersion).Count > 0)
                {
                    var previousStatus = record.ReviewStatus;
                    record.ReviewStatus = ReviewStatusEvaluator.Evaluate(record);
                    statusChanged |= !string.Equals(previousStatus, record.ReviewStatus, StringComparison.Ordinal);
                }
                Records.Add(record);
            }
            if (statusChanged) SaveRecords();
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
    private string GuideExclusionsDirectory => Path.Combine(Path.GetDirectoryName(_dataPath)!, "guide-exclusions");

    private string GuideExclusionsPath(string sourcePath)
    {
        using var stream = File.OpenRead(sourcePath);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        return Path.Combine(GuideExclusionsDirectory, hash + ".txt");
    }
    private sealed record CourseDecisionRow(string Level, string CourseCode, int Offered, int Accepted, int Rejected, int Unclear, int Pending);
    private sealed record SubjectLevelRow(string Subject, string Category, int G2, int G3, int ALevel, int Wpln, int Unclear)
    {
        public int Total => G2 + G3 + ALevel + Wpln + Unclear;
        public bool IsTotal => Subject == "TOTAL SUBJECTS";
        public bool IsUnrecognized => Subject == "Unrecognized candidates (review)";
        public bool IsDuplicateWarning => Subject == "Duplicate selections (review)";
        public bool CanOpenReview => !IsTotal && Total > 0;
    }
}
