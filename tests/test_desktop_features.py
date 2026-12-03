"""Protect user-facing controls from accidental removal from WPF layouts."""

from pathlib import Path
import unittest
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
NAME = "{http://schemas.microsoft.com/winfx/2006/xaml}Name"


class DesktopFeatureTests(unittest.TestCase):
    def assert_controls(self, filename, names, actions):
        controls = list(ET.parse(ROOT / filename).getroot().iter())
        self.assertEqual(set(names) - {node.get(NAME) for node in controls}, set())
        self.assertEqual(set(actions) - {node.get("Click") for node in controls}, set())
        return controls

    def test_extraction_dashboard_controls(self):
        controls = self.assert_controls(
            "MainWindow.xaml",
            ["VersionText", "ExtractionProgressPanel", "ExtractionProgressBar",
             "ExtractionPercentText", "ExtractionProgressText", "RecordSearchBox",
             "RecordSearchCountText", "CoursesGrid", "SubjectsGrid", "RecordsGrid"],
            ["ChooseFiles_Click", "ChooseFolder_Click", "Process_Click",
             "ReviewSelected_Click", "ReviewNext_Click", "CourseCount_Click",
             "SubjectCount_Click", "ExportCsv_Click", "ExportPdfReport_Click",
             "LearningStatus_Click", "DownloadLog_Click"],
        )
        records = next(node for node in controls if node.get(NAME) == "RecordsGrid")
        self.assertEqual(records.get("CanUserSortColumns"), "True")
        self.assertTrue(any(node.get("Header") == "S/N" and
                            node.get("Binding") == "{Binding SerialNumber}" for node in records.iter()))

    def test_review_controls(self):
        subjects = [f"Subject{slot}{suffix}" for slot in range(1, 7) for suffix in ("Box", "State")]
        self.assert_controls(
            "ReviewWindow.xaml",
            ["SourceScrollViewer", "SourcePreview", "CourseOfferedBox", "DecisionBox",
             "GuidePageCheckBox", "ComparedCheckBox", *subjects],
            ["Confirm_Click", "ReviewPrevious_Click", "ReviewNext_Click",
             "OpenSource_Click", "PreviewView_Click", "ApplyLearningSuggestions_Click"],
        )
