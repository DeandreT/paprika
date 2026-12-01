"""Score the native test capture against the original English labels, offline."""

import argparse
from collections import Counter
import json
import subprocess
import sys
from pathlib import Path
from zipfile import ZipFile

from generate import HERE, generate

SCRIPTS = HERE.parents[2] / "scripts"
sys.path.insert(0, str(SCRIPTS))
from comparison_evidence import BASELINE, CAPTURE, capture_digest, load_baseline, read_capture, sha
from evaluate import compare, page_map, read_json


def write(path, payload):
    with path.open("x", encoding="utf-8") as file:
        json.dump(payload, file, indent=2)
        file.write("\n")


def bind(labels, prediction):
    """Resolve occurrence IDs using server order; labels remain unchanged."""
    sources = prediction["reviewSources"] if "reviewSources" in prediction else prediction["sources"]
    return {"packetId": prediction["id"], "documents": [
        {**label, "pages": [
            {"sourceId": sources[page["sourceOrdinal"] - 1]["id"], "pageNumber": page["pageNumber"]}
            for page in label["pages"]
        ]} for label in labels["documents"]
    ]}


def ordered_document_key(document, pages):
    return document["type"], tuple(pages[pid] for pid in document["pageIds"])


def labeled_document_key(document):
    return document["type"], tuple((page["sourceId"], page["pageNumber"]) for page in document["pages"])


def shipment_score(packet, truth, rows):
    pages = page_map(packet)
    docs = {ordered_document_key(doc, pages): doc for doc in packet["documents"]}
    counts = Counter({outcome: 0 for outcome in
                      ("correct", "wrong", "unverified", "unmatched", "unscored", "unprovenAbsence")})
    for label in truth["documents"]:
        document = docs.get(labeled_document_key(label))
        if "recordId" not in label:
            counts["unscored"] += 1
        elif document is None:
            counts["unmatched"] += 1
        else:
            row = rows.get(document["id"])
            if row is None or row["status"] != "verified":
                # An empty or ambiguous lookup does not prove a real shipment is absent.
                counts["unprovenAbsence" if label["recordId"] is None else "unverified"] += 1
            else:
                actual = row["reference"], [match["recordId"] for match in row["matches"]]
                expected = label["businessReference"], [label["recordId"]]
                counts["correct" if actual == expected else "wrong"] += 1
    return dict(counts)


def reviewed_fields(path, packet, truth):
    """Score approved field values only on exactly aligned, correctly typed documents."""
    with ZipFile(path) as archive:
        fields = json.loads(archive.read("fields.json"))
    if (fields["packetId"], fields["revision"], fields["workflowHash"]) != (
            packet["id"], packet["revision"], packet["workflow"]["hash"]):
        raise ValueError("fields.json belongs to another approved revision.")
    values = {doc["documentId"]: doc["fields"] for doc in fields["documents"]}
    pages = page_map(packet)
    actual_docs = {ordered_document_key(doc, pages): doc for doc in packet["documents"]}
    counts = Counter({key: 0 for key in
                      ("correct", "wrong", "missing", "unexpected", "unscored", "unchecked")})
    for label in truth["documents"]:
        fields = label["fields"]
        actual = actual_docs.get(labeled_document_key(label))
        if actual is None or actual["id"] not in values:
            counts["unchecked"] += len(fields)
            continue
        delivered = {value["name"]: value for value in values[actual["id"]]}
        counts["unscored"] += len(delivered.keys() - fields.keys())
        for name, expected in fields.items():
            value = delivered.get(name)
            if value is None or value["kind"] != expected["kind"]:
                counts["unchecked"] += 1
                continue
            if value["value"] == expected["value"]:
                counts["correct"] += 1
            elif value["value"] is None:
                counts["missing"] += 1
            elif expected["value"] is None:
                counts["unexpected"] += 1
            else:
                counts["wrong"] += 1
    return dict(counts)


def score(evidence, out):
    labels = read_json(HERE / "source-labels.json")
    out.mkdir(parents=True, exist_ok=False)
    inputs = out / "inputs"
    generate(inputs)
    attachments = [dict(item, ordinal=i) for i, item in enumerate(labels["attachments"], 1)]
    # No peer system was run for this case. Keep both stages explicitly missing.
    baseline = inputs / "baseline.json"
    write(baseline, dict(schema=BASELINE, attachments=attachments, prediction=None, review=None))
    originals, _, _, _ = load_baseline(baseline)
    capture = dict(read_json(evidence / "comparison-stages.json"), schema=CAPTURE)
    capture["captureSha256"] = capture_digest(capture)
    provenance, _, _ = read_capture(capture, originals)
    portable = out / "capture.json"
    write(portable, capture)
    replay = subprocess.run([
        sys.executable, "-B", str(SCRIPTS / "compare_packets.py"), "replay",
        str(baseline), str(portable), "--out", str(out / "comparison"),
    ], check=False)
    if replay.returncode != 3:
        raise ValueError(f"Expected missing peer evidence; comparison exited {replay.returncode}.")

    prediction = read_json(evidence / "prediction.json")
    review = read_json(evidence / "review.json")
    release = read_json(evidence / "reference-review.json")
    if not (review["revision"] == release["revision"] == provenance["reviewRevision"]
            and review["id"] == release["packetId"] == provenance["packetId"] == prediction["id"]
            and review["status"] == "approved" and release["canRelease"]):
        raise ValueError("Reviewed packet and release evidence are not the same approved revision.")
    for key, public in (("prediction", prediction), ("review", review)):
        frozen = json.loads(capture[key]["packetJson"])
        if any(public[member] != frozen[member]
               for member in ("id", "revision", "status", "workflow", "pages", "documents")):
            raise ValueError(f"Saved {key} API snapshot does not match native evidence.")
    initial_rows = [json.loads(row) for row in capture["prediction"]["referenceJson"]]
    reviewed_rows = [json.loads(row) for row in capture["review"]["referenceJson"]]
    if {row["documentId"]: row for row in reviewed_rows} != {
            row["documentId"]: row for row in release["results"]}:
        raise ValueError("Release decision differs from captured current reference evidence.")
    truth = bind(labels, prediction)
    write(out / "truth.json", truth)
    before = compare(prediction, truth, extraction_run=read_json(evidence / "run.json"),
                     review_history=read_json(evidence / "history.json"))
    before["shipmentVerification"] = shipment_score(
        prediction, truth, {row["documentId"]: row for row in initial_rows})
    expected_docs = [labeled_document_key(label) for label in truth["documents"]]
    before_pages = page_map(prediction)
    before["exactPacketDocumentOrder"] = [
        ordered_document_key(doc, before_pages) for doc in prediction["documents"]] == expected_docs
    after_pages = page_map(review)
    reviewed_docs = [ordered_document_key(doc, after_pages) for doc in review["documents"]]
    after = {
        "snapshotProvenance": "approved-review",
        "revision": review["revision"],
        "expectedDocuments": len(expected_docs),
        "fullyCorrectDocuments": sum((Counter(expected_docs) & Counter(reviewed_docs)).values()),
        "exactPacketDocumentOrder": expected_docs == reviewed_docs,
        "shipmentVerification": shipment_score(
            review, truth, {row["documentId"]: row for row in reviewed_rows}),
        "fields": reviewed_fields(evidence / "approved.zip", review, truth),
    }
    retry = read_json(evidence / "delivery-retry.json")
    simulated_zip = evidence / "simulation.zip"
    with ZipFile(simulated_zip) as archive:
        receipt = json.loads(archive.read("delivery-receipt.json"))
    if not (retry["revision"] == review["revision"] == receipt["revision"]
            and retry["deliveryId"] == receipt["deliveryId"]
            and retry["sha256"] == sha(simulated_zip.read_bytes())
            and retry["attemptsAfterRetry"] == retry["attemptsBeforeRetry"] + 1
            and receipt["transport"] == "simulation" and receipt["externalSystemContacted"] is False):
        raise ValueError("Simulator evidence differs from the recovered approved revision or bytes.")
    write(out / "scores.json", {"mode": "simulation", "language": labels["language"],
                                 "prediction": before, "review": after, "deliveryRetry": retry})
    if not (after["exactPacketDocumentOrder"] and
            after["shipmentVerification"]["correct"] == len(expected_docs) and
            after["fields"]["correct"] == sum(len(label["fields"]) for label in truth["documents"])):
        raise ValueError("Approved documents, verified shipments or labeled fields differ from independent truth.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("evidence", type=Path, help="Evidence from LocalPaperworkTests")
    parser.add_argument("out", type=Path, help="New directory for replay and scores")
    args = parser.parse_args()
    score(args.evidence.resolve(), args.out.resolve())
