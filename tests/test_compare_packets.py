"""Primary-entry paired comparison regressions, with an opt-in real published Simulation."""

import contextlib
import copy
import hashlib
import http.client
import json
import os
import queue
import re
import sqlite3
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "scripts" / "compare_packets.py"
FIXTURE = ROOT / "tests" / "fixtures" / "comparison"
sys.path.insert(0, str(FIXTURE))
from generate import generate, render


def json_file(path):
    return json.loads(path.read_text(encoding="utf-8"))


def write(path, obj):
    if obj.get("schema") == "paprika-comparison-capture/v1":
        body = {k: v for k, v in obj.items() if k != "captureSha256"}
        obj["captureSha256"] = digest(json.dumps(body, sort_keys=True, separators=(",", ":")))
    path.write_text(json.dumps(obj, indent=2), encoding="utf-8")


def compact(obj):
    return json.dumps(obj, ensure_ascii=False, separators=(",", ":"))


def digest(text):
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def stage(packet, refs=()):
    raw = compact(packet)
    return dict(packetJson=raw, sha256=digest(raw), referenceJson=[compact(r) for r in refs])


def workflow_receipt(capture, packet):
    wf = packet["workflow"]
    wf["hash"] = digest(compact(dict(wf, hash="")))
    capture["intake"]["workflowSha256"] = digest(compact(wf))


def lookup_receipt(row):
    keys = ("packetId", "revision", "documentId", "reference", "provenance")
    identity = {k: row[k] for k in keys}
    identity.update(hash=row["datasetHash"], matches=row["matches"], candidateReferences=row["candidateReferences"],
                    documentHash=row["documentHash"], workflowHash=row["workflowHash"])
    row["resultHash"] = digest(compact(identity))
    return row


class PairedComparison(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.sample = self.root / "pair"
        generate(self.sample)
        self.baseline = self.sample / "baseline.json"
        self.capture = self.root / "capture.json"
        self.capture.write_bytes((FIXTURE / "capture.json").read_bytes())
        self.counter = 0

    def cli(self, *args, code=0):
        result = subprocess.run([sys.executable, "-B", CLI, *args], capture_output=True, text=True, timeout=100)
        self.assertEqual(result.returncode, code, result.stdout + result.stderr)
        return result

    def compare(self, command="replay", *args, code=1):
        self.counter += 1
        out = self.root / f"report-{self.counter}"
        inputs = [self.capture] if command == "replay" else []
        result = self.cli(command, self.baseline, *inputs, *args, "--out", out, code=code)
        if code == 2:
            self.assertFalse(out.exists())
            return result.stderr
        self.assertIn("Paired comparison:", (out / "comparison.txt").read_text(encoding="utf-8"))
        return json_file(out / "comparison.json")

    def test_duplicate_occurrences_and_independent_stages(self):
        report = self.compare()
        self.assertEqual(report, self.compare())
        sources = report["attachments"]
        self.assertEqual([s["name"] for s in sources], ["sample.pdf"] * 3)
        self.assertNotEqual(sources[0]["sha256"], sources[1]["sha256"])
        self.assertEqual(sources[1]["sha256"], sources[2]["sha256"])
        before, after = (report["stages"][s] for s in ("prediction", "review"))
        self.assertEqual([d["verdict"] for d in before["documents"]], ["agreement", "difference", "agreement"])
        self.assertEqual(after["missingStages"], ["paprika"])
        self.assertEqual(after["pages"], [])
        self.assertEqual(report["baselineFileSha256"], hashlib.sha256(self.baseline.read_bytes()).hexdigest())
        self.assertEqual(report["captureFileSha256"], hashlib.sha256(self.capture.read_bytes()).hexdigest())

    def test_original_hash_and_packet_lineage_fail_closed(self):
        baseline = json_file(self.baseline)
        baseline["attachments"][0]["sha256"] = "0" * 64
        write(self.baseline, baseline)
        self.assertIn("SHA-256 mismatch", self.compare(code=2))
        generate(self.root / "clean")
        self.baseline = self.root / "clean" / "baseline.json"
        capture = json_file(self.capture)
        original = json.loads(capture["prediction"]["packetJson"])
        reversed_sources = copy.deepcopy(original)
        reversed_sources["sources"].reverse()
        capture["prediction"] = stage(reversed_sources)
        write(self.capture, capture)
        self.assertIn("Ordered source receipt", self.compare(code=2))
        capture["prediction"] = stage(original)
        capture["prediction"]["sha256"] = "0" * 64
        write(self.capture, capture)
        self.assertIn("packet SHA-256 mismatch", self.compare(code=2))
        capture["prediction"] = stage(original)
        capture["review"] = stage(dict(original, id="another", revision=2, audit=[
            dict(revision=2, actor="fixture", action="review saved")]))
        write(self.capture, capture)
        self.assertIn("Review does not belong", self.compare(code=2))

    def test_real_escaped_workflow_and_reference_evidence(self):
        capture = json_file(FIXTURE / "reference-capture.json")
        self.assertIn(r"\u00E9", capture["prediction"]["packetJson"])
        self.assertTrue(all("reviewedReference" not in json.loads(row) for row in capture["prediction"]["referenceJson"]))
        write(self.capture, capture)
        result = self.compare()
        docs = result["stages"]["prediction"]["paprikaDocuments"]
        self.assertEqual([d["referenceEvidence"]["resultHashCheck"] for d in docs], ["lookup"] * 3)
        self.assertEqual([d["shipment"]["lookupStatus"] for d in docs], ["candidate", "ambiguous", "ambiguous"])
        refs = capture["prediction"]["referenceJson"]
        refs[0] = refs[0].replace("sample-2", "sample-9").replace("sample-1", "sample-9")
        self.capture.write_text(json.dumps(capture), encoding="utf-8")
        self.assertIn("capture checksum", self.compare(code=2))
        write(self.capture, capture)
        self.assertIn("resultHash", self.compare(code=2))
        capture = json_file(FIXTURE / "reference-capture.json")
        capture["prediction"]["referenceJson"] = [json_file(FIXTURE / "reference-capture.json")["prediction"]["referenceJson"][0]] * 2
        write(self.capture, capture)
        self.assertIn("Duplicate identity", self.compare(code=2))
        capture = json_file(FIXTURE / "reference-capture.json")
        packet = json.loads(capture["prediction"]["packetJson"])
        packet["workflow"]["capabilities"]["reference"]["autoVerify"] = True
        capture["prediction"] = stage(packet)
        write(self.capture, capture)
        self.assertIn("workflowSha256", self.compare(code=2))
        capture["intake"]["workflowSha256"] = digest(compact(packet["workflow"]))
        write(self.capture, capture)
        self.assertIn("catalog hash", self.compare(code=2))

    def test_real_reviewed_lookup_narrowed_verify_and_carry(self):
        self.capture = FIXTURE / "manual-reference-capture.json"
        baseline = json_file(self.baseline)
        expected = 'Paper "+ café & sample" one'
        baseline["review"]["status"] = "review"
        baseline["review"]["documents"][0]["shipment"].update(businessReference=expected, lookupStatus="candidate",
                                                             lookupReference=expected, recordIds=["sample-0"])
        write(self.baseline, baseline)
        result = self.compare()
        self.assertEqual(result, self.compare())
        self.assertEqual(result["paprika"]["reviewRevision"], 3)
        review = result["stages"]["review"]
        self.assertEqual(review["statusComparison"], "agreement")
        docs = review["paprikaDocuments"]
        self.assertEqual([d["referenceEvidence"]["resultHashCheck"] for d in docs],
                         ["lookup", "originalMatchSetUnavailable", "carriedSelectionOnly"])
        self.assertEqual([d["referenceEvidence"]["shipmentBasis"] for d in docs], ["reviewerAssigned"] * 3)
        self.assertEqual(docs[0]["shipment"]["candidates"], ["SAMPLE-A"])
        self.assertEqual(docs[0]["shipment"]["lookupReference"], expected)
        self.assertEqual(review["documents"][0]["verdict"], "agreement")
        for index in (1, 2):
            doc = docs[index]
            self.assertEqual(doc["referenceEvidence"]["recordedRecordIds"], [f"sample-{index}"])
            self.assertEqual(doc["referenceEvidence"]["status"], "verified")
            self.assertEqual(review["documents"][index]["checks"]["lookupStatus"], "missingEvidence")
        capture = json_file(self.capture)
        rows = capture["review"]["referenceJson"]
        i = next(i for i, raw in enumerate(rows) if json.loads(raw)["status"] == "candidate")
        original = rows[i]
        self.assertIn(r"\u0022\u002B caf\u00E9 \u0026", original)
        row = json.loads(original)
        self.assertIs(row["reviewedReference"], True)
        self.assertEqual(row["candidateReferences"], [])
        self.capture = self.root / "changed.json"
        wrapped = digest(compact(dict(resultHash=row["resultHash"], reviewedReference=True)))
        for altered in (original.replace("sample-0", "wrong-00"), original.replace(row["resultHash"], wrapped)):
            with self.subTest(modified=altered[:35]):
                rows[i] = altered
                write(self.capture, capture)  # Outer checksum is valid; producer lookup evidence is not.
                self.assertIn("resultHash", self.compare(code=2))

    def test_coincident_order_and_shipment_values_do_not_establish_lookup_kind(self):
        capture = json_file(self.capture)
        packet = json.loads(capture["prediction"]["packetJson"])
        baseline = json_file(self.baseline)
        # Both labels really are on this original PDF page. The returned lookup contains
        # only their deduplicated value and cannot itself identify which kind produced it.
        first_pages = [p for p in packet["pages"] if p["sourceId"] == packet["sources"][0]["id"]]
        first_pages[0]["text"] += "\r\nPO: SAMPLE-A"
        raw = render([p["text"].replace("\r\n", "\n") for p in first_pages])
        (self.sample / baseline["attachments"][0]["path"]).write_bytes(raw)
        baseline["attachments"][0]["sha256"] = packet["sources"][0]["sha256"] = hashlib.sha256(raw).hexdigest()
        write(self.baseline, baseline)
        attachments = [dict(ordinal=a["ordinal"], name=Path(a["path"]).name, sha256=a["sha256"], pageCount=a["pageCount"])
                       for a in baseline["attachments"]]
        capture["intake"]["key"] = "comparison-v1-" + digest(compact([capture["intake"]["workflowId"], 1, attachments]))
        packet["identifierCandidates"].append(dict(kind="order", value="SAMPLE-A", pageIds=[first_pages[0]["id"]],
                                                   evidence="PO: SAMPLE-A"))
        doc = packet["documents"][0]
        doc["businessReference"] = "SAMPLE-A"
        packet["workflow"]["requiredIdentifierKinds"] = ["shipment"]
        for kinds, basis in ((["order"], None), (["order", "shipment"], None), (None, None),
                             (["shipment"], "documentCandidates")):
            with self.subTest(kinds=kinds):
                policy = dict(mode="local", datasetId="fixture", datasetVersion=1, datasetHash="1" * 64,
                              identifierKinds=kinds)
                packet["workflow"]["capabilities"] = dict(reference=policy)
                workflow_receipt(capture, packet)
                row = lookup_receipt(dict(packetId=packet["id"], revision=1, documentId=doc["id"], reference="SAMPLE-A",
                    matches=[dict(reference="SAMPLE-A", recordId="sample-record", label="sample")], synthetic=True,
                    status="candidate", provenance="local:fixture:1", datasetHash=policy["datasetHash"],
                    workflowHash=packet["workflow"]["hash"], candidateReferences=["SAMPLE-A"],
                    documentHash=digest(compact(dict(type=doc["type"], pageIds=doc["pageIds"])))))
                capture["prediction"] = stage(packet, [row])
                write(self.capture, capture)
                result = self.compare()["stages"]["prediction"]
                first = result["paprikaDocuments"][0]
                self.assertEqual(first["referenceEvidence"]["recordedRecordIds"], ["sample-record"])
                self.assertEqual(first["referenceEvidence"]["shipmentBasis"], basis)
                self.assertEqual(first["shipment"]["candidates"], ["SAMPLE-A"])
                if basis is None:
                    self.assertNotIn("lookupStatus", first["shipment"])
                    self.assertEqual(result["documents"][0]["checks"]["lookupStatus"], "missingEvidence")
                else:
                    self.assertEqual(first["shipment"]["lookupStatus"], "candidate")

    def test_missing_baseline_and_unavailable_lineage(self):
        baseline = json_file(self.baseline)
        baseline["review"] = None
        baseline["prediction"] = dict(lineage="unavailable", documents=[dict(type="invoice"), dict(type="pod")])
        write(self.baseline, baseline)
        report = self.compare(code=3)
        rows = report["stages"]["prediction"]
        self.assertEqual(rows["baselineLineage"], "unavailable")
        self.assertEqual(len(rows["baselineDocuments"]), 2)
        self.assertFalse(rows["pages"] or rows["documents"])
        self.assertEqual(report["stages"]["review"]["missingStages"], ["baseline", "paprika"])
        baseline["prediction"] = None
        write(self.baseline, baseline)
        self.assertEqual(self.compare(code=3)["stages"]["prediction"]["missingStages"], ["baseline"])

    def test_refuses_foreign_sandbox_and_invalid_page_membership(self):
        self.assertIn("runner-owned", self.compare("capture", "--sandbox", self.sample, code=2))
        baseline = json_file(self.baseline)
        baseline["prediction"]["documents"][1]["pages"] = baseline["prediction"]["documents"][2]["pages"]
        write(self.baseline, baseline)
        self.assertIn("exactly once", self.compare(code=2))

    def test_regroup_page_order_and_human_edits(self):
        baseline = json_file(self.baseline)
        capture = json_file(self.capture)
        packet = json.loads(capture["prediction"]["packetJson"])
        doc1, doc2, doc3 = packet["documents"]
        review = dict(packet, revision=2, status="review", audit=[dict(revision=2, actor="fixture", action="review saved")],
                      documents=[dict(doc1, type="receipt", pageIds=doc1["pageIds"][::-1]),
                                 dict(doc3, pageIds=doc3["pageIds"] + doc2["pageIds"])])
        capture["review"] = stage(review)
        write(self.capture, capture)
        first = baseline["prediction"]["documents"][0]
        baseline["prediction"]["documents"][:1] = [dict(first, pages=[p]) for p in first["pages"]]
        write(self.baseline, baseline)
        report = self.compare()
        before, after = (report["stages"][s] for s in ("prediction", "review"))
        self.assertEqual(before["documents"][0]["checks"]["membership"], "difference")
        self.assertEqual(after["documents"][0]["checks"]["pageOrder"], "difference")
        self.assertEqual(after["documents"][0]["checks"]["type"], "difference")
        self.assertEqual(after["documents"][1]["checks"]["membership"], "difference")
        self.assertNotIn("recordIds", after["documents"][1]["checks"])
        self.assertEqual(after["statusComparison"], "difference")

    def test_recorded_reference_states_are_document_and_revision_bound(self):
        capture = json_file(self.capture)
        packet = json.loads(capture["prediction"]["packetJson"])
        baseline = json_file(self.baseline)
        baseline["prediction"]["documents"][1]["type"] = "pod"
        policy = dict(mode="local", datasetId="fixture", datasetVersion=1, datasetHash="1" * 64,
                      identifierKinds=["shipment"])
        packet["workflow"]["capabilities"] = dict(reference=policy)
        workflow_receipt(capture, packet)
        rows = []
        for index, (doc, status) in enumerate(zip(packet["documents"], ["candidate", "ambiguous", "notFound"])):
            candidate = ("SAMPLE-A", "SAMPLE-B", "SAMPLE-B")[index]
            matches = [dict(recordId=f"record-{n}", reference=candidate, label="sample")
                       for n in range((1, 2, 0)[index])]
            rows.append(lookup_receipt(dict(packetId=packet["id"], revision=1, documentId=doc["id"], reference=candidate,
                             status=status, matches=matches, verifiedBy=None, synthetic=True,
                             provenance="local:fixture:1", datasetHash=policy["datasetHash"],
                             workflowHash=packet["workflow"]["hash"], candidateReferences=[candidate],
                             documentHash=digest(compact(dict(type=doc["type"], pageIds=doc["pageIds"]))))))
            shipment = baseline["prediction"]["documents"][index]["shipment"]
            shipment.update(lookupReference=candidate, lookupStatus=status, recordIds=[m["recordId"] for m in matches])
        packet["documents"][0]["businessReference"] = "SAMPLE-A"
        baseline["prediction"]["documents"][0]["shipment"]["businessReference"] = "SAMPLE-A"
        capture["prediction"] = stage(packet, rows)
        reviewed = dict(packet, revision=2, status="approved", audit=[dict(revision=2, action="approved", actor="fixture")])
        reviewed_rows = [lookup_receipt(dict(r, revision=2)) for r in rows]
        reviewed_rows[0] = lookup_receipt(dict(reviewed_rows[0], status="verified", verifiedBy="fixture"))
        capture["review"] = stage(reviewed, reviewed_rows)
        baseline["review"]["documents"] = copy.deepcopy(baseline["prediction"]["documents"])
        write(self.baseline, baseline)
        write(self.capture, capture)
        report = self.compare()
        self.assertEqual(report["stages"]["prediction"]["verdict"], "agreement")
        self.assertEqual(report["stages"]["review"]["documents"][0]["checks"]["lookupStatus"], "difference")
        baseline["review"]["documents"][0]["shipment"]["lookupStatus"] = "verified"
        write(self.baseline, baseline)
        self.assertEqual(self.compare(code=0)["verdict"], "agreement")
        baseline["review"]["documents"][0]["pages"][0]["annotation"] = "optional source note"
        write(self.baseline, baseline)
        self.assertEqual(self.compare(code=0)["verdict"], "agreement")
        del baseline["review"]["status"]
        write(self.baseline, baseline)
        self.assertEqual(self.compare(code=3)["stages"]["review"]["statusComparison"], "missingEvidence")
        # A selected row can retain a pre-selection result hash although other matches are no longer present.
        reviewed_rows[0]["resultHash"] = lookup_receipt(dict(reviewed_rows[0], matches=[
            *reviewed_rows[0]["matches"], dict(recordId="second", reference="SAMPLE-A", label="sample")]))["resultHash"]
        capture["review"] = stage(reviewed, reviewed_rows)
        write(self.capture, capture)
        checked = self.compare(code=3)["stages"]["review"]["paprikaDocuments"][0]
        self.assertEqual(checked["referenceEvidence"]["resultHashCheck"], "originalMatchSetUnavailable")
        self.assertEqual(checked["referenceEvidence"]["recordedRecordIds"], ["record-0"])
        self.assertNotIn("lookupStatus", checked["shipment"])
        reviewed_rows[0] = lookup_receipt(dict(reviewed_rows[0], revision=1))
        capture["review"] = stage(reviewed, reviewed_rows)
        write(self.capture, capture)
        self.assertIn("another packet, revision or workflow", self.compare(code=2))

    def test_http_no_lookup_is_not_connector_not_found(self):
        capture = json_file(self.capture)
        packet = json.loads(capture["prediction"]["packetJson"])
        doc = packet["documents"][0]
        binding = "b" * 64
        packet["workflow"]["capabilities"] = dict(reference=dict(
            mode="http", connectorId="sample", connectorBindingHash=binding, identifierKinds=["shipment"]))
        packet["identifierCandidates"] = []
        workflow_receipt(capture, packet)
        row = lookup_receipt(dict(packetId=packet["id"], revision=1, documentId=doc["id"], reference="",
                 provenance="unavailable", datasetHash="", matches=[], candidateReferences=[], status="notFound",
                 synthetic=False, documentHash=digest(compact(dict(type=doc["type"], pageIds=doc["pageIds"]))),
                 workflowHash=packet["workflow"]["hash"]))
        capture["prediction"] = stage(packet, [row])
        write(self.capture, capture)
        doc = self.compare()["stages"]["prediction"]["paprikaDocuments"][0]
        self.assertEqual((doc["shipment"]["lookupStatus"], doc["referenceEvidence"]["status"]), ("notRun", "notFound"))
        row["reference"] = "SAMPLE-A"
        capture["prediction"] = stage(packet, [lookup_receipt(row)])
        write(self.capture, capture)
        self.assertIn("connector provenance mismatch", self.compare(code=2))
        row.update(provenance=f"http:sample:{binding}", datasetHash=digest("[]"), candidateReferences=["SAMPLE-A"])
        packet["identifierCandidates"] = [
            dict(kind="shipment", value="SAMPLE-A", pageIds=packet["documents"][0]["pageIds"], evidence="Shipment: SAMPLE-A")]
        capture["prediction"] = stage(packet, [lookup_receipt(row)])
        write(self.capture, capture)
        self.assertEqual(self.compare()["stages"]["prediction"]["paprikaDocuments"][0]["shipment"]["lookupStatus"], "notFound")

    @unittest.skipUnless(os.environ.get("PAPRIKA_COMPARISON_APP"), "Set PAPRIKA_COMPARISON_APP to a published DLL")
    def test_local_intake_retry_review_capture_and_replay(self):
        sandbox = self.root / "sandbox"
        app = Path(os.environ["PAPRIKA_COMPARISON_APP"]).resolve()
        host_args = ("--app", app, "--sandbox", sandbox)
        local_args = (*host_args, "--workflow", "general-logistics", "--version", "1")
        self.cli("local", self.baseline, "--sandbox", sandbox, "--app", self.root / "not-a-package.dll",
                 "--workflow", "general-logistics", "--version", "1", "--out", self.root / "invalid", code=2)
        self.assertFalse(sandbox.exists())
        with patch.dict(os.environ, {"paprika__Mode": "live", "paprika__DataDirectory": str(self.root / "foreign"),
                                     "OPENAI_API_KEY": "ignored-test-value",
                                     "paprika__Storage__Provider": "invalid"}):
            first = self.compare("local", *local_args)
        self.assertFalse((self.root / "foreign").exists())
        retry = self.compare("local", *local_args)
        self.assertEqual(first, retry)
        self.capture = self.root / "report-1" / "capture.json"
        self.assertEqual(first, self.compare())

        # Independent test client models an operator saving an edit, never approving the packet.
        proc = subprocess.Popen([sys.executable, "-B", CLI, "review", *host_args], text=True, stdin=subprocess.PIPE,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        try:
            lines = queue.Queue()
            threading.Thread(target=lambda: lines.put(proc.stdout.readline()), daemon=True).start()
            line = lines.get(timeout=75)
            match = re.search(r"packet (\w+) at http://127\.0\.0\.1:(\d+)/", line)
            self.assertIsNotNone(match, line)
            pid, port = match.groups()
            with contextlib.closing(http.client.HTTPConnection("127.0.0.1", int(port), timeout=10)) as conn:
                conn.request("GET", "/")
                response = conn.getresponse()
                self.assertEqual(response.status, 200)
                self.assertIn(b"<html", response.read().lower())
                conn.request("GET", f"/api/packets/{pid}")
                response = conn.getresponse()
                self.assertEqual(response.status, 200)
                current = json.loads(response.read())
                current["documents"][0]["type"] = "receipt"
                conn.request("PUT", f"/api/packets/{pid}/review", compact(dict(
                    revision=current["revision"], documents=current["documents"], approve=False)),
                    {"X-paprika": "1", "Content-Type": "application/json"})
                self.assertEqual(conn.getresponse().status, 200)
        finally:
            proc.communicate("\n", timeout=20)
        self.assertEqual(proc.returncode, 0)
        after = self.compare("capture", "--sandbox", sandbox)
        self.assertEqual(after["paprika"]["packetId"], first["paprika"]["packetId"])
        self.assertEqual(after["stages"]["prediction"], first["stages"]["prediction"])
        self.assertEqual(after["paprika"]["reviewRevision"], 2)
        self.assertEqual(after["paprika"]["reviewStatus"], "review")
        self.assertEqual(after["stages"]["review"]["documents"][0]["checks"]["type"], "difference")
        self.capture = self.root / "report-4" / "capture.json"
        self.assertEqual(after, self.compare())
        with contextlib.closing(sqlite3.connect(sandbox / "data" / "jobs.sqlite")) as db:
            self.assertEqual(db.execute("SELECT COUNT(*) FROM packets").fetchone()[0], 1)
            db.execute("DELETE FROM artifacts WHERE name GLOB 'predicted-*'")
            db.commit()
        self.assertIn("immutable prediction artifact", self.compare("capture", "--sandbox", sandbox, code=2))


if __name__ == "__main__":
    unittest.main()
