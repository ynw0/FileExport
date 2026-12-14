"""Generate offline, synthetic document fixtures for the bundled-tool test."""
import sys
import zipfile
from pathlib import Path
from docx import Document
from docx.shared import Pt
from openpyxl import Workbook
from pptx import Presentation
from pptx.util import Pt as SlidePt, Inches
from PIL import Image, ImageDraw, ImageFont
from reportlab.pdfgen import canvas
from openpyxl.drawing.image import Image as SheetImage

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

# 同一张色块图经过三种 Office 排版引擎，便于在页面图中核对。
picture = out / "mark.png"
Image.new("RGB", (120, 80), (23, 180, 90)).save(picture)
doc.add_picture(str(picture))
doc.save(out / "picture.docx")
book.active.add_image(SheetImage(str(picture)), "A4")
book.save(out / "picture.xlsx")
slide.shapes.add_picture(str(picture), Inches(1), Inches(3))
slides.save(out / "picture.pptx")

pdf = canvas.Canvas(str(out / "review.pdf"))
pdf.drawString(60, 720, "PDF review")
pdf.textAnnotation("Review note", Rect=(60, 600, 90, 630))
pdf.acroForm.textfield(name="Department", value="Engineering", x=60, y=650, width=180, height=25)
pdf.showPage()
pdf.save()

with zipfile.ZipFile(out / "members.zip", "w", zipfile.ZIP_DEFLATED) as bundle:
    bundle.writestr("材料/机密.txt", "工作秘密")
    bundle.write(out / "review.pdf", "材料/表单.pdf")
    bundle.writestr("材料/二进制.bin", b"\x00\x01")
