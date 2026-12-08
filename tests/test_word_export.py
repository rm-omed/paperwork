import sys
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

from docx import Document
from pypdf import PdfReader
from reportlab.pdfgen import canvas

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "engine"))

from word_export import export_word, paragraph_text, write_table
from word_layout import Grid, Line, logical_text, normalized


class WordExportTests(unittest.TestCase):
    def test_rtl_reading_order_retains_latin_reference_and_digits(self):
        physical = ".رانيد 1,250.50 غلبملاو ABC-123 عجرملا"
        logical = "المرجع ABC-123 والمبلغ 1,250.50 دينار."
        self.assertEqual(logical_text(list(physical)), logical)
        paragraph = Document().add_paragraph()
        paragraph_text(paragraph, Line(logical, (0, 0, 1, 1)))
        self.assertEqual(paragraph.text, logical)
        self.assertTrue(paragraph._p.xpath("./w:pPr/w:bidi"))
        self.assertEqual(paragraph._p.pPr.jc.get("{http://schemas.openxmlformats.org/wordprocessingml/2006/main}val"), "start")

    def test_arabic_presentation_forms_and_optional_glyph_repair(self):
        self.assertEqual(normalized("\ufed8\ufbfe\u0631", arabic=True), "قير")
        self.assertEqual(normalized("\ufbfe", arabic=False), "\u06cc")
        self.assertEqual(normalized("١٢٣٫٤٥"), "١٢٣٫٤٥")

    def test_rtl_table_preserves_merged_cell_and_numeric_value(self):
        document = Document()
        grid = Grid([0, 100, 200, 300], [0, 20, 40], [
            ((0, 0, 200, 20), [Line("التفاصيل", (0, 0, 1, 1))]),
            ((200, 0, 300, 20), [Line("المنتج", (0, 0, 1, 1))]),
            ((0, 20, 100, 40), [Line("١٢٣٫٤٥", (0, 0, 1, 1))]),
            ((100, 20, 200, 40), [Line("الكمية", (0, 0, 1, 1))]),
            ((200, 20, 300, 40), [Line("دفتر", (0, 0, 1, 1))]),
        ])
        write_table(document, grid, 500)
        table = document.tables[0]
        self.assertEqual([cell.text for cell in table.rows[1].cells], ["دفتر", "الكمية", "١٢٣٫٤٥"])
        self.assertEqual(table.cell(0, 1).grid_span, 2)
        self.assertTrue(table._tbl.xpath("./w:tblPr/w:bidiVisual"))

    def test_page_selection_and_visual_fallback_through_export(self):
        with TemporaryDirectory() as scratch:
            source = Path(scratch) / "source.pdf"
            destination = Path(scratch) / "document.docx"
            pdf = canvas.Canvas(str(source))
            pdf.drawString(72, 760, "First page")
            pdf.showPage()
            pdf.drawString(72, 760, "Second page")
            pdf.showPage()
            pdf.rect(72, 650, 100, 100)
            pdf.save()
            result = export_word({
                "documents": [{"path": str(source), "frames": [1, 2]}],
                "destination": str(destination),
                "options": {"recognition": "never"},
            }, lambda message: None)
            converted = Document(destination)
            self.assertEqual(result["summary"], {"pages": 2, "tables": 0, "ocr": 0, "visual": 1, "cellImages": 0})
            self.assertEqual([p.text for p in converted.paragraphs if p.text], ["Second page"])
            self.assertEqual(len(converted.inline_shapes), 1)
            self.assertEqual(len(PdfReader(source).pages), 3)

    def test_borderless_table_keeps_multiline_spacing_out_and_full_headers_in(self):
        with TemporaryDirectory() as scratch:
            source = Path(scratch) / "source.pdf"
            destination = Path(scratch) / "document.docx"
            pdf = canvas.Canvas(str(source))
            cells = [("Item", "Quantity", "Unit price"), ("Pencil", "30", "1.25"),
                     ("Paper", "40", "2.25"), ("Binder", "50", "3.25")]
            for row, values in enumerate(cells):
                for x, value in zip((74, 235, 400), values):
                    pdf.drawString(x, 770 - row * 20, value)
            pdf.save()
            export_word({"documents": [{"path": str(source), "frames": [0]}],
                         "destination": str(destination),
                         "options": {"tables": "borderless", "recognition": "never"}}, lambda message: None)
            output = Document(destination)
            self.assertEqual(len(output.tables), 1)
            self.assertEqual([tuple(cell.text for cell in row.cells) for row in output.tables[0].rows], cells)


if __name__ == "__main__":
    unittest.main()
