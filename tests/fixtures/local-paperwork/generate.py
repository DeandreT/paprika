"""Generate four ordered English paperwork attachments from the fixture's original pages."""

import argparse
import hashlib
import json
import struct
import sys
import zlib
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "receiving"))
from generate_pdf import render


# Five columns by seven rows, expressed as hexadecimal row masks.
GLYPHS = {
    "A": "0E11111F111111", "B": "1E11111E11111E", "C": "0F10101010100F",
    "D": "1E11111111111E", "E": "1F10101E10101F", "G": "0F10101711110F",
    "H": "1111111F111111", "I": "1F04040404041F", "K": "11121418141211",
    "M": "111B1515111111", "N": "11191915131311", "O": "0E11111111110E",
    "P": "1E11111E101010", "R": "1E11111E141211", "S": "0F10100E01011E",
    "T": "1F040404040404", "U": "1111111111110E", "V": "11111111110A04",
    "W": "1111111515150A", "0": "0E11131519110E", "1": "040C040404040E",
    "4": "02060A121F0202", "6": "0608101E11110E", "7": "1F010204080808",
    " ": "00000000000000", ":": "00040400040400", "-": "0000001F000000",
}


def receipt_png(text):
    lines = text.splitlines()
    scale, margin, line_height = 6, 30, 60
    width = 2 * margin + max(map(len, lines)) * 6 * scale
    height = 2 * margin + len(lines) * line_height
    rows = [bytearray(b"\xff" * width) for _ in range(height)]
    for y, line in enumerate(lines):
        for x, letter in enumerate(line):
            for row, bits in enumerate(bytes.fromhex(GLYPHS[letter])):
                for column in range(5):
                    if bits & (16 >> column):
                        start = margin + (x * 6 + column) * scale
                        top = margin + y * line_height + row * scale
                        for pixel_row in rows[top:top + scale]:
                            pixel_row[start:start + scale] = b"\0" * scale

    def chunk(kind, payload):
        return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload))

    scanlines = b"".join(b"\0" + row for row in rows)
    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 0, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(scanlines, 9))
            + chunk(b"IEND", b""))


def generate(root, fixture=HERE):
    pages = json.loads((fixture / "pages.json").read_text(encoding="utf-8"))
    labels = json.loads((fixture / "source-labels.json").read_text(encoding="utf-8"))
    root.mkdir(parents=True, exist_ok=False)
    for attachment in labels["attachments"]:
        path = root / attachment["path"]
        lines = pages[path.name]
        if len(lines) != attachment["pageCount"]:
            raise ValueError(f"Original page count changed for {attachment['path']}.")
        path.parent.mkdir(exist_ok=True)
        if path.suffix == ".png":
            raw = receipt_png(lines[0])
            if raw != (fixture / "receipt.png").read_bytes():
                raise ValueError("The embedded receipt differs from the deterministic raster generator.")
        else:
            raw = render(lines)
        if hashlib.sha256(raw).hexdigest() != attachment["sha256"]:
            raise ValueError(f"Original fixture bytes changed for {attachment['path']}.")
        path.write_bytes(raw)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--order-only", action="store_true", help="Generate the independent no-shipment control.")
    args = parser.parse_args()
    generate(args.directory, HERE / "order-only" if args.order_only else HERE)
