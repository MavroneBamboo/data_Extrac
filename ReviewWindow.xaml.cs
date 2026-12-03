using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AcceptanceFormExtractor.Models;
using AcceptanceFormExtractor.Services;

namespace AcceptanceFormExtractor;

public partial class ReviewWindow : Window
{
    private readonly StudentRecord _record;
    private readonly string _beforeSubjects;
    private readonly string _beforeDecision;
    private readonly ComboBox[] _subjectRows;
    private readonly ComboBox[] _subjectStates;
    private readonly BitmapSource? _focusedPreview;
    private readonly BitmapSource? _fullPagePreview;
    private readonly string? _focusField;
    public string[] ReviewedSlots { get; private set; } = new string[6];
    public string[] ReviewedSlotStates { get; private set; } = new string[6];
    public bool ReviewNextRequested { get; private set; }
    public bool ExcludeGuidePage { get; private set; }
    public bool ReviewPreviousRequested { get; private set; }
    public string OriginalSubjects => _beforeSubjects;
    public string OriginalDecision => _beforeDecision;
    public string OriginalCourseOffered { get; }

    public ReviewWindow(StudentRecord record, string? focusedPreviewPath, string? fullPagePreviewPath,
        string? focusSubject = null, bool focusUnrecognized = false, string? queueLabel = null, string? focusField = null)
    {
        InitializeComponent();
        GuidePageCheckBox.IsEnabled = record.FirstPage > 0;
        _record = record;
        _beforeSubjects = record.SubjectChoices;
        _beforeDecision = record.AcceptanceDecision;
        OriginalCourseOffered = record.CourseOffered;
        _focusField = focusField;
        SourceLabel.Text = $"{record.SourceFile} · page {record.PageLabel}";
        CourseOfferedBox.ItemsSource = new[] { "G1", "G2", "G3", "A LEVEL", CourseOfferNormalizer.WplnLabel, "Unclear" };
        var course = CourseOfferNormalizer.Normalize(record.CourseOffered);
        CourseOfferedBox.SelectedItem = CourseOfferedBox.Items.Cast<string>()
            .FirstOrDefault(item => item.Equals(course, StringComparison.OrdinalIgnoreCase)) ?? "Unclear";

        DecisionBox.ItemsSource = new[] { "Accept", "Reject", "Unclear" };
        var decision = record.AcceptanceDecision.Trim();
        DecisionBox.SelectedItem = DecisionBox.Items.Cast<string>()
            .FirstOrDefault(item => item.Equals(decision, StringComparison.OrdinalIgnoreCase)) ?? "Unclear";
        var slots = ParseSlots(record.SubjectChoices);
        _subjectRows = [Subject1Box, Subject2Box, Subject3Box, Subject4Box, Subject5Box, Subject6Box];
        _subjectStates = [Subject1State, Subject2State, Subject3State, Subject4State, Subject5State, Subject6State];
        CourseOfferedBox.SelectionChanged += CourseOfferedBox_SelectionChanged;
        for (var i = 0; i < 6; i++)
        {
            _subjectStates[i].ItemsSource = new[] { "Unreviewed", "Selected", "Confirmed blank", "Unreadable" };
            _subjectStates[i].SelectedItem = slots[i].State;
        }
        RefreshSubjectCatalog(slots.Select(slot => slot.Text).ToArray());

        if (record.LearnedSubjectSlots is { Length: > 0 })
        {
            var rowList = string.Join(", ", record.LearnedSubjectSlots.Order());
            LearningSuggestionStatus.Text = $"Learning model suggested row(s) {rowList}. Check each against the source before confirming.";
            LearningSuggestionStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(138, 91, 0));
        }

        if (!string.IsNullOrWhiteSpace(queueLabel))
        {
            ReviewQueueText.Text = focusSubject == "__DUPLICATE__"
                ? $"{queueLabel}. This form repeats a subject. Check the highlighted rows against the source image and correct the duplicate."
                : $"{queueLabel}. Check the highlighted field against the source image on the left.";
            ReviewQueueBanner.Visibility = Visibility.Visible;
        }

        if (!string.IsNullOrWhiteSpace(focusField))
        {
            SourcePreviewHeading.Text = focusField switch
            {
                "subject" => "Subject choices area from source form",
                "course" => "Course offered area from source form",
                "decision" => "Applicant decision area from source form",
                _ => "Source form area"
            };
            var focusBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 247, 230));
            var focusBorder = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(40, 86, 216));
            if (focusField == "course")
            {
                CourseOfferedBox.Background = focusBrush;
                CourseOfferedBox.BorderBrush = focusBorder;
                CourseOfferedBox.BorderThickness = new Thickness(2);
            }
            else if (focusField == "decision")
            {
                DecisionBox.Background = focusBrush;
                DecisionBox.BorderBrush = focusBorder;
                DecisionBox.BorderThickness = new Thickness(2);
            }
            else if (focusField == "subject")
            {
                var level = CourseOfferedBox.SelectedItem as string;
                var duplicateSlots = focusSubject == "__DUPLICATE__"
                    ? SubjectNormalizer.GetDuplicateSubjectSlots(record.SubjectChoices, level, record.GuideVersion).ToHashSet()
                    : new HashSet<int>();
                for (var index = 0; index < slots.Length; index++)
                {
                    if (string.IsNullOrWhiteSpace(slots[index].Text)) continue;
                    var normalized = SubjectNormalizer.Normalize(slots[index].Text, level, index + 1, record.GuideVersion);
                    var matches = focusUnrecognized
                        ? normalized is null
                        : focusSubject == "__DUPLICATE__"
                            ? duplicateSlots.Contains(index + 1)
                        : string.Equals(normalized, focusSubject, StringComparison.OrdinalIgnoreCase);
                    if (!matches) continue;
                    _subjectRows[index].Background = focusBrush;
                    _subjectRows[index].BorderBrush = focusBorder;
                    _subjectRows[index].BorderThickness = new Thickness(2);
                    _subjectStates[index].BorderBrush = focusBorder;
                    _subjectStates[index].BorderThickness = new Thickness(2);
                }
            }
        }

        _focusedPreview = LoadPreview(focusedPreviewPath);
        _fullPagePreview = LoadPreview(fullPagePreviewPath);
        if (_focusedPreview is not null && _fullPagePreview is not null && !string.IsNullOrWhiteSpace(focusField))
        {
            SourcePreviewModeButtons.Visibility = Visibility.Visible;
            FocusedViewButton.Visibility = Visibility.Visible;
            FullPageViewButton.Visibility = Visibility.Visible;
        }

        SourcePreview.Source = _focusedPreview ?? _fullPagePreview;
        if (SourcePreview.Source is not null)
            PreviewUnavailable.Visibility = Visibility.Collapsed;
    }

    private static BitmapImage? LoadPreview(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri(path);
        image.EndInit();
        image.Freeze();
        return image;
    }

    private void PreviewView_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mode }) return;
        var showFullPage = mode == "Full";
        SourcePreview.Source = showFullPage ? _fullPagePreview : _focusedPreview;
        SourcePreviewHeading.Text = showFullPage ? "Full source page — scroll to view the rest of the form" : FocusHeading(_focusField);
        FullPageViewButton.Background = showFullPage ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(234, 240, 255)) : System.Windows.Media.Brushes.Transparent;
        FocusedViewButton.Background = showFullPage ? System.Windows.Media.Brushes.Transparent : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(234, 240, 255));
        SourceScrollViewer.ScrollToTop();
        SourceScrollViewer.ScrollToLeftEnd();
    }

    private static string FocusHeading(string? focusField) => focusField switch
    {
        "subject" => "Subject choices area from source form",
        "course" => "Course offered area from source form",
        "decision" => "Applicant decision area from source form",
        _ => "Source form area"
    };

    private void CourseOfferedBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshSubjectCatalog();

    private void RefreshSubjectCatalog(IReadOnlyList<string>? initialValues = null)
    {
        if (_subjectRows is null) return;
        var level = CourseOfferedBox.SelectedItem as string;
        var options = SubjectNormalizer.GetKnownSubjects(level);
        for (var index = 0; index < _subjectRows.Length; index++)
        {
            var row = _subjectRows[index];
            var text = initialValues is null ? row.Text : initialValues[index];
            row.SelectedItem = null;
            row.ItemsSource = options;
            row.Text = text;
            var matchingOption = options.FirstOrDefault(option => option.Equals(text, StringComparison.OrdinalIgnoreCase));
            if (matchingOption is not null) row.SelectedItem = matchingOption;
        }
    }

    private static (string Text, string State)[] ParseSlots(string value)
    {
        var result = Enumerable.Range(0, 6).Select(_ => (Text: "", State: "Unreviewed")).ToArray();
        var unnumbered = new List<string>();
        foreach (var part in value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = System.Text.RegularExpressions.Regex.Match(part, @"^\s*([1-6])\s*[:.)-]?\s*(.*)$");
            if (!match.Success) { unnumbered.Add(part.Trim()); continue; }
            var text = match.Groups[2].Value.Trim();
            if (text.Equals("[BLANK]", StringComparison.OrdinalIgnoreCase))
            {
                result[int.Parse(match.Groups[1].Value) - 1] = ("", "Confirmed blank");
                continue;
            }
            result[int.Parse(match.Groups[1].Value) - 1] = (text, text.Length == 0 ? "Confirmed blank" : "Selected");
        }
        var next = 0;
        foreach (var text in unnumbered)
        {
            while (next < result.Length && result[next].Text.Length > 0) next++;
            if (next == result.Length) break;
            result[next] = (System.Text.RegularExpressions.Regex.Replace(text, @"^\s*[1-6]\s*[:.)-]?\s*", "").Trim(), "Selected");
            next++;
        }
        return result;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
        => ConfirmReview(reviewNext: false);

    private void ReviewNext_Click(object sender, RoutedEventArgs e)
        => ConfirmReview(reviewNext: true);

    private void ReviewPrevious_Click(object sender, RoutedEventArgs e)
        => ConfirmReview(reviewPrevious: true);

    private void ConfirmReview(bool reviewNext = false, bool reviewPrevious = false)
    {
        if (GuidePageCheckBox.IsChecked == true)
        {
            if (MessageBox.Show(this, $"Remove the extracted record for PDF page {_record.FirstPage} as a subject guide?",
                    "Confirm guide page", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            ExcludeGuidePage = true;
            ReviewNextRequested = reviewNext;
            DialogResult = true;
            return;
        }
        if (ComparedCheckBox.IsChecked != true)
        {
            MessageBox.Show(this, "Compare the extracted fields with the source form, then check the confirmation box.",
                "Verification required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (CourseOfferedBox.SelectedItem is not string course || DecisionBox.SelectedItem is not string decision)
        {
            MessageBox.Show(this, "Choose a course level and a decision, using Unclear if the source mark cannot be read.",
                "Complete the review", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (course == "Unclear")
        {
            MessageBox.Show(this,
                "The course offer is still unclear, so this form cannot be marked verified. Choose G1, G2, G3, A LEVEL, or Work Place Literacy and Numeracy (WPLN) when you can read the source; otherwise cancel and leave it in Needs review.",
                "Course offer needs review", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _record.CourseOffered = course;
        var values = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var state = _subjectStates[i].SelectedItem as string ?? "Unreviewed";
            var text = _subjectRows[i].Text.Trim();
            ReviewedSlotStates[i] = state;
            if (state == "Selected" && text.Length == 0)
            {
                MessageBox.Show(this, $"Enter the subject for row {i + 1}, or mark it unreadable/blank.", "Subject row incomplete", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (state == "Confirmed blank") values.Add($"{i + 1}: [BLANK]");
            else if (state == "Unreadable") values.Add($"{i + 1}: [UNREADABLE]");
            else if (text.Length > 0) values.Add($"{i + 1}: {text}");
            ReviewedSlots[i] = state == "Confirmed blank" ? "" : state == "Unreadable" ? "[UNREADABLE]" : text;
        }
        var candidateSubjects = string.Join("; ", values);
        var duplicateSlots = SubjectNormalizer.GetDuplicateSubjectSlots(candidateSubjects, course, _record.GuideVersion);
        if (duplicateSlots.Count > 0)
        {
            MessageBox.Show(this,
                $"The same subject is selected more than once in rows {string.Join(", ", duplicateSlots)}. Each subject should appear once. Correct the repeated selection before confirming.",
                "Repeated subject selection", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _record.SubjectChoices = candidateSubjects;
        _record.AcceptanceDecision = decision;
        _record.LearnedSubjectSlots = [];
        _record.ReviewStatus = "Verified";
        ReviewNextRequested = reviewNext;
        ReviewPreviousRequested = reviewPrevious;
        DialogResult = true;
    }

    private void ApplyLearningSuggestions_Click(object sender, RoutedEventArgs e)
    {
        var level = CourseOfferedBox.SelectedItem as string;
        if (string.Equals(level, "Unclear", StringComparison.OrdinalIgnoreCase)) level = "";
        var applied = 0;
        for (var index = 0; index < _subjectRows.Length; index++)
        {
            if (SubjectNormalizer.TryGetLearnedSuggestion(_subjectRows[index].Text, level, index + 1, _record.GuideVersion, out var suggestion))
            {
                _subjectRows[index].Text = suggestion;
                _subjectRows[index].SelectedItem = suggestion;
                if (_subjectStates[index].SelectedItem as string != "Selected") _subjectStates[index].SelectedItem = "Selected";
                applied++;
            }
        }
        LearningSuggestionStatus.Text = applied == 0
            ? "No promoted suggestion matched these rows."
            : $"Applied {applied} suggestion(s) to review fields. Compare each one with the source before confirming.";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OpenSource_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_record.SourcePath) { UseShellExecute = true });
        }
        catch
        {
            MessageBox.Show(this, "The source document could not be opened. Check that it is still available at the selected location.",
                "Source unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
