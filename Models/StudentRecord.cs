using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace AcceptanceFormExtractor.Models;

public sealed class StudentRecord : INotifyPropertyChanged
{
    private string _institution = "", _correctionalUnit = "", _studentName = "", _prisonNumber = "";
    private string _courseApplied = "", _courseOffered = "", _subjectChoices = "", _requestsAppeals = "";
    private string _acceptanceDecision = "Unclear", _witnessName = "", _reviewStatus = "Needs review";
    private string _applicantDate = "", _witnessDate = "";
    public Guid Id { get; set; } = Guid.NewGuid();
    [JsonIgnore] public int SerialNumber { get; set; }
    public string SourceFile { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public int FirstPage { get; set; }
    public int LastPage { get; set; }
    public string ExtractionMethod { get; set; } = "";
    public double Confidence { get; set; }
    public double SubjectConfidence { get; set; }
    public double SubjectMinimumConfidence { get; set; }
    public int[] LearnedSubjectSlots { get; set; } = [];
    public Dictionary<int, double> SubjectRowConfidences { get; set; } = [];
    public Dictionary<int, int[]> SubjectRowEvidenceBoxes { get; set; } = [];
    public double AcceptScore { get; set; }
    public double RejectScore { get; set; }
    public int[] DecisionEvidenceBox { get; set; } = [];
    public string RecognitionModelVersion { get; set; } = "";
    public string GuideVersion { get; set; } = "unresolved";
    public string Institution { get => _institution; set => Set(ref _institution, value); }
    public string CorrectionalUnit { get => _correctionalUnit; set => Set(ref _correctionalUnit, value); }
    public string StudentName { get => _studentName; set => Set(ref _studentName, value); }
    public string PrisonNumber { get => _prisonNumber; set => Set(ref _prisonNumber, value); }
    public string CourseApplied { get => _courseApplied; set => Set(ref _courseApplied, value); }
    public string CourseOffered { get => _courseOffered; set => Set(ref _courseOffered, value); }
    public string SubjectChoices { get => _subjectChoices; set => Set(ref _subjectChoices, value); }
    public string RequestsAppeals { get => _requestsAppeals; set => Set(ref _requestsAppeals, value); }
    public string AcceptanceDecision { get => _acceptanceDecision; set => Set(ref _acceptanceDecision, value); }
    public string WitnessName { get => _witnessName; set => Set(ref _witnessName, value); }
    public string ApplicantDate { get => _applicantDate; set => Set(ref _applicantDate, value); }
    public string WitnessDate { get => _witnessDate; set => Set(ref _witnessDate, value); }
    public string ReviewStatus { get => _reviewStatus; set => Set(ref _reviewStatus, value); }
    [JsonIgnore] public string PageLabel => FirstPage == 0 ? "DOCX" : FirstPage == LastPage ? FirstPage.ToString() : $"{FirstPage}–{LastPage}";
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set(ref string field, string? value, [CallerMemberName] string? propertyName = null)
    {
        var normalized = value?.Trim() ?? "";
        if (field == normalized) return;
        field = normalized;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
