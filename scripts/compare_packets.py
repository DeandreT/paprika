"""Compare two saved processing outcomes for the same ordered original attachments."""

import argparse
import json
import sys
from pathlib import Path

from comparison_evidence import (REPORT, SHIPMENT_FIELDS, STAGES, file_json, intake_key, load_baseline, local,
                                 page_key, read_capture, read_json, require, sha)
from comparison_sandbox import FROZEN, collect, host, json_bytes, new_directory, sandbox_marker, submit, write_new


MATCH, DIFFERENT, MISSING = "agreement", "difference", "missingEvidence"
EXIT = {MATCH: 0, DIFFERENT: 1, MISSING: 3}


def verdict(checks):
    if DIFFERENT in checks:
        return DIFFERENT
    return MISSING if MISSING in checks else MATCH


def check(left, right, field):
    if field not in left or field not in right:
        return MISSING
    if field == "type" and (left[field] is None or right[field] is None):
        return MISSING
    if field == "lookupStatus" and "unavailable" in (left[field], right[field]):
        return MISSING
    return MATCH if left[field] == right[field] else DIFFERENT


def compare_stage(baseline, paprika, paprika_status, stage):
    missing = [name for name, docs in (("baseline", baseline), ("paprika", paprika)) if docs is None]
    lineage = baseline["lineage"] if baseline else None
    result = {"verdict": MISSING, "missingStages": missing, "baselineLineage": lineage,
              "baselineStatus": baseline.get("status") if baseline else None, "paprikaStatus": paprika_status,
              "baselineDocuments": baseline["documents"] if baseline else None,
              "paprikaDocuments": paprika, "documents": [], "pages": []}
    checks = []
    if stage == "review" or result["baselineStatus"] is not None:
        disposition = MISSING
        if paprika_status and result["baselineStatus"] in ("approved", "review"):
            disposition = MATCH if result["baselineStatus"] == paprika_status else DIFFERENT
        result["statusComparison"] = disposition
        checks.append(disposition)
    if missing or lineage == "unavailable":
        result["verdict"] = verdict(checks + [MISSING])
        return result
    page_docs = {page_key(page): doc for doc in paprika for page in doc["pages"]}
    for doc in baseline["documents"]:
        overlaps = {}
        page_types = []
        for page in doc["pages"]:
            other = page_docs[page_key(page)]
            overlaps[other["ordinal"]] = other
            type_result = check(doc, other, "type")
            page_types.append(type_result)
            result["pages"].append({**page, "baselineDocument": doc["ordinal"], "paprikaDocument": other["ordinal"],
                                    "baselineType": doc["type"], "paprikaType": other["type"], "type": type_result})
        peer = next(iter(overlaps.values()))
        same_members = len(overlaps) == 1 and len(peer["pages"]) == len(doc["pages"])
        comparisons = {"membership": MATCH if same_members else DIFFERENT, "type": verdict(page_types)}
        if same_members:
            comparisons["pageOrder"] = check(doc, peer, "pages")
            comparisons["documentOrder"] = check(doc, peer, "ordinal")
            for key in SHIPMENT_FIELDS:
                comparisons[key] = check(doc["shipment"], peer["shipment"], key)
                if key in ("lookupReference", "recordIds") and any(
                        d["shipment"].get("lookupStatus") == "unavailable" for d in (doc, peer)):
                    comparisons[key] = MISSING
        checks.extend(comparisons.values())
        result["documents"].append({"baselineDocument": doc["ordinal"], "paprikaDocuments": list(overlaps),
                                    "checks": comparisons, "verdict": verdict(comparisons.values())})
    result["verdict"] = verdict(checks)
    return result


def report(attachments, stages, capture, baseline_sha, capture_sha):
    provenance, paprika, receipt = read_capture(capture, attachments)
    statuses = {"prediction": "review", "review": provenance["reviewStatus"]}
    comparisons = {stage: compare_stage(stages[stage], paprika[stage], statuses[stage], stage) for stage in STAGES}
    return {"schema": REPORT, "verdict": verdict([s["verdict"] for s in comparisons.values()]),
            "baselineFileSha256": baseline_sha, "captureFileSha256": capture_sha,
            "paprika": provenance, "attachments": receipt, "stages": comparisons}


def readable(result):
    lines = [f"Paired comparison: {result['verdict']}", f"Paprika packet: {result['paprika']['packetId']}"]
    for stage, rows in result["stages"].items():
        lines.append(f"\n{stage}: {rows['verdict']}")
        if rows["missingStages"]:
            lines.append("  Missing stage: " + ", ".join(rows["missingStages"]))
        if rows["baselineLineage"] == "unavailable":
            lines.append("  Original baseline page lineage unavailable; no document pairs scored.")
        if rows["baselineStatus"]:
            lines.append("  Recorded baseline status: " + rows["baselineStatus"])
        if "statusComparison" in rows:
            lines.append(f"  Disposition: {rows['statusComparison']} (baseline={rows['baselineStatus'] or 'unavailable'}, "
                         f"paprika={rows['paprikaStatus'] or 'unavailable'})")
        for name in ("baseline", "paprika"):
            for doc in rows[name + "Documents"] or []:
                pages = ", ".join(f"{a}:{p}" for a, p in map(page_key, doc["pages"])) if doc["pages"] else "unmapped"
                shipment = json.dumps(doc["shipment"], ensure_ascii=True, sort_keys=True)
                lines.append(f"  {name} #{doc['ordinal']} {doc['type'] or '(unlabeled)'} [{pages}] {shipment}")
                ref = doc.get("referenceEvidence")
                if ref and ref["shipmentBasis"] is None:
                    lines.append(f"    Recorded lookup: {ref['status']} {json.dumps(ref['recordedRecordIds'])}; "
                                 "shipment kind not established.")
                if ref and ref["resultHashCheck"] in ("originalMatchSetUnavailable", "carriedSelectionOnly"):
                    lines.append(f"    Recorded selection: {json.dumps(ref['recordedRecordIds'])}; "
                                 "original lookup match set unavailable, verification not scored.")
        for row in rows["documents"]:
            detail = ", ".join(f"{k}={v}" for k, v in row["checks"].items() if v != MATCH)
            lines.append(f"  baseline #{row['baselineDocument']} / paprika {row['paprikaDocuments']}: "
                         f"{row['verdict']}" + (f" ({detail})" if detail else ""))
    return "\n".join(lines) + "\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    replay = commands.add_parser("replay", help="Offline comparison using a saved portable capture")
    submit_cmd = commands.add_parser("local", help="Submit originals to a runner-owned isolated Simulation")
    capture_cmd = commands.add_parser("capture", help="Read-only recapture of the same retained sandbox")
    review_cmd = commands.add_parser("review", help="Host the retained sandbox for an independent reviewer")
    for cmd in (submit_cmd, capture_cmd, replay):
        cmd.add_argument("baseline", type=Path)
        cmd.add_argument("--out", required=True, type=Path, help="New output directory")
    replay.add_argument("capture", type=Path)
    for cmd in (submit_cmd, capture_cmd, review_cmd):
        cmd.add_argument("--sandbox", type=Path, required=True)
    for cmd in (submit_cmd, review_cmd):
        cmd.add_argument("--app", type=Path, required=True, help="Trusted published paprika.Api.dll")
        cmd.add_argument("--timeout", type=int, default=60, choices=range(1, 601), metavar="1..600")
    submit_cmd.add_argument("--workflow", required=True)
    submit_cmd.add_argument("--version", type=int, required=True)
    args = parser.parse_args()
    try:
        if args.command == "review":
            root, app = local(args.sandbox), local(args.app)
            marker = sandbox_marker(root, app)
            require((root / FROZEN).is_file(), "Complete the initial local capture before starting review.")
            require((app.parent / "wwwroot" / "index.html").is_file(), "Review requires the package with its web UI.")
            pid = read_json(root / FROZEN)["intake"]["packetId"]
            with host(root, app, marker, args.timeout) as port:
                print(f"Review packet {pid} at http://127.0.0.1:{port}/", flush=True)
                input("Press Enter after saving your review to stop the sandbox.\n")
            return 0
        out = local(args.out)
        require(not out.exists(), "Use a new output directory; prior evidence is retained.")
        attachments, files, stages, baseline_sha = load_baseline(args.baseline)
        if args.command == "local":
            capture = submit(local(args.sandbox), local(args.app), attachments, files,
                             args.workflow, args.version, args.timeout)
        elif args.command == "capture":
            root = local(args.sandbox)
            marker = sandbox_marker(root)
            require(marker["key"] == intake_key(attachments, marker["workflowId"], marker["workflowVersion"]),
                    "Attachments do not belong to this sandbox intake.")
            capture = collect(root, marker, attachments)
        else:
            capture, capture_sha = file_json(args.capture)
        if args.command != "replay":
            capture_sha = sha(json_bytes(capture))
        result = report(attachments, stages, capture, baseline_sha, capture_sha)
        text = readable(result)
        with new_directory(out) as staged:
            if args.command != "replay":
                write_new(staged / "capture.json", capture)
            write_new(staged / "comparison.json", result)
            (staged / "comparison.txt").write_text(text, encoding="utf-8")
        print(text.rstrip())
        return EXIT[result["verdict"]]
    except (OSError, ValueError, EOFError, KeyError, IndexError, TypeError, AttributeError) as exc:
        detail = str(exc) if isinstance(exc, (ValueError, OSError)) else "Missing or malformed evidence member."
        print(f"Invalid comparison: {detail}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
