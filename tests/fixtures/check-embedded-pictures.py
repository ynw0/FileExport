import sys
from pathlib import Path
from PIL import Image

for name in ("embedded.docx", "embedded.xlsx", "embedded.pptx"):
    pages = (Path(sys.argv[1]) / ("rendered-" + name)).glob("*.image")
    for page in pages:
        with Image.open(page) as image:
            colors = image.convert("RGB").getdata()
            if sum(abs(r - 23) + abs(g - 180) + abs(b - 90) < 35 for r, g, b in colors) >= 100:
                break
    else:
        raise ValueError(f"{name}: embedded picture missing from rendered pages")
    print(f"{name}: embedded picture visible")
