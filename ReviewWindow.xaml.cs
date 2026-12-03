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
    public string[] ReviewedSlots { get; private set; } = new string[6];
    public string[] ReviewedSlotStates { get; private set; } = new string[6];
    public bool ReviewNextRequested { get; private set; }
    public string OriginalSubjects => _beforeSubjects;
    public string OriginalDecision => _beforeDecision;
    public string OriginalCourseOffered { get; }

    public ReviewWindow(StudentRecord record, string? previewPath)
    {
        InitializeComponent();
        _record = record;
        _beforeSubjects = record.SubjectChoices;
        _beforeDecision = record.AcceptanceDecision;
        OriginalCourseOffered = record.CourseOffered;
        SourceLabel.Text = $"{record.SourceFile} · page {record.PageLabel}";
        CourseOfferedBox.ItemsSource = new[] { "G1", "G2", "G3", "A LEVEL", "Unclear" };
        var course = record.CourseOffered.Trim().ToUpperInvariant();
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

        if (!string.IsNullOrWhiteSpace(previewPath) && File.Exists(previewPath))
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(previewPath);
            image.EndInit();
            image.Freeze();
            SourcePreview.Source = image;
            PreviewUnavailable.Visibility = Visibility.Collapsed;
        }
    }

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

    private void ConfirmReview(bool reviewNext)
    {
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

        _record.CourseOffered = course == "Unclear" ? "" : course;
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
        _record.SubjectChoices = string.Join("; ", values);
        _record.AcceptanceDecision = decision;
        _record.ReviewStatus = "Verified";
        ReviewNextRequested = reviewNext;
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
            MessageBox.Show(this, "The source document could not be opened. Check that it is still available at its original location.",
                "Source unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
