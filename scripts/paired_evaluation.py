"""Score a local, fixed roster against independent labels and saved v1 packet evidence."""

import argparse
import json
import stat
import sys
from collections import Counter, defaultdict
from pathlib import Path

from compare_packets import MATCH, check
from comparison_evidence import (STAGES, capture_digest, documents, file_json, load_baseline, local,
                                 page_key, positive, read_capture, sha)
from evaluate import digest, index_by, nonblank, require


SIDES = ("baseline", "paprika")
INVALID = (OSError, ValueError, KeyError, IndexError, TypeError, AttributeError, RecursionError, OverflowError)


def roster(case):
    sources = index_by(case["sources"], "sourceId")
    require(1 <= len(sources) <= 50 and nonblank(case.get("cohort", "all")), "Invalid case.")
    attachments = []
    for i, source in enumerate(sources.values(), 1):
        require(nonblank(source["name"]) and digest(source["sha256"]) and positive(source["pageCount"]),
                "Invalid source.")
        attachments.append(dict(ordinal=i, name=source["name"], sha256=source["sha256"], pageCount=source["pageCount"]))
    require(sum(a["pageCount"] for a in attachments) <= 250, "Too many pages.")
    labels = documents(case["expected"], attachments)
    for raw, doc in zip(case["expected"], labels):
        require(set(raw) <= {"type", "pages", "shipment"} and doc["type"], "Missing or unsupported label.")
        fields = doc["shipment"]
        require(all(fields.values()), "Empty label.")
        if "lookupStatus" in fields:
            require(fields["lookupStatus"] not in ("unavailable", "notRun"), "Expected a lookup outcome.")
        if "recordIds" in fields or "lookupReference" in fields:
            require("lookupStatus" in fields, "Expected lookup status.")
        if fields.get("lookupStatus") == "verified":
            require("recordIds" in fields, "Expected verified record identity.")
    return list(sources), attachments, labels


def index_evidence(root, row, used):
    """Reserve identities independently of whether the row can be scored."""
    side = row["side"]
    key = row["caseId"], side
    receipt = row.get("businessReceipt")
    if isinstance(receipt, dict) and nonblank(receipt.get("id")):
        used[side, "receipt", receipt["id"]].append(key)
    if "file" not in row:
        return None
    rel = Path(row["file"])
    require(not rel.anchor and ".." not in rel.parts, "Expected a relative path.")
    path = local(root / rel)
    require(path.is_relative_to(root) and stat.S_ISREG(path.stat().st_mode), "Expected a local evidence file.")
    if side == "baseline":
        capture, fingerprint = None, sha(path.read_bytes())
    else:
        capture, fingerprint = file_json(path)
        # Derive the identity from the payload, never an unverified checksum claim.
        used[side, "capture", capture_digest(capture)].append(key)
    used[side, "file", fingerprint].append(key)
    return path, fingerprint, capture


def observation(root, rows, ids, attachments, used):
    evidence = file_error = None
    for row in rows:
        try:
            evidence = index_evidence(root, row, used)
        except FileNotFoundError:
            file_error = "missingFile"
        except (*INVALID, RuntimeError):  # Path.resolve raises RuntimeError for loops before Python 3.13.
            file_error = "invalid"
    if len(rows) != 1:
        return {"state": "duplicate" if rows else "missing"}, {}
    row = rows[0]
    try:
        require(row["sourceIds"] == ids, "Wrong original occurrences.")
        state = row["state"]
        require(state in ("complete", "blocked", "timeout"), "Invalid state.")
        info = {"state": state}
        if "humanSeconds" in row:
            seconds = row["humanSeconds"]
            require(type(seconds) is int and seconds >= 0, "Invalid effort.")
            info["humanSeconds"] = seconds
        if "transport" in row:
            require(row["transport"] in ("sent", "failed"), "Invalid transport.")
            info["transport"] = row["transport"]
        if state != "complete":
            require("file" not in row and "businessReceipt" not in row, "Conflicting evidence.")
            return info, {}
        if "businessReceipt" in row:
            receipt = row["businessReceipt"]
            require(receipt["caseId"] == row["caseId"] and nonblank(receipt["id"]) and
                    receipt["status"] in ("accepted", "rejected"), "Invalid receipt.")
            info["businessReceipt"] = receipt["status"]
        if file_error:
            return {"state": file_error}, {}
        require(evidence is not None, "Missing evidence path.")
        path, fingerprint, capture = evidence
        if row["side"] == "baseline":
            actual, _, stages, checked = load_baseline(path)
            require(checked == fingerprint, "Baseline changed while scoring.")
            require(actual == attachments, "Wrong originals.")
            info["lineageUnavailable"] = [k for k, v in stages.items() if v and v["lineage"] == "unavailable"]
            stages = {k: v["documents"] for k, v in stages.items() if v and v["lineage"] == "originalPages"}
        else:
            provenance, stages, _ = read_capture(capture, attachments)
            info["captureSha256"] = provenance["captureSha256"]
        info["fileSha256"] = fingerprint
        info["scoredStages"] = [stage for stage in STAGES if stages.get(stage)]
        return info, stages
    except FileNotFoundError:
        return {"state": "missingFile"}, {}
    except INVALID:
        return {"state": "invalid"}, {}


def values(docs):
    """Align types by original page and fields by exact ordered document, not generated IDs."""
    result = {}
    for doc in docs or []:
        pages = tuple(map(page_key, doc["pages"]))
        for p in pages:
            result["pages", p] = True
            result["type", p] = doc["type"]
            result["group", p] = (doc["ordinal"], pages)
        fields = doc["shipment"]
        status = fields.get("lookupStatus")
        if status in ("candidate", "verified", "ambiguous", "notFound"):
            if status != "verified" or fields.get("recordIds"):
                result["verification", pages] = (status, fields.get("recordIds"))
        for key, value in fields.items():
            if key in ("lookupReference", "recordIds") and doc["shipment"].get("lookupStatus") in (
                    None, "unavailable", "notRun"):
                continue
            if key == "lookupStatus" and value in ("unavailable", "notRun"):
                continue
            if value:
                result[key, pages] = value
    return result


def score(labels, stages):
    expected = values(labels)
    observed = {s: values(stages[s]) for s in SIDES}
    counts = defaultdict(Counter)
    for (key, unit), target in expected.items():
        # Count each expected document once, using its first page to locate both proposals.
        if key == "verification" and target[0] != "verified":
            continue
        if key == "group" and unit != target[1][0]:
            continue
        metric = counts[key]
        metric["expected"] += 1
        pair = {}
        for side in SIDES:
            actual = observed[side].get((key, unit))
            if actual is not None:
                pair[side] = {key: actual}
            metric[side + "Covered"] += int(actual is not None)
            metric[side + "Correct"] += int(actual == target)
        metric["paired"] += int(len(pair) == 2)
        for side in SIDES:
            metric[side + "PairedCorrect"] += int(len(pair) == 2 and pair[side][key] == target)
        agree = len(pair) == 2 and check(pair["baseline"], pair["paprika"], key) == MATCH
        metric["agree"] += int(agree)
        metric["bothCorrect"] += int(agree and pair["baseline"][key] == target)
    return dict(counts)


def summarize(cases):
    summary = {"expectedCases": len(cases)}
    for side in SIDES:
        observations = [c[side] for c in cases]
        times = [o["humanSeconds"] for o in observations if "humanSeconds" in o]
        summary[side] = {"states": Counter(o["state"] for o in observations),
                         "effortCases": len(times), "humanSeconds": sum(times),
                         "transport": Counter(o.get("transport", "unknown") for o in observations),
                         "businessReceipt": Counter(o.get("businessReceipt", "unknown") for o in observations)}
    for stage in STAGES:
        metrics = defaultdict(Counter)
        for case in cases:
            for name, counts in case[stage].items():
                metrics[name].update(counts)
        summary[stage] = dict(metrics)
    return summary


def evaluate(path):
    path = local(path)
    batch, fingerprint = file_json(path)
    require(batch["schema"] == "paired-evaluation/v1" and isinstance(batch["observations"], list), "Invalid batch.")
    cases = index_by(batch["cases"], "caseId")
    require(cases, "Empty roster.")
    rows = defaultdict(list)
    for row in batch["observations"]:
        require(row["caseId"] in cases and row["side"] in SIDES, "Unknown observation.")
        rows[row["caseId"], row["side"]].append(row)

    evidence = {}
    used = defaultdict(list)
    for case_id, case in cases.items():
        ids, attachments, labels = roster(case)
        for side in SIDES:
            key = case_id, side
            info, stages = observation(path.parent, rows[key], ids, attachments, used)
            evidence[key] = info, stages, labels
    duplicates = {key for keys in used.values() if len(keys) > 1 for key in keys}
    results = []
    cohorts = defaultdict(list)
    for case_id, case in sorted(cases.items()):
        result = {"caseId": case_id, "sourceIds": [s["sourceId"] for s in case["sources"]]}
        outcomes = {}
        for side in SIDES:
            key = case_id, side
            info, stages, labels = evidence[key]
            if key in duplicates and info["state"] == "complete":
                info, stages = {"state": "duplicate"}, {}
            result[side] = info
            outcomes[side] = stages
        for stage in STAGES:
            result[stage] = score(labels, {s: outcomes[s].get(stage) for s in SIDES})
        if "cohort" in case:
            result["cohort"] = case["cohort"]
            cohorts[case["cohort"]].append(result)
        results.append(result)
    return {"schema": "paired-evaluation-report/v1", "batchSha256": fingerprint, "cases": results,
            "total": summarize(results), "cohorts": {k: summarize(v) for k, v in cohorts.items()}}


def readable(total):
    lines = [f"Expected cases: {total['expectedCases']}"]
    for side in SIDES:
        data = total[side]
        lines.append(f"{side}: {dict(data['states'])}; human {data['humanSeconds']}s over {data['effortCases']} cases; "
                     f"sent {data['transport']['sent']}; business accepted {data['businessReceipt']['accepted']}")
    lines.append("stage/metric: expected | baseline correct/covered | paprika correct/covered | agree/paired | both correct")
    for stage in STAGES:
        for key, m in sorted(total[stage].items()):
            lines.append(f"{stage}/{key}: {m['expected']} | {m['baselineCorrect']}/{m['baselineCovered']} | "
                         f"{m['paprikaCorrect']}/{m['paprikaCovered']} | {m['agree']}/{m['paired']} | {m['bothCorrect']}")
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("batch", type=Path)
    parser.add_argument("--json", action="store_true", help="Print machine-readable report instead of summary")
    args = parser.parse_args()
    try:
        result = evaluate(args.batch)
        print(json.dumps(result, indent=2, sort_keys=True) if args.json else readable(result["total"]))
    except INVALID:
        parser.exit(2, "Invalid batch: check roster, labels and observation identities.\n")


if __name__ == "__main__":
    sys.exit(main())
