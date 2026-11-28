import hashlib
import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from copy import deepcopy
from pathlib import Path

spec = importlib.util.spec_from_file_location("evaluate", Path(__file__).parents[1] / "scripts" / "evaluate.py")
evaluate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(evaluate)


class EvaluationTests(unittest.TestCase):
    def setUp(self):
        self.prediction = {
            "id": "packet-1",
            "status": "review",
            "revision": 1,
            "pages": [{"id": str(p), "sourceId": "a", "pageNumber": p} for p in range(1, 4)],
            "documents": [
                {"type": "bol", "pageIds": ["1", "2"]},
                {"type": "invoice", "pageIds": ["3"]},
            ],
        }
        self.truth = {
            "packetId": "packet-1",
            "documents": [
                {"type": "bol", "pages": [{"sourceId": "a", "pageNumber": 1}]},
                {"type": "bol", "pages": [{"sourceId": "a", "pageNumber": 2}]},
                {"type": "receipt", "pages": [{"sourceId": "a", "pageNumber": 3}]},
            ],
        }

    def test_same_type_false_merge_is_not_hidden_by_page_accuracy(self):
        report = evaluate.compare(self.prediction, self.truth)
        self.assertEqual(report["correctlyTypedPages"], 2)
        self.assertEqual(report["exactlyReconstructedDocuments"], 1)
        self.assertEqual(report["fullyCorrectDocuments"], 0)
        self.assertEqual(report["missedDocumentStarts"], 1)

    def test_missing_ground_truth_page_is_rejected(self):
        self.truth["documents"].pop()
        with self.assertRaises(ValueError):
            evaluate.compare(self.prediction, self.truth)

    def test_wrong_page_order_is_not_exact_reconstruction(self):
        self.truth["documents"] = [
            {"type": "bol", "pages": [{"sourceId": "a", "pageNumber": 2}, {"sourceId": "a", "pageNumber": 1}]},
            {"type": "invoice", "pages": [{"sourceId": "a", "pageNumber": 3}]},
        ]
        report = evaluate.compare(self.prediction, self.truth)
        self.assertEqual(report["correctlyTypedPages"], 3)
        self.assertEqual(report["exactlyReconstructedDocuments"], 1)

    def test_reviewed_or_unverifiable_snapshot_is_rejected(self):
        for status, revision in [("approved", 1), ("review", 2), ("processing", 1), ("review", True), (None, None)]:
            with self.subTest(status=status, revision=revision):
                self.prediction.update(status=status, revision=revision)
                with self.assertRaises(ValueError):
                    evaluate.compare(self.prediction, self.truth)

    def test_grouping_without_labels_is_not_claimed_as_measured(self):
        self.assertIsNone(evaluate.compare(self.prediction, self.truth)["grouping"])
        self.truth["documents"][0]["businessReference"] = "LOAD-1"
        with self.assertRaises(ValueError):
            evaluate.compare(self.prediction, self.truth)

    def test_missing_group_assignments_are_not_treated_as_one_correct_group(self):
        for doc in self.truth["documents"]:
            doc["businessReference"] = "LOAD-1"
        report = evaluate.compare(self.prediction, self.truth)["grouping"]
        self.assertEqual(report["expectedLinkedPagePairs"], 3)
        self.assertEqual(report["proposedLinkedPagePairs"], 0)
        self.assertIsNone(report["pairPrecision"])
        self.assertEqual(report["pairRecall"], 0)
        self.assertEqual(report["referencePageAccuracy"], 0)

    def test_group_structure_and_reference_identity_are_distinct(self):
        for doc in self.truth["documents"]:
            doc["businessReference"] = "LOAD-1"
        for doc in self.prediction["documents"]:
            doc["businessReference"] = "WRONG-LOAD"
        report = evaluate.compare(self.prediction, self.truth)["grouping"]
        self.assertEqual(report["pairRecall"], 1)
        self.assertEqual(report["pairPrecision"], 1)
        self.assertEqual(report["referencePageAccuracy"], 0)

    def test_wrong_cross_group_link_lowers_pair_precision(self):
        for doc, reference in zip(self.truth["documents"], ["LOAD-A", "LOAD-A", "LOAD-B"]):
            doc["businessReference"] = reference
        for doc in self.prediction["documents"]:
            doc["businessReference"] = "LOAD-A"
        report = evaluate.compare(self.prediction, self.truth)["grouping"]
        self.assertEqual(report["expectedLinkedPagePairs"], 1)
        self.assertEqual(report["proposedLinkedPagePairs"], 3)
        self.assertEqual(report["pairPrecision"], 1 / 3)
        self.assertEqual(report["referencePageAccuracy"], 2 / 3)

    def test_invalid_source_page_numbers_are_rejected(self):
        for number in [0, -1, True, "1"]:
            with self.subTest(number=number):
                self.truth["documents"][0]["pages"][0]["pageNumber"] = number
                with self.assertRaises(ValueError):
                    evaluate.compare(self.prediction, self.truth)

    def test_workflow_provenance_is_retained_without_configuration_content(self):
        identity = {"id": "synthetic", "version": 2, "releaseId": "release", "releaseVersion": 1, "hash": "a" * 64}
        self.prediction["workflow"] = {**identity, "instructions": "Private configuration", "types": []}
        self.prediction["testRun"] = True
        self.truth["workflow"] = identity
        report = evaluate.compare(self.prediction, self.truth)
        self.assertEqual(report["workflow"], identity)
        self.assertTrue(report["testRun"])
        self.assertNotIn("instructions", report["workflow"])

    def test_mismatched_or_malformed_workflow_provenance_is_rejected(self):
        identity = {"id": "synthetic", "version": 2, "releaseId": "release", "releaseVersion": 1, "hash": "a" * 64}
        self.prediction["workflow"] = identity.copy()
        self.truth["workflow"] = {**identity, "version": 1}
        with self.assertRaises(ValueError):
            evaluate.compare(self.prediction, self.truth)
        del self.truth["workflow"]
        for key, value in [("version", True), ("releaseVersion", 0), ("hash", "missing"), ("releaseId", None)]:
            with self.subTest(key=key):
                self.prediction["workflow"] = {**identity, key: value}
                with self.assertRaises(ValueError):
                    evaluate.compare(self.prediction, self.truth)

    def test_legacy_provenance_and_preview_marker_are_not_invented(self):
        report = evaluate.compare(self.prediction, self.truth)
        self.assertIsNone(report["workflow"])
        self.assertFalse(report["testRun"])
        self.prediction["testRun"] = "false"
        with self.assertRaises(ValueError):
            evaluate.compare(self.prediction, self.truth)


class FieldEvaluationTests(unittest.TestCase):
    def setUp(self):
        self.names = ("po", "carrier", "address", "absent", "ambiguous", "invalid", "unlabeled", "other_kind")
        definition = {
            "id": "synthetic", "version": 3, "documentType": "invoice", "tables": [],
            "fields": [{"name": n, "kind": "text", "label": n, "pattern": None, "required": False} for n in self.names],
        }
        self.sha = "b" * 64
        self.packet = {
            "id": "p", "revision": 1, "status": "review", "workflowSha256": "c" * 64,
            "workflow": {"id": "w", "version": 1, "releaseId": "r", "releaseVersion": 1, "hash": "a" * 64,
                         "capabilities": {"extraction": {"definitionId": "synthetic", "version": 3,
                                                        "sha256": self.sha, "definition": definition}}},
            "pages": [{"id": "p1", "sourceId": "s", "pageNumber": 1,
                       "text": "PRIVATE-OCR 📦\r\n3003\n00003003\nPRIVATE-ADDRESS\nPRIVATE-UNLABELED\n42"}],
            "documents": [{"id": "d1", "type": "invoice", "pageIds": ["p1"]}],
        }
        # Opaque synthetic server digests: equality is tested here, the producer
        # tests the System.Text.Json digest. Run fields have no kind property.
        statuses = ("extracted", "missing", "extracted", "missing", "ambiguous", "invalid", "extracted", "extracted")
        values = ("3003", None, "PRIVATE-ADDRESS", None, None, None, "PRIVATE-UNLABELED", "42")
        self.row = {"documentId": "d1", "definitionSha256": self.sha, "tables": [], "fields": [
            {"name": name, "value": v, "status": status, "evidence": [self.span(v)] if v is not None else []}
            for name, v, status in zip(self.names, values, statuses)
        ]}
        self.run = {
            "id": "run", "packetId": "p", "packetRevision": 1, "createdAt": "2026-01-01T00:00:00Z",
            "definition": deepcopy(definition), "workflowSha256": self.packet["workflowSha256"], "results": [self.row],
        }
        self.truth = {"packetId": "p", "documents": [{
            "type": "invoice", "pages": [{"sourceId": "s", "pageNumber": 1}],
            "fields": {n: {"kind": "number" if n == "other_kind" else "text", "value": v}
                       for n, v in zip(self.names, ("00003003", "PRIVATE-CARRIER", None, None, None, "X", "", "42"))
                       if n != "unlabeled"},
        }]}

    def score(self):
        return evaluate.compare(self.packet, self.truth, self.run)["extraction"]

    def span(self, value):
        text = self.packet["pages"][0]["text"]
        return {"pageId": "p1", "text": value, "offset": len(text[:text.index(value)].encode("utf-16-le")) // 2,
                "length": len(value.encode("utf-16-le")) // 2, "textSha256": hashlib.sha256(text.encode()).hexdigest()}

    def test_explicit_null_unlabeled_kind_and_status_are_distinct(self):
        score = self.score()
        totals = score["totals"]
        self.assertEqual(
            {k: totals[k] for k in ("correct", "wrong", "missing", "unexpected", "unresolved", "expectedNull",
                                    "expectedValue", "unlabeled", "kindMismatch", "unchecked", "evaluatedLabels")},
            {"correct": 1, "wrong": 1, "missing": 1, "unexpected": 1, "unresolved": 2, "expectedNull": 3,
             "expectedValue": 4, "unlabeled": 1, "kindMismatch": 1, "unchecked": 0, "evaluatedLabels": 6},
        )
        self.assertEqual(totals["exactAccuracy"], 1 / 6)
        self.assertEqual(score["runStatusCounts"], {"extracted": 4, "missing": 2, "ambiguous": 1, "invalid": 1})
        self.assertEqual(score["documentsWithMeasuredValueError"], 1)
        self.assertTrue(score["packetHasMeasuredValueError"])
        by_field = {field["name"]: field for field in score["byField"]}
        self.assertEqual(by_field["ambiguous"]["unresolved"], 1)  # A null ambiguous proposal isn't correct absence.
        self.assertEqual(by_field["po"]["wrong"], 1)
        self.row["fields"][0].update(value="00003003", evidence=[self.span("00003003")])
        self.assertEqual(self.score()["byField"][0]["correct"], 1)
        for marker in ("PRIVATE-", "00003003", "3003", "evidence", "label", "createdAt"):
            self.assertNotIn(f'"{marker}"' if marker == "label" else marker, json.dumps(score))

    def test_missing_document_result_is_unchecked_even_for_expected_null(self):
        self.run["results"] = []
        score = self.score()
        self.assertEqual(score["proposedDocumentsWithoutResult"], 1)
        self.assertEqual(score["totals"]["unchecked"], 6)
        self.assertEqual(score["totals"]["correct"], 0)
        self.assertIsNone(score["totals"]["exactAccuracy"])
        self.assertIsNone(score["packetHasMeasuredValueError"])

    def test_evidence_matches_utf16_offsets_and_utf8_hash_of_original_page(self):
        field = self.row["fields"][0]
        for newline in ("\n", "\r\n"):
            text = f"📦{newline}identifiant: é-🎯"
            self.packet["pages"][0]["text"] = text
            for other in self.row["fields"]:
                other.update(status="missing", value=None, evidence=[])
            field.update(status="extracted", value="é-🎯", evidence=[self.span("é-🎯")])
            self.truth["documents"][0]["fields"]["po"]["value"] = field["value"]
            self.assertEqual(self.score()["byField"][0]["correct"], 1)
            ref = field["evidence"][0]
            self.assertEqual(ref["length"], 4)
            self.assertNotEqual(ref["offset"], text.index(ref["text"]))
            for bad in ([], [dict(ref, offset=9000)], [dict(ref, text="wrong")],
                        [dict(ref, length=3)], [dict(ref, textSha256="a" * 64)],
                        [self.span("identifiant")]):
                field["evidence"] = bad
                with self.assertRaises(ValueError):
                    self.score()

    def test_run_without_labels_measures_status_only(self):
        del self.truth["documents"][0]["fields"]
        score = self.score()
        self.assertEqual(score["totals"]["unlabeled"], len(self.names))
        self.assertEqual(score["runStatusCounts"]["extracted"], 4)
        self.assertIsNone(score["totals"]["exactAccuracy"])
        self.assertIsNone(score["packetHasMeasuredValueError"])

    def test_split_merge_and_type_mismatch_are_excluded_but_off_scope_is_not_a_miss(self):
        # One proposed false merge, one false split, two exact sequences with
        # scope-changing type errors, one exact in scope and one exact out of scope.
        pred = [("invoice", [1, 2]), ("invoice", [3]), ("invoice", [4]), ("invoice", [5]),
                ("other", [6]), ("invoice", [7]), ("other", [8])]
        truth = [("invoice", [1]), ("invoice", [2]), ("invoice", [3, 4]), ("other", [5]),
                 ("invoice", [6]), ("invoice", [7]), ("other", [8])]
        self.packet["pages"] = [dict(self.packet["pages"][0], id=f"p{n}", pageNumber=n) for n in range(1, 9)]
        self.packet["documents"] = [
            {"id": f"d{i}", "type": t, "pageIds": [f"p{n}" for n in ns]} for i, (t, ns) in enumerate(pred)
        ]
        self.run["results"] = []
        for doc in self.packet["documents"]:
            if doc["type"] == "invoice":
                result = dict(deepcopy(self.row), documentId=doc["id"])
                for field in result["fields"]:
                    for ref in field["evidence"]:
                        ref["pageId"] = doc["pageIds"][0]
                self.run["results"].append(result)
        self.truth["documents"] = [{
            "type": t, "pages": [{"sourceId": "s", "pageNumber": n} for n in ns],
            "fields": {"po": {"kind": "text", "value": "3003"}} if t == "invoice" else {},
        } for t, ns in truth]
        score = self.score()
        for key, value in {
            "inScopeExpectedDocuments": 5, "inScopeProposedDocuments": 5, "unmatchedExpectedDocuments": 3,
            "unmatchedProposedDocuments": 3, "matchedPagesButWrongTypeDocuments": 2, "matchedDocuments": 1,
            "proposedDocumentsWithoutResult": 0,
        }.items():
            self.assertEqual(score[key], value, key)
        self.assertEqual(score["totals"]["evaluatedLabels"], 1)
        self.assertEqual(score["totals"]["correct"], 1)
        self.assertFalse(score["packetHasMeasuredValueError"])

    def test_corrections_rejected_even_on_unmatched_docs_and_in_unscored_tables(self):
        self.packet["pages"].append({"id": "p2", "sourceId": "s", "pageNumber": 2})
        self.packet["documents"][0]["pageIds"].append("p2")
        self.truth["documents"].append({"type": "invoice", "pages": [{"sourceId": "s", "pageNumber": 2}]})
        self.row["fields"][0]["status"] = "corrected"
        with self.assertRaisesRegex(ValueError, "Reviewed"):
            self.score()
        self.row["fields"][0]["status"] = "extracted"
        table = {"name": "lines", "header": "ITEM", "columns": ["item"], "delimiter": "|"}
        self.run["definition"]["tables"] = [table]
        self.packet["workflow"]["capabilities"]["extraction"]["definition"]["tables"] = [table]
        self.row["tables"] = [{"name": "lines", "rows": [{"row": 1, "cells": [
            {"name": "item", "value": None, "status": "corrected", "evidence": []}
        ]}]}]
        with self.assertRaisesRegex(ValueError, "Reviewed"):
            self.score()

    def test_raw_run_binding_and_unique_coverage(self):
        for description, change in [
            ("missing digest", lambda p, r: p.pop("workflowSha256")),
            ("catalog hash", lambda p, r: r.update(workflowSha256=p["workflow"]["hash"])),
            ("wrong packet", lambda p, r: r.update(packetId="another")),
            ("bool revision", lambda p, r: r.update(packetRevision=True)),
            ("new revision", lambda p, r: r.update(packetRevision=2)),
            ("run id", lambda p, r: r.update(id="  ")),
            ("no frozen policy", lambda p, r: p["workflow"].pop("capabilities")),
            ("policy version", lambda p, r: p["workflow"]["capabilities"]["extraction"].update(version=1)),
            ("altered definition", lambda p, r: r["definition"]["fields"][0].update(label="CHANGED")),
            ("different JSON type", lambda p, r: r["definition"]["fields"][0].update(required=0)),
            ("result digest", lambda p, r: r["results"][0].update(definitionSha256="c" * 64)),
            ("unknown result", lambda p, r: r["results"][0].update(documentId="stale")),
            ("out-of-scope result", lambda p, r: p["documents"][0].update(type="other")),
            ("duplicate result", lambda p, r: r["results"].append(r["results"][0])),
            ("empty document identity", lambda p, r: p["documents"][0].update(id=" ")),
            ("missing result field", lambda p, r: r["results"][0]["fields"].pop()),
            ("duplicate field", lambda p, r: r["results"][0]["fields"].append(r["results"][0]["fields"][0])),
            ("unknown field", lambda p, r: r["results"][0]["fields"][0].update(name="other")),
            ("missing status", lambda p, r: r["results"][0]["fields"][0].pop("status")),
            ("unknown status", lambda p, r: r["results"][0]["fields"][0].update(status="pending")),
            ("missing value member", lambda p, r: r["results"][0]["fields"][0].pop("value")),
            ("non-string value", lambda p, r: r["results"][0]["fields"][0].update(value=3003)),
            ("unexpected value on missing", lambda p, r: r["results"][0]["fields"][1].update(value="X")),
            ("wrong evidence scope", lambda p, r: r["results"][0]["fields"][0].update(evidence=[
                {"pageId": "other", "offset": 0, "length": 1, "text": "X", "textSha256": "a" * 64}])),
        ]:
            with self.subTest(description):
                packet, run = deepcopy(self.packet), deepcopy(self.run)
                change(packet, run)
                with self.assertRaises(ValueError):
                    evaluate.compare(packet, self.truth, run)
        for wrapper in ({"runs": [self.run], "corrections": []}, {"packet": self.packet, "run": self.run}):
            with self.assertRaises(ValueError):
                evaluate.compare(self.packet, self.truth, wrapper)

    def test_malformed_truth_does_not_create_a_negative_label(self):
        for labels in (None, [], {"typo": {"value": None, "kind": "text"}}, {"po": None},
                       {"po": {"kind": "text"}}, {"po": {"kind": "text", "value": 3003}},
                       {"po": {"kind": "money", "value": None}}):
            with self.subTest(labels=labels):
                self.truth["documents"][0]["fields"] = labels
                with self.assertRaises(ValueError):
                    self.score()
        self.truth["documents"][0].update(type="other", fields={"po": {"kind": "text", "value": "X"}})
        with self.assertRaisesRegex(ValueError, "scope"):
            self.score()

    def review_history(self):
        corrected = deepcopy(self.run)
        corrected.update(id="edited", packetRevision=2)
        corrected["results"][0]["fields"][0].update(value="PRIVATE-EDIT", status="corrected", evidence=[])
        carried = deepcopy(corrected)
        carried.update(id="carried", packetRevision=3)
        event = {
            "packetId": "p", "previousRunId": "run", "resultId": "edited", "at": corrected["createdAt"],
            "actor": "PRIVATE-ACTOR",
            "correction": {"runId": "run", "revision": 1, "documentId": "d1", "field": "po",
                           "value": "PRIVATE-EDIT", "reason": "PRIVATE-REASON", "evidence": []},
        }
        carry_event = {
            "packetId": "p", "previousRunId": "edited", "resultId": "carried", "at": carried["createdAt"],
            "actor": "PRIVATE-ACTOR", "action": "unchanged document extraction carried to reviewed revision",
        }
        return {"runs": [deepcopy(self.run), corrected, carried], "corrections": [event, carry_event]}

    def test_history_counts_linked_explicit_edits_only_including_repeat_not_carry_forward(self):
        history = self.review_history()
        repeated = deepcopy(history["corrections"][0])
        repeated.update(previousRunId="carried", resultId="second-edit")
        repeated["correction"].update(revision=3, runId="carried", value=None)
        history["corrections"].append(repeated)
        run = deepcopy(history["runs"][-1])
        run.update(id="second-edit", packetRevision=4)
        run["results"][0]["fields"][0]["value"] = None
        history["runs"].append(run)
        report = evaluate.compare(self.packet, self.truth, self.run, history)
        self.assertEqual(report["extraction"], self.score())
        work = report["reviewWork"]
        self.assertEqual(work["explicitFieldCorrections"], 2)
        self.assertEqual(work["documentsWithFieldCorrections"], 1)
        self.assertTrue(work["packetHasFieldCorrections"])
        self.assertEqual(work["byField"][0], {"name": "po", "explicitFieldCorrections": 2})
        self.assertNotIn("PRIVATE-", json.dumps(report))
        self.assertNotIn("second-edit", json.dumps(report))

    def test_history_ignores_other_definition_and_workflow_events_but_rejects_cross_links(self):
        for binding in ("definition", "workflowSha256"):
            with self.subTest(binding):
                history = self.review_history()
                history["runs"][0]["id"] = "other-start"
                history["corrections"][0]["previousRunId"] = "other-start"
                history["corrections"][0]["correction"]["runId"] = "other-start"
                for run in history["runs"]:
                    if binding == "definition":
                        run["definition"]["fields"][0]["label"] = "different"
                        run["results"][0]["definitionSha256"] = "f" * 64
                    else:
                        run["workflowSha256"] = "e" * 64
                history["runs"].append(deepcopy(self.run))
                score = evaluate.compare(self.packet, self.truth, self.run, history)
                self.assertEqual(score["reviewWork"]["explicitFieldCorrections"], 0)
                history["corrections"][0]["previousRunId"] = "run"
                with self.assertRaisesRegex(ValueError, "links inconsistent"):
                    evaluate.compare(self.packet, self.truth, self.run, history)

    def test_same_revision_configured_reuse_is_not_a_new_edit(self):
        history = self.review_history()
        before = history["runs"][-1]
        history["runs"].append(dict(before, id="refilled"))
        event = dict(history["corrections"][-1], previousRunId=before["id"], resultId="refilled",
                     action="unchanged document extraction reused in configured run")
        history["corrections"].append(event)
        work = evaluate.compare(self.packet, self.truth, self.run, history)["reviewWork"]
        self.assertEqual(work["explicitFieldCorrections"], 1)
        history["runs"][-1]["packetRevision"] += 1
        with self.assertRaisesRegex(ValueError, "revision"):
            evaluate.compare(self.packet, self.truth, self.run, history)

    def test_unlinked_corrected_result_cannot_establish_a_review_count(self):
        history = self.review_history()
        history["corrections"].pop(0)
        report = evaluate.compare(self.packet, self.truth, self.run, history)
        self.assertIsNone(report["reviewWork"])
        self.assertEqual(report["extraction"], self.score())

    def test_fresh_extraction_on_new_document_can_start_a_new_edit_chain(self):
        history = self.review_history()
        fresh = deepcopy(self.run)
        fresh.update(id="fresh", packetRevision=5)
        fresh["results"][0]["documentId"] = "after-split"
        edited = deepcopy(fresh)
        edited.update(id="fresh-edit", packetRevision=6)
        edited["results"][0]["fields"][0].update(value=None, status="corrected")
        history["runs"].extend([fresh, edited])
        history["corrections"].append({
            "packetId": "p", "previousRunId": "fresh", "resultId": "fresh-edit",
            "correction": {"runId": "fresh", "revision": 5, "documentId": "after-split", "field": "po",
                           "value": None, "reason": "omit", "category": "omit", "evidence": []},
        })
        work = evaluate.compare(self.packet, self.truth, self.run, history)["reviewWork"]
        self.assertEqual(work["explicitFieldCorrections"], 2)
        self.assertEqual(work["documentsWithFieldCorrections"], 2)

    def test_modern_and_legacy_events_check_effective_evidence_and_typed_values(self):
        for kind, submitted, normalized in (("text", " trim ", "trim"), ("date", "03/14/2026", "2026-03-14"),
                                            ("boolean", "Yes", "true"), ("number", "1,234.50", "1234.50"),
                                            ("number", "12.50-", "-12.50")):
            with self.subTest(kind=kind, submitted=submitted):
                self.packet["workflow"]["capabilities"]["extraction"]["definition"]["fields"][0]["kind"] = kind
                self.run["definition"]["fields"][0]["kind"] = kind
                history = self.review_history()
                event = history["corrections"][0]
                before = self.run["results"][0]["fields"][0]
                after = history["runs"][1]["results"][0]["fields"][0]
                after.update(value=normalized, evidence=before["evidence"])
                history["runs"][2]["results"][0]["fields"][0] = deepcopy(after)
                event["correction"].update(value=submitted, evidence=before["evidence"])
                work = evaluate.compare(self.packet, self.truth, review_history=history)["reviewWork"]
                self.assertEqual(work["explicitFieldCorrections"], 1)
                event.update(before=before, after=after, fieldKind=kind, normalizedValue=normalized)
                event["correction"].update(category="transcription", evidence=[])
                work = evaluate.compare(self.packet, self.truth, review_history=history)["reviewWork"]
                self.assertEqual(work["explicitFieldCorrections"], 1)
                event["correction"]["value"] = None
                with self.assertRaisesRegex(ValueError, "submitted value"):
                    evaluate.compare(self.packet, self.truth, review_history=history)

    def test_history_only_and_unmeasured_vs_zero(self):
        no_history = evaluate.compare(self.packet, self.truth, self.run)
        self.assertIsNone(no_history["reviewWork"])
        history = {"runs": [self.run], "corrections": []}
        score = evaluate.compare(self.packet, self.truth, review_history=history)
        self.assertIsNone(score["extraction"])
        self.assertEqual(score["reviewWork"]["explicitFieldCorrections"], 0)
        self.assertFalse(score["reviewWork"]["packetHasFieldCorrections"])

    def test_history_rejects_ambiguous_links_and_malformed_events(self):
        for description, change in [
            ("no corrections array", lambda h: h.pop("corrections")),
            ("missing initial capture", lambda h: h["runs"].pop(0)),
            ("different initial capture", lambda h: h["runs"][0]["results"].clear()),
            ("mixed packets", lambda h: h["runs"][1].update(packetId="other")),
            ("cross packet", lambda h: h["corrections"][0].update(packetId="other")),
            ("duplicate event", lambda h: h["corrections"].append(h["corrections"][0])),
            ("lost result", lambda h: h["corrections"][0].update(resultId="unknown")),
            ("unknown action", lambda h: h["corrections"][1].update(action="another action")),
            ("wrong source", lambda h: h["corrections"][0]["correction"].update(runId="edited")),
            ("bad revision", lambda h: h["corrections"][0]["correction"].update(revision=True)),
            ("missing request value", lambda h: h["corrections"][0]["correction"].pop("value")),
            ("wrong document", lambda h: h["corrections"][0]["correction"].update(documentId="unknown")),
            ("wrong field", lambda h: h["corrections"][0]["correction"].update(field="unknown")),
            ("wrong clear", lambda h: h["corrections"][0]["correction"].update(value=None)),
            ("wrong populated request", lambda h: h["corrections"][0]["correction"].update(value="other")),
            ("invalid omission", lambda h: h["corrections"][0]["correction"].update(category="omit")),
            ("dropped transcription evidence", lambda h: h["corrections"][0]["correction"].update(category="transcription")),
            ("wrong carried fields", lambda h: h["runs"][2]["results"][0]["fields"][0].update(value=None)),
            ("wrong carried documents", lambda h: h["corrections"][1].update(documentIds=["another"])),
            ("wrong saved snapshot", lambda h: h["corrections"][0].update(before={})),
            ("wrong current run", lambda h: h.update(currentConfiguredRunId="absent")),
            ("different recorded edit", lambda h: h["corrections"][0].update(normalizedValue=None)),
            ("no recorded edit", lambda h: h["runs"][1]["results"][0]["fields"][0].update(status="extracted")),
        ]:
            with self.subTest(description):
                history = self.review_history()
                change(history)
                with self.assertRaises(ValueError):
                    evaluate.compare(self.packet, self.truth, self.run, history)

    def test_cli_accepts_raw_run_and_old_invocation_and_rejects_ambiguous_json(self):
        with tempfile.TemporaryDirectory() as folder:
            paths = [Path(folder) / name for name in ("packet.json", "truth.json", "run.json")]
            for path, data in zip(paths, (self.packet, self.truth, self.run)):
                path.write_text(json.dumps(data), encoding="utf-8-sig")
            cmd = [sys.executable, "-B", spec.origin, *paths[:2]]
            invoke = lambda args: subprocess.run(args, text=True, capture_output=True)
            self.assertIsNone(json.loads(invoke(cmd).stdout)["extraction"])
            cmd.extend(["--extraction-run", paths[2]])
            self.assertEqual(json.loads(invoke(cmd).stdout)["extraction"]["totals"]["wrong"], 1)
            history_path = Path(folder) / "history.json"
            history_path.write_text(json.dumps(self.review_history()), encoding="utf-8")
            cmd.extend(["--review-history", history_path])
            self.assertEqual(json.loads(invoke(cmd).stdout)["reviewWork"]["explicitFieldCorrections"], 1)
            paths[2].write_text('{"id":"PRIVATE-1","id":"PRIVATE-2"}', encoding="utf-8")
            failure = invoke(cmd)
            self.assertEqual(failure.returncode, 2)
            self.assertIn("Duplicate JSON object key", failure.stderr)
            self.assertNotIn("PRIVATE-", failure.stderr)
            paths[2].write_text("null", encoding="utf-8")
            self.assertEqual(invoke(cmd).returncode, 2)


if __name__ == "__main__":
    unittest.main()
