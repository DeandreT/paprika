"""Compare a frozen, pre-review packet JSON snapshot with independent reviewer labels.

No provider calls or private document content are included in the aggregate report.
"""

import argparse
import hashlib
import json
import re
from collections import Counter
from datetime import date
from decimal import Decimal, localcontext
from pathlib import Path


def page_map(packet):
    result = {}
    for page in packet["pages"]:
        if (not isinstance(page["id"], str) or not page["id"]
                or not isinstance(page["sourceId"], str) or not page["sourceId"]
                or type(page["pageNumber"]) is not int or page["pageNumber"] < 1):
            raise ValueError("Invalid source-page reference in prediction snapshot")
        if page["id"] in result:
            raise ValueError("Duplicate page ID in prediction snapshot")
        result[page["id"]] = (page["sourceId"], page["pageNumber"])
    if len(set(result.values())) != len(result):
        raise ValueError("Duplicate source-page reference in prediction snapshot")
    return result


def compare(prediction, truth, extraction_run=None, review_history=None):
    if prediction.get("status") != "review" or type(prediction.get("revision")) is not int or prediction["revision"] != 1:
        raise ValueError("Evaluation requires the initial review snapshot at revision 1")
    if not nonblank(prediction.get("id")) or prediction["id"] != truth["packetId"]:
        raise ValueError("Ground truth does not belong to this packet")
    pages = page_map(prediction)
    predicted_documents = [
        (doc["type"], tuple(pages[page_id] for page_id in doc["pageIds"]))
        for doc in prediction["documents"]
    ]
    actual_documents = [
        (doc["type"], tuple((p["sourceId"], p["pageNumber"]) for p in doc["pages"]))
        for doc in truth["documents"]
    ]
    for label, documents in [("prediction", predicted_documents), ("ground truth", actual_documents)]:
        if not documents or any(not members for _, members in documents):
            raise ValueError(f"Empty documents in {label}")
        if any(not isinstance(kind, str) or not kind.strip() for kind, _ in documents):
            raise ValueError(f"Missing document type in {label}")
        if any(not isinstance(source, str) or not source or type(number) is not int or number < 1
               for _, members in documents for source, number in members):
            raise ValueError(f"Invalid source-page reference in {label}")
        memberships = Counter(page for _, members in documents for page in members)
        if set(memberships) != set(pages.values()) or any(n != 1 for n in memberships.values()):
            raise ValueError(f"Each original page must occur exactly once in {label}")

    predicted_types = {page: kind for kind, members in predicted_documents for page in members}
    actual_types = {page: kind for kind, members in actual_documents for page in members}
    confusion = Counter((actual_types[page], predicted_types[page]) for page in pages.values())
    correct_pages = sum(n for (actual, predicted), n in confusion.items() if actual == predicted)
    # Exact membership AND ordering, not a set comparison. Interleaved documents are supported.
    actual_sequences = Counter(members for _, members in actual_documents)
    predicted_sequences = Counter(members for _, members in predicted_documents)
    reconstructed = sum((actual_sequences & predicted_sequences).values())
    fully_correct = sum((Counter(actual_documents) & Counter(predicted_documents)).values())
    predicted_starts = {members[0] for _, members in predicted_documents}
    actual_starts = {members[0] for _, members in actual_documents}
    by_type = []
    for kind in sorted(set(actual_types.values()) | set(predicted_types.values())):
        tp = confusion[(kind, kind)]
        predicted_count = sum(n for (_, predicted), n in confusion.items() if predicted == kind)
        actual_count = sum(n for (actual, _), n in confusion.items() if actual == kind)
        by_type.append({
            "type": kind,
            "actualPages": actual_count,
            "predictedPages": predicted_count,
            "precision": tp / predicted_count if predicted_count else None,
            "recall": tp / actual_count if actual_count else None,
        })
    workflow = workflow_provenance(prediction, truth)
    policy = frozen_policy(prediction) if extraction_run is not None or review_history is not None else None
    return {
        "snapshotProvenance": "initial-review",
        "workflow": workflow,
        "testRun": prediction.get("testRun", False),
        "pages": len(pages),
        "correctlyTypedPages": correct_pages,
        "pageTypeAccuracy": correct_pages / len(pages),
        "expectedDocuments": len(actual_documents),
        "proposedDocuments": len(predicted_documents),
        "exactlyReconstructedDocuments": reconstructed,
        "fullyCorrectDocuments": fully_correct,
        "extraDocumentStarts": len(predicted_starts - actual_starts),
        "missedDocumentStarts": len(actual_starts - predicted_starts),
        "byType": by_type,
        "confusion": [
            {"actual": a, "predicted": p, "pages": n}
            for (a, p), n in sorted(confusion.items())
        ],
        "grouping": compare_groups(prediction, truth, pages),
        "extraction": compare_extraction(
            prediction, truth, policy, extraction_run, predicted_documents, actual_documents
        ) if extraction_run is not None else None,
        "reviewWork": count_review_events(
            prediction, policy, review_history, extraction_run
        ) if review_history is not None else None,
    }


def workflow_provenance(prediction, truth):
    """Carry configuration identity, never prompts, document text or provider secrets."""
    if type(prediction.get("testRun", False)) is not bool:
        raise ValueError("testRun must be a boolean")
    workflow = prediction.get("workflow")
    if workflow is None:
        if truth.get("workflow") is not None:
            raise ValueError("Ground truth expects workflow provenance missing from the snapshot")
        return None  # Older frozen snapshots remain evaluable without invented provenance.
    if not isinstance(workflow, dict):
        raise ValueError("Invalid workflow provenance")
    for key in ("id", "releaseId"):
        if not isinstance(workflow.get(key), str) or not workflow[key]:
            raise ValueError("Missing workflow identity")
    for key in ("version", "releaseVersion"):
        if type(workflow.get(key)) is not int or workflow[key] < 1:
            raise ValueError("Invalid workflow version")
    if not isinstance(workflow.get("hash"), str) or not re.fullmatch(r"[0-9a-fA-F]{64}", workflow["hash"]):
        raise ValueError("Invalid workflow snapshot hash")
    identity = {key: workflow[key] for key in ("id", "version", "releaseId", "releaseVersion", "hash")}
    expected = truth.get("workflow")
    if expected is not None and expected != identity:
        raise ValueError("Ground truth expects another workflow snapshot")
    return identity


def compare_groups(prediction, truth, pages):
    """Optional exact references and pairwise grouping, never business-system validation."""
    labelled = ["businessReference" in doc for doc in truth["documents"]]
    if not any(labelled):
        return None
    if not all(labelled):
        raise ValueError("Grouping truth must explicitly label every document, including unassigned ones")

    def reference(doc):
        value = doc.get("businessReference")
        if value is not None and not isinstance(value, str):
            raise ValueError("Business references must be strings or null")
        return value if value and value.strip() else None

    actual = { (p["sourceId"], p["pageNumber"]): reference(doc)
               for doc in truth["documents"] for p in doc["pages"] }
    proposed = { pages[page_id]: reference(doc)
                 for doc in prediction["documents"] for page_id in doc["pageIds"] }
    choose_two = lambda n: n * (n - 1) // 2
    expected_pairs = sum(choose_two(n) for n in Counter(r for r in actual.values() if r is not None).values())
    proposed_pairs = sum(choose_two(n) for n in Counter(r for r in proposed.values() if r is not None).values())
    joint = Counter((actual[p], proposed[p]) for p in pages.values()
                    if actual[p] is not None and proposed[p] is not None)
    correct_pairs = sum(choose_two(n) for n in joint.values())
    return {
        "referencePageAccuracy": sum(actual[p] == proposed[p] for p in pages.values()) / len(pages),
        "expectedAssignedPages": sum(r is not None for r in actual.values()),
        "proposedAssignedPages": sum(r is not None for r in proposed.values()),
        "expectedLinkedPagePairs": expected_pairs,
        "proposedLinkedPagePairs": proposed_pairs,
        "correctLinkedPagePairs": correct_pairs,
        "pairPrecision": correct_pairs / proposed_pairs if proposed_pairs else None,
        "pairRecall": correct_pairs / expected_pairs if expected_pairs else None,
    }


KINDS = ("text", "number", "date", "boolean")
STATUSES = ("extracted", "missing", "ambiguous", "invalid")
OUTCOMES = ("correct", "wrong", "missing", "unexpected", "unresolved")


class InvalidExtraction(ValueError):
    """Static error messages only: inputs may contain private field values or OCR."""


def require(condition, message):
    if not condition:
        raise InvalidExtraction(message)


def nonblank(value):
    return isinstance(value, str) and bool(value.strip())


def digest(value):
    return isinstance(value, str) and re.fullmatch(r"[0-9a-f]{64}", value) is not None


def index_by(items, key):
    require(isinstance(items, list), "Expected a JSON array in the evaluation capture.")
    output = {}
    for item in items:
        require(isinstance(item, dict) and nonblank(item.get(key)), "Missing identity in the evaluation capture.")
        require(item[key] not in output, "Duplicate identity in the evaluation capture.")
        output[item[key]] = item
    return output


def same_json(left, right):
    # Python would equate e.g. true and 1. Compare JSON types and content
    # without trying to reproduce System.Text.Json's SHA-256 serialization.
    return json.dumps(left, sort_keys=True) == json.dumps(right, sort_keys=True)


def frozen_policy(packet):
    require(digest(packet.get("workflowSha256")), "Missing server-produced effective-workflow digest.")
    workflow = packet.get("workflow")
    capabilities = workflow.get("capabilities") if isinstance(workflow, dict) else None
    policy = capabilities.get("extraction") if isinstance(capabilities, dict) else None
    require(isinstance(policy, dict) and digest(policy.get("sha256")), "Missing frozen extraction policy.")
    definition = policy.get("definition")
    require(isinstance(definition, dict) and nonblank(policy.get("definitionId"))
            and policy["definitionId"] == definition.get("id")
            and type(policy.get("version")) is int and policy["version"] > 0
            and type(definition.get("version")) is int and policy["version"] == definition["version"],
            "Invalid frozen extraction definition identity.")
    require("documentType" in definition and (definition["documentType"] is None or nonblank(definition["documentType"])),
            "Invalid frozen extraction document scope.")
    return policy


class SourceSpans:
    """Resolve .NET UTF-16 offsets against the exact saved text; encode each used page once."""

    def __init__(self, packet):
        self.pages = {page["id"]: page for page in packet["pages"]}
        self.encoded = {}

    def check(self, ref, page_ids):
        require(isinstance(ref, dict) and isinstance(ref.get("pageId"), str)
                and ref["pageId"] in page_ids and ref["pageId"] in self.pages,
                "Evidence refers to a page outside the document.")
        key = ref["pageId"]
        if key not in self.encoded:
            text = self.pages[key].get("text")
            require(isinstance(text, str), "Evidence requires the saved page text.")
            self.encoded[key] = (text.encode("utf-16-le"), hashlib.sha256(text.encode("utf-8")).hexdigest())
        raw, sha = self.encoded[key]
        start, length = ref.get("offset"), ref.get("length")
        require(type(start) is int and type(length) is int and 0 <= start and 0 <= length
                and (start + length) * 2 <= len(raw) and ref.get("textSha256") == sha
                and isinstance(ref.get("text"), str)
                and ref["text"].encode("utf-16-le") == raw[start * 2:(start + length) * 2],
                "Evidence span or digest disagrees with the saved page text.")


def normalized_number(text):
    # Invariant NumberStyles.Number: decimal point, group separators and a leading
    # or trailing sign. Decimal stores a 96-bit coefficient and up to 28 decimals.
    if text.endswith(("+", "-")) and not text.startswith(("+", "-")):
        text = text[-1] + text[:-1].rstrip()
    if not re.fullmatch(r"[+-]?(?:[0-9][0-9,]*(?:\.[0-9]*)?|\.[0-9]+)", text):
        return None
    number = Decimal(text.replace(",", ""))
    with localcontext() as ctx:
        ctx.prec = max(30, len(text) + 1)
        for scale in range(min(-number.as_tuple().exponent, 28), -1, -1):
            rounded = number.quantize(Decimal(1).scaleb(-scale))
            if abs(rounded.scaleb(scale)) <= 2**96 - 1:
                return rounded if rounded else abs(rounded)
    return None


def matches_value(raw, kind, value):
    """Match a source/request value against the producer's normalized scalar string."""
    if raw is None or value is None:
        return raw is None and value is None
    if not isinstance(raw, str) or not isinstance(value, str):
        return False
    text = raw.strip()
    if kind == "text":
        return text == value
    if kind == "boolean":
        return {"true": "true", "yes": "true", "false": "false", "no": "false"}.get(text.lower()) == value
    if kind == "number":
        number = normalized_number(text)
        return number is not None and format(number, "f") == value
    if kind == "date":
        if re.fullmatch(r"[0-9]{2}/[0-9]{2}/[0-9]{4}", text):
            month, day, year = text.split("/")
            text = f"{year}-{month}-{day}"
        if re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}", text):
            try:
                return date.fromisoformat(text).isoformat() == value
            except ValueError:
                pass
    return False


def check_value(value, page_ids, spans, kind=None):
    status = value.get("status")
    require(status != "corrected", "Reviewed extraction values cannot be scored.")
    require(status in STATUSES, "Unknown extraction status.")
    require("value" in value and (isinstance(value["value"], str) if status == "extracted" else value["value"] is None),
            "Extraction status and value disagree, or the value member is missing.")
    evidence = value.get("evidence")
    require(isinstance(evidence, list) and (status != "extracted" or evidence)
            and (status != "missing" or not evidence), "Extraction status and evidence disagree.")
    for ref in evidence:
        spans.check(ref, page_ids)
        if kind is not None and status == "extracted":
            require(matches_value(ref["text"], kind, value["value"]),
                    "Extracted scalar does not match its source evidence.")


def run_fields(run, policy, documents, kinds, spans):
    definition = policy["definition"]
    tables = index_by(definition.get("tables"), "name")
    fields_by_doc = {}
    for doc_id, result in index_by(run.get("results"), "documentId").items():
        require(doc_id in documents, "Extraction result references an unknown or out-of-scope document.")
        require(result.get("definitionSha256") == policy["sha256"], "Extraction result has another definition digest.")
        fields = index_by(result.get("fields"), "name")
        require(fields.keys() == kinds.keys(), "Extraction result must contain each configured scalar field exactly once.")
        page_ids = set(documents[doc_id]["pageIds"])
        for name, field in fields.items():
            check_value(field, page_ids, spans, kinds[name])
        # Tables aren't scored. Still reject reviewed/malformed values anywhere
        # in a run, including on documents that won't match the truth.
        actual_tables = index_by(result.get("tables"), "name")
        require(actual_tables.keys() == tables.keys(), "Extraction tables disagree with the frozen definition.")
        for name, table in actual_tables.items():
            require(isinstance(table.get("rows"), list), "Malformed extraction table rows.")
            for number, row in enumerate(table["rows"], 1):
                require(isinstance(row, dict) and type(row.get("row")) is int and row["row"] == number,
                        "Malformed extraction row.")
                cells = index_by(row.get("cells"), "name")
                require(list(cells) == tables[name]["columns"], "Extraction columns disagree with the definition.")
                for cell in cells.values():
                    check_value(cell, page_ids, spans)
                    require(cell["status"] == "extracted", "Unexpected table cell status in a pre-review run.")
        fields_by_doc[doc_id] = fields
    return fields_by_doc


def truth_fields(doc, kinds, scope):
    labels = doc.get("fields", {})
    require(isinstance(labels, dict), "Field labels must be an object keyed by field name.")
    require(not labels or scope is None or doc["type"] == scope, "Field labels are outside the definition's document scope.")
    for name, label in labels.items():
        require(name in kinds, "Unknown field name in ground truth for this definition.")
        require(isinstance(label, dict) and set(label) == {"kind", "value"} and label["kind"] in KINDS
                and (label["value"] is None or nonblank(label["value"])),
                "Field labels need a supported kind and an explicit string value or null.")
    return labels


def value_outcome(expected, prediction):
    status, value = prediction["status"], prediction["value"]
    if status == "missing":
        return "correct" if expected is None else "missing"
    if status in ("ambiguous", "invalid") or not nonblank(value):
        return "unresolved"
    if expected is None:
        return "unexpected"
    return "correct" if value == expected else "wrong"


def field_summary(counts):
    evaluated = sum(counts[key] for key in OUTCOMES)
    return {
        **{key: counts[key] for key in (*OUTCOMES, "expectedValue", "expectedNull", "unlabeled", "kindMismatch", "unchecked")},
        "evaluatedLabels": evaluated,
        "exactAccuracy": counts["correct"] / evaluated if evaluated else None,
    }


def compare_extraction(packet, truth, policy, run, proposed, actual):
    require(isinstance(run, dict) and nonblank(run.get("id")), "Expected one raw pre-review extraction run.")
    require(run.get("packetId") == packet["id"] and type(run.get("packetRevision")) is int
            and run["packetRevision"] == packet["revision"], "Extraction run belongs to another packet or revision.")
    require(run.get("workflowSha256") == packet["workflowSha256"], "Extraction run has another effective-workflow digest.")
    definition = policy["definition"]
    require(same_json(run.get("definition"), definition), "Run definition differs from the frozen extraction policy.")
    scope = definition["documentType"]
    fields = index_by(definition.get("fields"), "name")
    kinds = {name: field.get("kind") for name, field in fields.items()}
    require(all(kind in KINDS for kind in kinds.values()), "Invalid field kind in the frozen definition.")
    docs = index_by(packet["documents"], "id")
    scoped = {key: doc for key, doc in docs.items() if scope is None or doc["type"] == scope}
    by_doc = run_fields(run, policy, scoped, kinds, SourceSpans(packet))
    predicted = {seq: doc for (_, seq), doc in zip(proposed, packet["documents"])}
    labels_by_seq = {seq: truth_fields(doc, kinds, scope) for (_, seq), doc in zip(actual, truth["documents"])}
    status_counts = {name: Counter() for name in kinds}
    for results in by_doc.values():
        for name, result in results.items():
            status_counts[name][result["status"]] += 1

    counts = {name: Counter() for name in kinds}
    matched = unmatched_truth = mistyped = error_docs = 0
    for kind, seq in actual:
        doc = predicted.get(seq)
        if doc is not None and doc["type"] != kind and (scope is None or scope in (doc["type"], kind)):
            mistyped += 1
            continue
        if scope is not None and kind != scope:
            continue
        if doc is None:
            unmatched_truth += 1
            continue
        matched += 1
        has_value_error = False
        labels, results = labels_by_seq[seq], by_doc.get(doc["id"])
        for name, tally in counts.items():
            if name not in labels:
                tally["unlabeled"] += 1
                continue
            label = labels[name]
            tally["expectedNull" if label["value"] is None else "expectedValue"] += 1
            if label["kind"] != kinds[name]:
                tally["kindMismatch"] += 1
            elif results is None:
                tally["unchecked"] += 1  # A missing run result isn't a field with status "missing".
            else:
                outcome = value_outcome(label["value"], results[name])
                tally[outcome] += 1
                has_value_error |= outcome in ("wrong", "missing", "unexpected")
        error_docs += has_value_error

    total = sum(counts.values(), Counter())
    statuses = sum(status_counts.values(), Counter())
    has_resolved_comparison = any(total[key] for key in ("correct", "wrong", "missing", "unexpected"))
    unmatched_proposals = sum(seq not in labels_by_seq for seq, doc in predicted.items() if doc["id"] in scoped)
    return {
        "workflowSha256": run["workflowSha256"],
        "definition": {"id": definition["id"], "version": definition["version"], "sha256": policy["sha256"]},
        "inScopeExpectedDocuments": sum(scope is None or kind == scope for kind, _ in actual),
        "inScopeProposedDocuments": len(scoped),
        "proposedDocumentsWithoutResult": len(scoped) - len(by_doc),
        "unmatchedExpectedDocuments": unmatched_truth,
        "unmatchedProposedDocuments": unmatched_proposals,
        "matchedPagesButWrongTypeDocuments": mistyped,
        "matchedDocuments": matched,
        "documentsWithMeasuredValueError": error_docs,
        "packetHasMeasuredValueError": bool(error_docs) if has_resolved_comparison else None,
        "runStatusCounts": {s: statuses[s] for s in STATUSES},
        "totals": field_summary(total),
        "byField": [
            {"name": name, "kind": kinds[name], "runStatusCounts": {s: status_counts[name][s] for s in STATUSES},
             **field_summary(counts[name])} for name in kinds
        ],
    }


CARRY_REVISION = "unchanged document extraction carried to reviewed revision"
CARRY_REUSE = "unchanged document extraction reused in configured run"


def has_edit(result):
    return any(field["status"] == "corrected" for field in result["fields"])


def check_carry(event, previous, result):
    # Older cross-revision carry rows lack documentIds. All result documents
    # in such a row were copied unchanged. A configured rerun may add fresh results.
    reused = event.get("documentIds", list(result))
    require(isinstance(reused, list) and reused and all(nonblank(key) for key in reused)
            and len(set(reused)) == len(reused), "Invalid carried document identities.")
    for key in reused:
        require(key in previous and key in result and same_json(previous[key], result[key]),
                "Carried document differs from its previous extraction.")
    new_docs = result.keys() - set(reused)
    require(not new_docs or (event["action"] == CARRY_REUSE and not any(has_edit(result[key]) for key in new_docs)),
            "Carry event cannot account for the resulting document fields.")


def check_edit(event, request, previous, result, kind, spans):
    doc_id, name = request["documentId"], request["field"]
    require(doc_id in previous and doc_id in result, "Correction document missing from the linked runs.")
    fields = index_by(previous[doc_id]["fields"], "name")
    after_fields = index_by(result[doc_id]["fields"], "name")
    require(name in fields and name in after_fields, "Correction field missing from the linked runs.")
    before, after = fields[name], after_fields[name]
    require(after.get("status") == "corrected" and "value" in after and matches_value(request["value"], kind, after["value"]),
            "Correction result disagrees with the submitted value.")
    changed_doc = dict(previous[doc_id], fields=[after if f["name"] == name else f for f in fields.values()])
    require(same_json({**previous, doc_id: changed_doc}, result), "Correction changed additional fields or documents.")

    category, evidence = request.get("category"), request["evidence"]
    require(category in (None, "wrong-selection", "transcription", "omit"), "Unknown correction category.")
    if category in ("transcription", "omit"):
        require((nonblank(after["value"]) if category == "transcription" else after["value"] is None)
                and (not evidence or same_json(evidence, before["evidence"])), "Invalid transcription or omission.")
        evidence = before["evidence"]
    require(same_json(evidence, after.get("evidence")), "Correction evidence differs from the linked result.")
    for ref in evidence:
        # A later review may have moved pages into a different document.
        spans.check(ref, spans.pages)
    if category == "wrong-selection":
        require(len(evidence) == 1 and evidence[0]["length"] > 0 and not same_json(evidence, before["evidence"])
                and nonblank(after["value"]), "Wrong-selection correction requires a changed nonempty span.")
        selected = evidence[0]["text"]
        # .NET permits differing decimal scales for an otherwise identical selection.
        equivalent = matches_value(selected, kind, after["value"])
        if not equivalent and kind == "number":
            equivalent = normalized_number(selected.strip()) == Decimal(after["value"])
        require(equivalent, "Selected evidence disagrees with the corrected value.")
    # Newer rows also store these effective snapshots. None are required on legacy rows.
    for key, recorded in (("before", before), ("after", after), ("normalizedValue", after["value"]), ("fieldKind", kind)):
        require(key not in event or same_json(event[key], recorded), "Correction details disagree with the linked runs.")


def count_review_events(packet, policy, history, initial):
    """Count persisted requests, never use edited values as prediction or truth."""
    require(isinstance(history, dict), "Expected a full extraction history capture.")
    runs = index_by(history.get("runs"), "id")
    relevant = set()
    for run_id, run in runs.items():
        require(run.get("packetId") == packet["id"] and type(run.get("packetRevision")) is int
                and run["packetRevision"] >= 1 and digest(run.get("workflowSha256"))
                and isinstance(run.get("definition"), dict), "Invalid packet, revision or binding in extraction history.")
        if run["workflowSha256"] == packet["workflowSha256"] and same_json(run["definition"], policy["definition"]):
            relevant.add(run_id)
    require(any(runs[key]["packetRevision"] == packet["revision"] for key in relevant),
            "History does not include an initial run for this packet and frozen policy.")
    if initial is not None:
        require(same_json(runs.get(initial["id"]), initial), "History does not contain the supplied initial run.")

    edits = Counter()
    documents = set()
    names = index_by(policy["definition"].get("fields"), "name")
    results = {key: index_by(runs[key].get("results"), "documentId") for key in relevant}
    for by_doc in results.values():
        for row in by_doc.values():
            require(row.get("definitionSha256") == policy["sha256"] and index_by(row.get("fields"), "name").keys() == names.keys(),
                    "History result differs from the frozen definition.")
    current = history.get("currentConfiguredRunId")
    require(current is None or current in relevant, "Configured run is missing from the supplied history.")
    parents = {}
    spans = SourceSpans(packet)
    # A correction produces a new resultId. Subsequent reviews and retries can
    # preserve status='corrected'; counting that status would count one edit repeatedly.
    for result_id, event in index_by(history.get("corrections"), "resultId").items():
        require(event.get("packetId") == packet["id"] and nonblank(event.get("previousRunId"))
                and event["previousRunId"] in runs and result_id in runs,
                "Missing or cross-packet run link in review history.")
        prev_id = event["previousRunId"]
        before, after = runs[prev_id], runs[result_id]
        require(prev_id != result_id and before["workflowSha256"] == after["workflowSha256"]
                and same_json(before["definition"], after["definition"]),
                "Review history links inconsistent runs, workflows or definitions.")
        revision_change = after["packetRevision"] - before["packetRevision"]
        if result_id in relevant:
            parents[result_id] = prev_id
        if "correction" not in event:
            require({CARRY_REVISION: 1, CARRY_REUSE: 0}.get(event.get("action")) == revision_change,
                    "Unrecognized carry event or inconsistent revision in extraction history.")
            if result_id in relevant:
                check_carry(event, results[prev_id], results[result_id])
            continue
        request = event["correction"]
        require(revision_change == 1 and "action" not in event and isinstance(request, dict)
                and request.get("runId") == prev_id
                and type(request.get("revision")) is int and request["revision"] == before["packetRevision"]
                and nonblank(request.get("documentId")) and nonblank(request.get("field"))
                and "value" in request and (request["value"] is None or isinstance(request["value"], str))
                and nonblank(request.get("reason")) and isinstance(request.get("evidence"), list),
                "Correction request does not match the previous run and revision.")
        if result_id in relevant:
            require(request["field"] in names, "Correction references an unconfigured field.")
            check_edit(event, request, results[prev_id], results[result_id], names[request["field"]]["kind"], spans)
            edits[request["field"]] += 1
            documents.add(request["documentId"])
    # Fresh extraction after regrouping is a legitimate new root. A corrected
    # root is not: its provenance is incomplete (also possible in old reruns).
    roots = relevant - parents.keys()
    verified = set(roots)
    for key in parents:
        path = set()
        while key not in verified:
            require(key not in path, "Cycle in extraction history.")
            path.add(key)
            key = parents[key]
        verified.update(path)
    if any(has_edit(row) for key in roots for row in results[key].values()):
        return None
    return {
        "explicitFieldCorrections": sum(edits.values()),
        "documentsWithFieldCorrections": len(documents),
        "packetHasFieldCorrections": bool(edits),
        "byField": [{"name": name, "explicitFieldCorrections": edits[name]} for name in names],
    }


def read_json(path):
    def unique_keys(pairs):
        result = dict(pairs)
        require(len(result) == len(pairs), "Duplicate JSON object key.")
        return result

    data = json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=unique_keys)
    require(isinstance(data, dict), "Expected a JSON object for each input.")
    return data


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("prediction", type=Path, help="Frozen initial GET /api/packets/{id} JSON")
    parser.add_argument("truth", type=Path, help="Independent labels; see docs/evaluation.md")
    parser.add_argument("--extraction-run", type=Path, help="Optional raw initial ExtractionRun JSON (one run, before review)")
    parser.add_argument("--review-history", type=Path, help="Optional full GET /api/extraction/{id} JSON after review")
    args = parser.parse_args()
    try:
        report = compare(
            read_json(args.prediction),
            read_json(args.truth),
            read_json(args.extraction_run) if args.extraction_run is not None else None,
            read_json(args.review_history) if args.review_history is not None else None,
        )
    except InvalidExtraction as error:
        parser.exit(2, f"Invalid evaluation input. {error}\n")
    except (ValueError, KeyError, TypeError, AttributeError, OSError):
        parser.exit(2, "Invalid evaluation input. Require initial review/revision 1, matching packet identity, valid source pages and complete unique membership; grouping labels must cover every document.\n")
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
