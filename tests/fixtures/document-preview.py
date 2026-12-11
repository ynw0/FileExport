"""Generate offline, synthetic document fixtures for the bundled-tool test."""
import sys
from pathlib import Path
from docx import Document
from docx.shared import Pt
from openpyxl import Workbook
from pptx import Presentation
from pptx.util import Pt as SlidePt, Inches
from docx.shared import Inches as DocInches
from openpyxl.drawing.image import Image as ExcelImage
import pymupdf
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

doc = Document(out / "preview.docx")
doc.add_picture(str(out / "preview.png"), width=DocInches(5))
doc.save(out / "embedded.docx")
book = Workbook()
book.active["A1"] = "内部"
book.active.add_image(ExcelImage(str(out / "preview.png")), "A3")
book.save(out / "embedded.xlsx")
slides = Presentation(out / "preview.pptx")
slides.slides[0].shapes.add_picture(str(out / "preview.png"), Inches(1), Inches(2), width=Inches(6))
slides.save(out / "embedded.pptx")
pdf = pymupdf.open()
page = pdf.new_page()
page.insert_text((55, 90), "ANNOTATED PDF TEST", fontsize=24)
page.add_text_annot((70, 130), "工作秘密 - comment text")
page.add_highlight_annot(pymupdf.Rect(55, 65, 300, 96)).set_info(content="秘密")
field = pymupdf.Widget()
field.field_type = pymupdf.PDF_WIDGET_TYPE_TEXT
field.field_name = "机密"
field.field_value = "FORM VALUE 123"
field.rect = pymupdf.Rect(60, 220, 340, 255)
field.text_fontsize = 18
page.add_widget(field)
pdf.save(out / "annotated.pdf")
pdf.close()

import zipfile
import tarfile
import subprocess
with zipfile.ZipFile(out / "documents.zip", "w", compression=zipfile.ZIP_DEFLATED) as archive:
    archive.write(out / "preview.docx", "folder/preview.docx")
for name, mode in (("documents.tar", "w"), ("documents.tar.gz", "w:gz")):
    with tarfile.open(out / name, mode) as archive:
        archive.add(out / "preview.docx", arcname="folder/preview.docx")
subprocess.run([r"C:\Program Files\7-Zip\7z.exe", "a", "-t7z",
                str((out / "documents.7z").resolve()), "preview.docx"], cwd=out, check=True)
