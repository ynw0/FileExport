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
draw.rectangle((120, 100, 320, 200), fill=(23, 180, 90))
for ext in ("png", "jpg", "jpeg", "pdf", "bmp"):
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
note = page.add_text_annot((70, 130), "工作秘密 - comment text")
highlight = page.add_highlight_annot(pymupdf.Rect(55, 65, 300, 96))
highlight.set_info(content="秘密")
# PDF text strings use a UTF-16BE BOM for non-ASCII content. Explicitly write
# canonical strings so fixture generation does not depend on a library version's encoding.
def pdf_unicode(text):
    return "<FEFF" + text.encode("utf-16-be").hex().upper() + ">"
pdf.xref_set_key(note.xref, "Contents", pdf_unicode("工作秘密 - comment text"))
pdf.xref_set_key(highlight.xref, "Contents", pdf_unicode("秘密"))
field = pymupdf.Widget()
field.field_type = pymupdf.PDF_WIDGET_TYPE_TEXT
field.field_name = "classification"
field.field_value = "FORM VALUE 123"
field.rect = pymupdf.Rect(60, 220, 340, 255)
field.text_fontsize = 18
page.add_widget(field)
page = pdf.reload_page(page)
widget = next(page.widgets())
pdf.xref_set_key(widget.xref, "T", pdf_unicode("机密"))
pdf.xref_set_key(widget.xref, "TU", pdf_unicode("内部资料分类"))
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

(out / "report.html").write_text("<!doctype html><html lang='zh-CN'><meta charset='utf-8'><h1>设备检测报告</h1><p>内部测试样本，不含真实业务数据。</p><table><tr><th>项目</th><th>结果</th></tr><tr><td>温度</td><td>合格</td></tr></table></html>", encoding="utf-8")
(out / "readme.txt").write_text("FileExport 测试文件\n内部测试样本，不含真实业务数据。\n", encoding="utf-8")
(out / "list.csv").write_text("设备,数量,备注\n设备A,2,内部测试\n设备B,1,合格\n", encoding="utf-8")
with zipfile.ZipFile(out / "nested.zip", "w", compression=zipfile.ZIP_DEFLATED) as archive:
    archive.write(out / "report.html", "reports/report.html")
    archive.write(out / "documents.zip", "attachments/documents.zip")
    archive.write(out / "annotated.pdf", "reports/annotated.pdf")
with zipfile.ZipFile(out / "mixed.zip", "w", compression=zipfile.ZIP_DEFLATED) as archive:
    archive.write(out / "embedded.docx", "office/embedded.docx")
    archive.write(out / "embedded.xlsx", "office/embedded.xlsx")
    archive.write(out / "embedded.pptx", "office/embedded.pptx")
    archive.write(out / "annotated.pdf", "pdf/annotated.pdf")
    archive.write(out / "preview.png", "images/preview.png")
    archive.write(out / "nested.zip", "nested.zip")

import gzip
import shutil
shutil.copyfile(out / "documents.tar.gz", out / "documents.tgz")
with (out / "readme.txt.gz").open("wb") as file:
    with gzip.GzipFile(filename="", mode="wb", fileobj=file) as packed:
        packed.write((out / "readme.txt").read_bytes())
with (out / "header-name.gz").open("wb") as file:
    with gzip.GzipFile(filename="original.txt", mode="wb", fileobj=file) as packed:
        packed.write((out / "readme.txt").read_bytes())

# Standard OpenDocument samples, generated using odfpy only on the build machine.
from odf.opendocument import OpenDocumentText, OpenDocumentSpreadsheet, OpenDocumentPresentation
from odf.text import P
from odf.table import Table, TableRow, TableCell
from odf.draw import Page, Frame, TextBox
from odf.style import MasterPage, PageLayout, PageLayoutProperties
odt = OpenDocumentText()
odt.text.addElement(P(text="内部 DOCUMENT PREVIEW TEST"))
odt.save(str(out / "preview.odt"))
ods = OpenDocumentSpreadsheet()
sheet = Table(name="Sheet1")
row = TableRow()
cell = TableCell(valuetype="string")
cell.addElement(P(text="内部 DOCUMENT PREVIEW TEST"))
row.addElement(cell)
sheet.addElement(row)
ods.spreadsheet.addElement(sheet)
ods.save(str(out / "preview.ods"))
odp = OpenDocumentPresentation()
layout = PageLayout(name="Screen")
layout.addElement(PageLayoutProperties(pagewidth="28cm",pageheight="21cm",printorientation="landscape"))
odp.automaticstyles.addElement(layout)
master = MasterPage(name="Default",pagelayoutname=layout)
odp.masterstyles.addElement(master)
slide = Page(name="Slide1",masterpagename=master)
frame = Frame(x="2cm",y="2cm",width="24cm",height="5cm")
box = TextBox()
box.addElement(P(text="内部 DOCUMENT PREVIEW TEST"))
frame.addElement(box)
slide.addElement(frame)
odp.presentation.addElement(slide)
odp.save(str(out / "preview.odp"))

# Raster formats, including multipage TIFF and animated GIF.
im.save(out / "preview.gif", save_all=True, append_images=[im.copy()], duration=150)
im.save(out / "preview.tiff", save_all=True, append_images=[im.copy()])
im.save(out / "preview.webp", lossless=True)
icon = Image.new("RGB", (256,256), "white")
icon_draw = ImageDraw.Draw(icon)
icon_draw.text((12,90),"TEST",font=ImageFont.truetype(r"C:\Windows\Fonts\arial.ttf",56),fill="black")
icon.save(out / "preview.ico", sizes=[(256,256)])
import bz2
import lzma
for ext, compress in (("bz2",bz2.compress),("xz",lzma.compress)):
    (out / ("documents.tar."+ext)).write_bytes(compress((out / "documents.tar").read_bytes()))
    (out / ("readme.txt."+ext)).write_bytes(compress((out / "readme.txt").read_bytes()))

(out / "preview.svg").write_text("""<svg xmlns="http://www.w3.org/2000/svg" width="1000" height="500" viewBox="0 0 1000 500"><rect width="1000" height="500" fill="white"/><rect x="50" y="50" width="900" height="400" fill="#d6e7df"/><text x="100" y="240" font-family="Arial" font-size="48">SVG PREVIEW TEST</text></svg>""",encoding="utf-8")
(out / "report.html").write_text("""<!doctype html><html><head><meta charset="utf-8"><style>body{font:24px Arial;margin:50px} h1{color:#256348} table{border-collapse:collapse;width:80%}td,th{border:1px solid #666;padding:16px;background:#e5efea}</style></head><body><h1>HTML PREVIEW TEST</h1><table><tr><th>项目</th><th>结果</th></tr><tr><td>内部测试</td><td>合格</td></tr></table></body></html>""",encoding="utf-8")
