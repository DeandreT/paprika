"""Version 1 portable paired-packet evidence. No service access."""

import hashlib
import json
from collections import Counter
from pathlib import Path

from evaluate import digest, index_by, nonblank, page_map, read_json, require, workflow_provenance


BASELINE = "packet-comparison-baseline/v1"
CAPTURE = "paprika-comparison-capture/v1"
REPORT = "packet-comparison-report/v1"
STAGES = ("prediction", "review")
HUMAN_ACTIONS = ("review saved", "approved", "approval invalidated; review saved")
SHIPMENT_FIELDS = ("candidates", "businessReference", "lookupStatus", "lookupReference", "recordIds")
LOOKUP_STATES = ("notRun", "candidate", "verified", "ambiguous", "notFound", "unavailable")


def sha(data):
    return hashlib.sha256(data).hexdigest()


def compact(value):
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def file_json(path):
    def unique(pairs):
        obj = dict(pairs)
        require(len(obj) == len(pairs), "Duplicate JSON object key.")
        return obj
    raw = local(path).read_bytes()
    value = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=unique)
    require(isinstance(value, dict), "Expected a JSON object.")
    return value, sha(raw)


def capture_digest(capture):
    payload = {k: v for k, v in capture.items() if k != "captureSha256"}
    return sha(json.dumps(payload, ensure_ascii=True, sort_keys=True, separators=(",", ":"),
                          allow_nan=False).encode("ascii"))


def raw_members(text):
    """Keep the producer's JSON value bytes, including .NET escaping and number formatting."""
    decoder = json.JSONDecoder()
    fields = {}
    pos = 1
    require(text.startswith("{"), "Expected compact server JSON object.")
    while text[pos:pos + 1] != "}":
        key, end = decoder.raw_decode(text, pos)
        require(isinstance(key, str) and key not in fields and text[end:end + 1] == ":",
                "Malformed compact server JSON.")
        start = end + 1
        _, end = decoder.raw_decode(text, start)
        fields[key] = text[start:end]
        pos = end
        if text[pos:pos + 1] == ",":
            pos += 1
    require(pos + 1 == len(text), "Unexpected data after server JSON object.")
    return fields


def raw_hash(fields):
    # Hash the same ordered anonymous object as System.Text.Json (keys here are ASCII identifiers).
    return sha(("{" + ",".join(f'"{key}":{value}' for key, value in fields.items()) + "}").encode("utf-8"))


def workflow_digests(packet_text, expected):
    raw = raw_members(packet_text)["workflow"]
    require(sha(raw.encode("utf-8")) == expected, "Full workflow differs from the server workflowSha256.")
    fields = raw_members(raw)
    claimed = json.loads(fields["hash"])
    fields["hash"] = '""'
    require(raw_hash(fields) == claimed, "Workflow content disagrees with its catalog hash.")


def positive(value):
    return type(value) is int and value >= 1


def local(path):
    # Do not turn a supplied baseline path into a network request (including Windows UNC).
    require(not str(path).replace("\\", "/").startswith("//") and "://" not in str(path),
            "Expected a local path.")
    resolved = Path(path).resolve()
    require(not resolved.as_posix().startswith("//"), "Expected a local path.")
    return resolved


def load_baseline(path):
    path = local(path)
    data, baseline_sha = file_json(path)
    require(data.get("schema") == BASELINE, "Unsupported normalized baseline schema.")
    files, attachments = [], []
    total_bytes = total_pages = 0
    require(isinstance(data.get("attachments"), list) and 1 <= len(data["attachments"]) <= 50,
            "Expected 1-50 ordered attachments.")
    for ordinal, item in enumerate(data["attachments"], 1):
        require(positive(item["ordinal"]) and item["ordinal"] == ordinal and positive(item["pageCount"]),
                "Attachment ordinals must be consecutive from 1 and page counts positive.")
        rel = Path(item["path"])
        require(not rel.anchor and ".." not in rel.parts, "Use paths relative to the baseline directory.")
        original = local(path.parent / rel)
        require(original.is_relative_to(path.parent) and original.is_file(), "Original attachment is missing.")
        name = rel.name
        require(original.suffix.lower() in (".pdf", ".png", ".jpeg", ".jpg") and
                all(ord(ch) >= 32 and ch not in '"\\' for ch in name), "Unsupported upload filename.")
        total_bytes += original.stat().st_size
        total_pages += item["pageCount"]
        require(total_bytes <= 25 * 1024 * 1024 and total_pages <= 250, "Packet exceeds intake limits.")
        raw = original.read_bytes()
        require(raw and sha(raw) == item["sha256"], f"Original SHA-256 mismatch at attachment {ordinal}.")
        files.append((name, raw))
        attachments.append(dict(ordinal=ordinal, name=name, sha256=item["sha256"], pageCount=item["pageCount"]))
    stages = {}
    for stage in STAGES:
        value = data.get(stage)
        if value is None:
            stages[stage] = None
            continue
        lineage = value.get("lineage", "originalPages")
        require(lineage in ("originalPages", "unavailable"), "Unsupported baseline page lineage.")
        stages[stage] = dict(lineage=lineage, documents=documents(value["documents"], attachments, lineage))
        if "status" in value:
            require(nonblank(value["status"]), "Invalid baseline stage status.")
            stages[stage]["status"] = value["status"]
    return attachments, files, stages, baseline_sha


def intake_key(attachments, workflow, version):
    require(nonblank(workflow) and positive(version), "Expected pinned workflow ID and positive version.")
    return "comparison-v1-" + sha(compact([workflow, version, attachments]))


def strings(value):
    return isinstance(value, list) and all(nonblank(s) for s in value) and len(set(value)) == len(value)


def normalized_shipment(value):
    require(isinstance(value, dict) and set(value) <= set(SHIPMENT_FIELDS), "Invalid shipment evidence.")
    value = dict(value)
    for key in ("candidates", "recordIds"):
        if key in value:
            require(strings(value[key]), f"Invalid shipment {key}.")
            value[key] = sorted(value[key])
    for key in ("businessReference", "lookupReference"):
        if key in value:
            require(value[key] is None or nonblank(value[key]), f"Invalid shipment {key}.")
    if "lookupStatus" in value:
        status = value["lookupStatus"]
        require(status in LOOKUP_STATES, "Unknown shipment lookup status.")
        if status in ("notRun", "notFound"):
            require(not value.get("recordIds"), "A lookup without a match cannot have record IDs.")
        if status in ("verified", "candidate") and "recordIds" in value:
            require(len(value["recordIds"]) == 1, "A selected or sole candidate record must be unique.")
    return value


def page_key(page):
    ordinal, number = page["sourceOrdinal"], page["pageNumber"]
    require(positive(ordinal) and positive(number), "Invalid attachment/page coordinate.")
    return ordinal, number


def documents(items, attachments, lineage="originalPages"):
    require(isinstance(items, list) and items, "A present stage needs at least one document.")
    docs = []
    seen = Counter()
    for i, item in enumerate(items, 1):
        kind = item.get("type")
        require(kind is None or nonblank(kind), "Invalid document type.")
        pages = item.get("pages")
        if lineage == "originalPages":
            require(isinstance(pages, list) and pages, "A document needs at least one original page.")
            coords = [page_key(p) for p in pages]
            seen.update(coords)
            pages = [dict(sourceOrdinal=o, pageNumber=n) for o, n in coords]
        else:
            require(pages is None, "Unscored baseline documents must omit unproven original page coordinates.")
        docs.append(dict(ordinal=i, type=kind, pages=pages, shipment=normalized_shipment(item.get("shipment", {}))))
    expected = {(s["ordinal"], n) for s in attachments for n in range(1, s["pageCount"] + 1)}
    require(lineage == "unavailable" or (set(seen) == expected and all(n == 1 for n in seen.values())),
            "A present stage must assign each original attachment/page exactly once.")
    return docs


def source_pages(packet, attachments):
    sources = index_by(packet["sources"], "id")
    for src in sources.values():
        origin = src.get("origin")
        require(origin is None or (isinstance(origin, dict) and origin.get("archiveMember") is None
                                   and origin.get("renderer") is None),
                "Portable capture v1 supports native file pages only.")
    require(len(sources) == len(attachments), "Wrong number of original sources.")
    coordinates = {}
    for (source_id, src), item in zip(sources.items(), attachments):
        require(src["name"] == item["name"] and src["sha256"] == item["sha256"] and
                positive(src["pageCount"]) and src["pageCount"] == item["pageCount"],
                f"Ordered source receipt disagrees at attachment {item['ordinal']}.")
        for number in range(1, src["pageCount"] + 1):
            coordinates[source_id, number] = dict(sourceOrdinal=item["ordinal"], pageNumber=number)
    ids = page_map(packet)
    require(set(ids.values()) == set(coordinates), "Packet page IDs disagree with ordered source receipt.")
    return {key: coordinates[value] for key, value in ids.items()}


def reference_hash(row, raw, stage):
    fields = raw_members(raw)
    lookup = {k: fields[k] for k in ("packetId", "revision", "documentId", "reference", "provenance")}
    lookup.update(hash=fields["datasetHash"], matches=fields["matches"],
                  candidateReferences=fields["candidateReferences"], documentHash=fields["documentHash"],
                  workflowHash=fields["workflowHash"])
    # LookupAsync hashes this identity before constructing the result. The optional
    # reviewedReference marker is stored separately, including when upgrading an older row.
    if raw_hash(lookup) == row["resultHash"]:
        return "lookup"
    if stage == "review" and row["status"] == "verified":
        carried = {k: fields[k] for k in ("packetId", "revision", "documentId")}
        carried.update(businessReference=fields["reference"], provenance=fields["provenance"],
                       datasetHash=fields["datasetHash"], matches=fields["matches"], workflowHash=fields["workflowHash"])
        if raw_hash(carried) == row["resultHash"]:
            return "carriedSelectionOnly"
        # Verify() keeps the original lookup hash but narrows multiple matches to the chosen record.
        if nonblank(row.get("verifiedBy")) and row["verifiedBy"] != "reference-policy:auto" and len(row["matches"]) == 1:
            if row["provenance"].startswith("http:"):
                require(sha(fields["matches"].encode("utf-8")) != row["datasetHash"],
                        "Verified row retains the full HTTP match set but disagrees with its resultHash.")
            return "originalMatchSetUnavailable"
    raise ValueError("Reference result content disagrees with its resultHash.")


def shipment_basis(packet, doc, evidence, policy, row, stage, changed_reference):
    """Determine the kind of the lookup; a matching string or record ID has no kind by itself."""
    allowed = policy.get("identifierKinds")
    required = "shipment" in packet["workflow"]["requiredIdentifierKinds"]
    choices = row.get("candidateReferences")
    reference = row["reference"]
    reviewed = row.get("reviewedReference", False)
    require(isinstance(reviewed, bool), "Invalid reviewed-reference marker.")
    if reviewed:
        require(stage == "review" and required and choices == [] and nonblank(reference)
                and reference == doc["businessReference"], "Inconsistent reviewed shipment reference evidence.")
        require(packet["revision"] > 2 or changed_reference,
                "The first saved review did not change this marked reference.")
    if "shipment" not in packet["workflow"]["identifierKinds"] or (allowed is not None and "shipment" not in allowed):
        return None
    if reviewed:
        # An intermediate edit away and back may be valid, but v1 does not export every
        # historical revision. Score the kind only if the portable snapshots support the edit.
        return "reviewerAssigned" if changed_reference else None

    # Use the evidence on these pages and the pinned whitelist, not identifiers elsewhere
    # in the packet. Both historical and current receipts can contain deduplicated values
    # without their kinds. In particular order:X + shipment:X does not identify either kind.
    eligible = {}
    for kind, value in evidence:
        if kind in packet["workflow"]["identifierKinds"] and len(value) <= 500 and (allowed is None or kind in allowed):
            eligible.setdefault(value, set()).add(kind)
    if not eligible:
        if choices == [] and not reference.strip() and (required or allowed == ["shipment"]):
            return "emptyShipmentLookup"
        return None
    if any(kinds != {"shipment"} for kinds in eligible.values()):
        return None
    if choices and set(choices) == eligible.keys():
        if len(eligible) == 1 and reference in eligible:
            return "documentCandidates"
        if row["status"] == "ambiguous" and not reference.strip() and row["provenance"] == "identifier-candidates":
            return "documentCandidates"
    # Older re-lookups of an already populated required field can omit the candidate list.
    # This establishes document-level support, not that a reviewer extracted or typed it.
    if required and not choices and len(eligible) == 1 and reference in eligible and reference == doc["businessReference"]:
        return "documentSupport"
    return None


def shipment(packet, doc, evidence, row, stage, hash_check, raw, changed_reference):
    value = dict(candidates=sorted(v for k, v in evidence if k == "shipment"),
                 businessReference=doc["businessReference"] or None)
    policy = (packet["workflow"].get("capabilities") or {}).get("reference")
    if row is None:
        if policy is None:
            value.update(lookupStatus="notRun", lookupReference=None, recordIds=[])
        return value, None
    require(policy and row["packetId"] == packet["id"] and positive(row["revision"]) and
            row["revision"] == packet["revision"] and row["workflowHash"] == packet["workflow"]["hash"]
            and digest(row["resultHash"]), "Reference result belongs to another packet, revision or workflow.")
    # Packet type IDs and server page IDs use plain ASCII identifier characters.
    identity = dict(type=doc["type"], pageIds=doc["pageIds"])
    require(row["documentHash"] == sha(compact(identity)), "Reference result belongs to another assembly.")
    status = row["status"]
    require(status in LOOKUP_STATES and status != "notRun", "Invalid Paprika reference status.")
    require(row.get("candidateReferences") is None or strings(row["candidateReferences"]),
            "Malformed reference candidate values.")
    count = len(row["matches"])
    require(all(nonblank(m["recordId"]) and isinstance(m["reference"], str) and
                m["reference"].casefold() == row["reference"].casefold() for m in row["matches"]),
            "Lookup match does not belong to its recorded reference.")
    if status in ("candidate", "verified"):
        require(count == 1, "Candidate or verified status must retain exactly one match.")
    if status == "notFound":
        require(count == 0, "A not-found lookup cannot contain matches.")
    if status == "ambiguous":
        require(count > 1 or (count == 0 and row["provenance"] == "identifier-candidates" and
                              len(row["candidateReferences"]) > 1), "Missing ambiguous lookup evidence.")
    skipped = (policy["mode"] == "http" and row["provenance"] == "unavailable" and status == "notFound" and
               not row["reference"].strip() and not row["candidateReferences"] and not row["matches"])
    if not skipped and (status in ("verified", "candidate", "notFound") or (status == "ambiguous" and row["matches"])):
        if policy["mode"] == "local":
            require(row["provenance"] == f"local:{policy['datasetId']}:{policy['datasetVersion']}" and
                    row["datasetHash"] == policy["datasetHash"], "Reference dataset provenance mismatch.")
        elif policy["mode"] == "http":
            require(digest(policy["connectorBindingHash"]) and
                    row["provenance"] == f"http:{policy['connectorId']}:{policy['connectorBindingHash']}",
                    "Reference connector provenance mismatch.")
            if hash_check == "lookup":
                require(sha(raw_members(raw)["matches"].encode("utf-8")) == row["datasetHash"],
                        "HTTP lookup match bytes disagree with the recorded match digest.")
        else:
            raise ValueError("Unsupported reference policy.")
    if row["reference"] != doc["businessReference"]:
        require(not doc["businessReference"].strip() and row.get("candidateReferences") == [row["reference"]],
                "Lookup reference does not belong to the saved document field or its sole suggestion.")
    if status == "verified":
        require(nonblank(row.get("verifiedBy")) and row["reference"] == doc["businessReference"],
                "Verified reference is missing its binding.")
        if stage == "prediction":
            require(row["verifiedBy"] == "reference-policy:auto" and policy.get("autoVerify") and
                    row.get("synthetic") is False, "Human verification cannot be pre-review evidence.")
    basis = shipment_basis(packet, doc, evidence, policy, row, stage, changed_reference)
    if basis and hash_check == "lookup":
        value.update(lookupStatus="notRun" if skipped else status, lookupReference=row["reference"] or None,
                     recordIds=sorted({m["recordId"] for m in row["matches"]}))
    return value, basis


def packet_stage(stage, envelope, attachments, workflow_sha, initial_docs=None):
    text = envelope["packetJson"]
    require(isinstance(text, str) and sha(text.encode("utf-8")) == envelope["sha256"],
            f"Saved {stage} packet SHA-256 mismatch.")
    workflow_digests(text, workflow_sha)
    packet = json.loads(text)
    revision = packet["revision"]
    if stage == "prediction":
        require(positive(revision) and revision == 1 and packet["status"] == "review",
                "Prediction must be the frozen initial review revision.")
        require(packet["processing"]["stage"] == "complete" and
                any(a["action"] == "processed; manual review required" and a["revision"] == 1 for a in packet["audit"]),
                "Missing completed pre-review processing receipt.")
    else:
        require(positive(revision) and revision > 1 and packet["status"] in ("review", "approved") and
                any(a["revision"] == revision and a["action"] in HUMAN_ACTIONS and nonblank(a.get("actor"))
                    and a["actor"] != "automation" for a in packet["audit"]),
                "Review requires an independently saved review/approval revision.")
    pages = source_pages(packet, attachments)
    refs = index_by([json.loads(raw) for raw in envelope["referenceJson"]], "documentId")
    raw_refs = dict(zip(refs, envelope["referenceJson"]))
    ref_checks = {key: reference_hash(row, raw_refs[key], stage) for key, row in refs.items()}
    document_ids = index_by(packet["documents"], "id")
    require(refs.keys() <= document_ids.keys(), "Reference result has no corresponding document.")
    by_page = {pid: set() for pid in pages}
    for candidate in packet["identifierCandidates"]:
        require(nonblank(candidate["value"]) and candidate["pageIds"] and
                all(pid in pages for pid in candidate["pageIds"]), "Identifier evidence has invalid page IDs.")
        require(nonblank(candidate["kind"]), "Identifier evidence has no kind.")
        for pid in candidate["pageIds"]:
            by_page[pid].add((candidate["kind"], candidate["value"]))
    output = []
    bases = {}
    for doc in document_ids.values():
        require(nonblank(doc["type"]) and isinstance(doc["businessReference"], str) and
                all(pid in pages for pid in doc["pageIds"]), "Invalid Paprika document or page IDs.")
        evidence = set().union(*(by_page[pid] for pid in doc["pageIds"]))
        doc_id = doc["id"]
        changed_reference = initial_docs is not None and (
            doc_id not in initial_docs or initial_docs[doc_id]["businessReference"] != doc["businessReference"])
        outcome, bases[doc_id] = shipment(packet, doc, evidence, refs.get(doc_id), stage,
                                          ref_checks.get(doc_id), raw_refs.get(doc_id), changed_reference)
        output.append(dict(type=doc["type"], pages=[pages[pid] for pid in doc["pageIds"]], shipment=outcome))
    checked = documents(output, attachments)
    for key, doc in zip(document_ids, checked):
        doc["id"] = key
        if key in refs:
            row = refs[key]
            doc["referenceEvidence"] = {"provenance": row["provenance"], "synthetic": row["synthetic"],
                                        "status": row["status"], "resultHash": row["resultHash"],
                                        "resultHashCheck": ref_checks[key], "shipmentBasis": bases[key],
                                        "recordedReference": row["reference"],
                                        "recordedRecordIds": [m["recordId"] for m in row["matches"]]}
    return packet, checked


def read_capture(capture, attachments):
    require(capture.get("schema") == CAPTURE, "Unsupported portable capture schema.")
    require(capture_digest(capture) == capture.get("captureSha256"), "Portable capture checksum mismatch.")
    intake = capture["intake"]
    require(intake["key"] == intake_key(attachments, intake["workflowId"], intake["workflowVersion"]),
            "Intake key does not match the ordered attachments and pinned workflow.")
    packet, before = packet_stage("prediction", capture["prediction"], attachments, intake["workflowSha256"])
    workflow = workflow_provenance(packet, {})
    require(workflow and workflow["id"] == intake["workflowId"] and workflow["version"] == intake["workflowVersion"]
            and nonblank(intake["packetId"]) and packet["id"] == intake["packetId"]
            and positive(packet["runNumber"]) and packet["runNumber"] == 1 and packet["parentPacketId"] is None
            and packet["testRun"] is False and packet["mode"] == packet["workflow"]["mode"] == "simulation",
            "Capture is not the selected original published Simulation run.")
    selection = packet["intakeSelection"]
    require(selection["workflowId"] == intake["workflowId"] and positive(selection["workflowVersion"]) and
            selection["workflowVersion"] == intake["workflowVersion"] and selection["testRun"] is False
            and selection["workflowRevision"] is None, "Stored intake selection differs from the pinned workflow.")
    after = revision = status = None
    if capture["review"] is not None:
        review, after = packet_stage("review", capture["review"], attachments, intake["workflowSha256"],
                                     index_by(packet["documents"], "id"))
        fields = ("id", "runNumber", "parentPacketId", "intakeSelection", "workflow", "mode", "testRun", "sources")
        require(all(packet[k] == review[k] for k in fields) and page_map(packet) == page_map(review),
                "Review does not belong to the frozen packet, workflow, run and source pages.")
        revision, status = review["revision"], review["status"]
    provenance = dict(packetId=packet["id"], runNumber=1, workflow=workflow, intakeKey=intake["key"],
                      workflowSha256=intake["workflowSha256"], captureSha256=capture["captureSha256"],
                      predictionSha256=capture["prediction"]["sha256"], reviewRevision=revision, reviewStatus=status)
    receipt = [{**item, "sourceId": source["id"]} for item, source in zip(attachments, packet["sources"])]
    return provenance, dict(prediction=before, review=after), receipt
