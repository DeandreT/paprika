"""Generate the offline receiving fixture with the same byte layout as Pdfs.Synthetic."""

import argparse
import hashlib
import json
from pathlib import Path


HERE = Path(__file__).resolve().parent


def render(pages):
    objects = [
        "<< /Type /Catalog /Pages 2 0 R >>",
        "",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
    ]
    kids = []
    for page in pages:
        page_id = len(objects) + 1
        kids.append(f"{page_id} 0 R")
        objects.append(
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] "
            f"/Resources << /Font << /F1 3 0 R >> >> /Contents {page_id + 1} 0 R >>"
        )
        lines = [
            "(" + line.replace("\\", "\\\\").replace("(", "\\(").replace(")", "\\)") + ") Tj"
            for line in page.split("\n")
        ]
        content = "BT /F1 14 Tf 50 740 Td " + " 0 -24 Td ".join(lines) + " ET"
        objects.append(f"<< /Length {len(content.encode('ascii'))} >>\nstream\n{content}\nendstream")
    objects[1] = f"<< /Type /Pages /Count {len(pages)} /Kids [{' '.join(kids)}] >>"

    pdf = bytearray(b"%PDF-1.4\n")
    offsets = []
    for i, obj in enumerate(objects, start=1):
        offsets.append(len(pdf))
        pdf.extend(f"{i} 0 obj\n{obj}\nendobj\n".encode("ascii"))
    start = len(pdf)
    size = len(objects) + 1
    pdf.extend(f"xref\n0 {size}\n0000000000 65535 f \n".encode("ascii"))
    for offset in offsets:
        pdf.extend(f"{offset:010} 00000 n \n".encode("ascii"))
    pdf.extend(f"trailer\n<< /Size {size} /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n".encode("ascii"))
    return pdf


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="PDF destination (synthetic-receiving.pdf)")
    args = parser.parse_args()
    pdf = render(json.loads((HERE / "pages.json").read_text(encoding="utf-8")))
    digest = hashlib.sha256(pdf).hexdigest()
    expected = json.loads((HERE / "expected.json").read_text(encoding="utf-8"))
    if digest != expected["sourceSha256"]:
        parser.exit(1, f"Fixture PDF differs from expected.json (generated SHA-256: {digest}).\n")
    args.output.write_bytes(pdf)
    print(f"{digest}  {args.output}")


if __name__ == "__main__":
    main()
