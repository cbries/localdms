import re
import subprocess
import tempfile
import unittest
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont


SCRIPT = Path(__file__).resolve().parents[2] / "src/Dms.Infrastructure/Ocr/Deskew.py"


class DeskewTests(unittest.TestCase):
    def run_deskew(self, image):
        with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as directory:
            source = Path(directory) / "source.png"
            target = Path(directory) / "target.png"
            image.save(source)
            result = subprocess.run(
                ["python3", str(SCRIPT), str(source), str(target), "150"],
                check=True, capture_output=True, text=True,
            )
            return result.stdout, target.exists()

    def test_strongly_rotated_text_is_corrected_in_both_directions(self):
        image = Image.new("RGB", (380, 180), "white")
        draw = ImageDraw.Draw(image)
        font = ImageFont.load_default()
        for line in range(9):
            draw.text((10, 8 + line * 18), f"Invoice {line} total 123.45 sample receipt", fill="black", font=font)
        image = image.resize((1140, 540), Image.Resampling.NEAREST)
        for angle in (-26, 26):
            with self.subTest(angle=angle):
                result, exists = self.run_deskew(image.rotate(angle, expand=True, fillcolor="white"))
                self.assertTrue(exists, result)
                match = re.search(r"um ([-\d.]+) Grad korrigiert", result)
                self.assertIsNotNone(match, result)
                self.assertAlmostEqual(float(match.group(1)), angle, delta=2)

    def test_blank_or_straight_page_is_not_rotated(self):
        blank = Image.new("RGB", (800, 600), "white")
        _, exists = self.run_deskew(blank)
        self.assertFalse(exists)

        draw = ImageDraw.Draw(blank)
        for line in range(8):
            draw.text((20, 20 + line * 35), "Rechnung 12345 Summe EUR", fill="black")
        _, exists = self.run_deskew(blank)
        self.assertFalse(exists)


if __name__ == "__main__":
    unittest.main()
