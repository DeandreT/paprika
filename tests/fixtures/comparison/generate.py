"""Write three synthetic attachment occurrences and their saved peer outcomes."""

import argparse
import hashlib
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "receiving"))
from generate_pdf import render


def generate(root):
    root.mkdir(parents=True, exist_ok=False)
    invoice = ["Invoice\nShipment: SAMPLE-A\nPage 1 of 2", "Invoice continuation\nPage 2 of 2"]
    proof = ["Proof of delivery\nShipment: SAMPLE-B"]
    attachments = []
    for ordinal, pages in enumerate((invoice, proof, proof), 1):
        path = Path(str(ordinal)) / "sample.pdf"
        (root / path.parent).mkdir()
        raw = render(pages)
        (root / path).write_bytes(raw)
        attachments.append(dict(ordinal=ordinal, path=path.as_posix(), pageCount=len(pages),
                                sha256=hashlib.sha256(raw).hexdigest()))

    def document(kind, coords, candidates):
        return dict(type=kind, pages=[dict(sourceOrdinal=s, pageNumber=p) for s, p in coords],
                    shipment=dict(candidates=candidates, businessReference=None, lookupStatus="notRun",
                                  lookupReference=None, recordIds=[]))

    first = document("invoice", [(1, 1), (1, 2)], ["SAMPLE-A"])
    second = document("pod", [(2, 1)], ["SAMPLE-B"])
    third = document("pod", [(3, 1)], ["SAMPLE-B"])
    baseline = dict(schema="packet-comparison-baseline/v1", attachments=attachments,
                    prediction=dict(documents=[first, dict(second, type="bol"), third]),
                    review=dict(documents=[first, second, third], status="approved"))
    (root / "baseline.json").write_text(json.dumps(baseline, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    generate(parser.parse_args().directory)
