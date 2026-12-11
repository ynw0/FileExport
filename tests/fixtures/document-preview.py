"""Generate offline, synthetic document fixtures for the bundled-tool test."""
import sys
from pathlib import Path
from docx import Document
from docx.shared import Pt
from openpyxl import Workbook
from pptx import Presentation
from pptx.util import Pt as SlidePt, Inches
from PIL import Image, ImageDraw, ImageFont

out = Path(sys.argv[1])
out.mkdir(parents=True, exist_ok=True)
doc = Document()
r = doc.add_paragraph().add_run("内部")
r.font.size = Pt(24)
doc.add_paragraph("DOCUMENT PREVIEW TEST")
doc.save(out / "preview.docx")
book = Workbook()
book.active["A1"] = "内部"
book.active["A2"] = "DOCUMENT PREVIEW TEST"
book.active.column_dimensions["A"].width = 40
book.save(out / "preview.xlsx")
slides = Presentation()
slide = slides.slides.add_slide(slides.slide_layouts[6])
box = slide.shapes.add_textbox(Inches(1), Inches(1), Inches(8), Inches(3))
p = box.text_frame.paragraphs[0]
p.text = "内部 DOCUMENT PREVIEW TEST"
p.font.size = SlidePt(28)
slides.save(out / "preview.pptx")
im = Image.new("RGB", (1600, 900), "white")
draw = ImageDraw.Draw(im)
font = ImageFont.truetype(r"C:\Windows\Fonts\arial.ttf", 68)
draw.text((150, 300), "DOCUMENT PREVIEW TEST", fill="black", font=font)
draw.text((150, 420), "FILE EXPORT 12345", fill="black", font=font)
for ext in ("png", "jpg", "jpeg", "pdf"):
    im.save(out / ("preview." + ext), resolution=160.0)
