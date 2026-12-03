import os
import sys
import unittest
from pathlib import Path

os.environ["DISABLE_MODEL_SOURCE_CHECK"] = "True"
os.environ["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"

import cv2
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools" / "subject_ocr"))
from worker import detect_acceptance_decision, find_subject_rows


class DecisionDetectorTests(unittest.TestCase):
    @staticmethod
    def blank_form_page():
        return np.full((1000, 1000, 3), 255, dtype=np.uint8)

    @staticmethod
    def mark_center(choice):
        return (120, 662) if choice == "accept" else (240, 662)

    def test_blue_circles_select_the_marked_choice(self):
        for choice, expected in (("accept", "Accept"), ("reject", "Reject")):
            with self.subTest(choice=choice):
                image = self.blank_form_page()
                cv2.circle(image, self.mark_center(choice), 25, (255, 0, 0), 3)
                self.assertEqual(expected, detect_acceptance_decision(image)[0])

    def test_blue_tick_selects_choice(self):
        image = self.blank_form_page()
        x, y = self.mark_center("reject")
        cv2.line(image, (x - 18, y), (x - 4, y + 12), (255, 0, 0), 4)
        cv2.line(image, (x - 4, y + 12), (x + 22, y - 18), (255, 0, 0), 4)
        self.assertEqual("Reject", detect_acceptance_decision(image)[0])

    def test_horizontal_strike_through_abstains(self):
        image = self.blank_form_page()
        cv2.line(image, (65, 662), (170, 662), (255, 0, 0), 3)
        self.assertEqual("", detect_acceptance_decision(image)[0])

    def test_black_ink_is_not_misread_as_a_blue_selection(self):
        image = self.blank_form_page()
        cv2.circle(image, self.mark_center("accept"), 25, (0, 0, 0), 3)
        self.assertEqual("", detect_acceptance_decision(image)[0])

    def test_double_marks_and_blank_region_remain_unclear(self):
        blank = self.blank_form_page()
        self.assertEqual("", detect_acceptance_decision(blank)[0])
        both = blank.copy()
        cv2.circle(both, self.mark_center("accept"), 25, (255, 0, 0), 3)
        cv2.circle(both, self.mark_center("reject"), 25, (255, 0, 0), 3)
        self.assertEqual("", detect_acceptance_decision(both)[0])

    def test_six_subject_rows_are_found_and_missing_grid_is_not_invented(self):
        image = self.blank_form_page()
        for y in range(270, 451, 30):
            cv2.line(image, (300, y), (950, y), (0, 0, 0), 2)
        self.assertEqual(6, len(find_subject_rows(image)))
        self.assertEqual([], find_subject_rows(self.blank_form_page()))
        low_quality = cv2.GaussianBlur(image, (51, 51), 0)
        self.assertEqual([], find_subject_rows(low_quality))


if __name__ == "__main__":
    unittest.main()
