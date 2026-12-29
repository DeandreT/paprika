"""Black-box checks using only synthetic packets and the standard library."""

import copy
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SAMPLE = ROOT / "tests" / "fixtures" / "paired"
CLI = ROOT / "scripts" / "paired_evaluation.py"


def run(*args, code=0):
    result = subprocess.run([sys.executable, "-B", *args], capture_output=True, text=True, timeout=20)
    if result.returncode != code:
        raise AssertionError(result.stderr + result.stdout)
    return result.stdout if code == 0 else result.stderr


class PairedEvaluation(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name) / "sample"
        run(SAMPLE / "prepare.py", self.root)
        self.path = self.root / "batch.json"
        self.batch = json.loads(self.path.read_text())
        self.rows = self.batch["observations"]
        self.case = self.batch["cases"][0]
        self.baseline = self.root / "baseline.json"

    def report(self):
        self.path.write_text(json.dumps(self.batch), encoding="utf-8")
        return json.loads(run(CLI, self.path, "--json"))

    def test_repeatable_with_distinct_stages_and_fixed_denominators(self):
        text = run(CLI, self.path, "--json")
        self.assertEqual(text, run(CLI, self.path, "--json"))
        self.assertNotIn(str(self.root), text)
        self.assertNotIn("SAMPLE-A", text)
        result = json.loads(text)
        total = result["total"]
        self.assertEqual(total["expectedCases"], 3)
        self.assertEqual(total["baseline"]["states"], {"missing": 1, "blocked": 1, "complete": 1})
        self.assertEqual(total["paprika"]["states"], {"timeout": 1, "missing": 1, "complete": 1})
        self.assertEqual(total["prediction"]["type"], dict(expected=7, baselineCorrect=3, baselineCovered=4,
                                                         paprikaCorrect=4, paprikaCovered=4, agree=3, paired=4,
                                                         baselinePairedCorrect=3, paprikaPairedCorrect=4, bothCorrect=3))
        self.assertEqual(total["prediction"]["group"]["expected"], 5)
        self.assertEqual(total["review"]["type"]["baselineCorrect"], 4)
        self.assertEqual(total["review"]["pages"]["paprikaCovered"], 0)
        self.assertEqual(total["review"]["businessReference"]["agree"], 0)
        self.assertEqual(result["cohorts"]["repeated-pages"]["prediction"]["type"]["expected"], 4)
        self.assertEqual(result["cohorts"]["single-page"]["prediction"]["pages"]["paired"], 0)
        self.assertIn("prediction/type: 7 | 3/4 | 4/4 | 3/4 | 3", run(CLI, self.path))

    def test_effort_transport_and_business_receipt_are_distinct(self):
        total = self.report()["total"]
        self.assertEqual(total["baseline"]["humanSeconds"], 30)
        self.assertEqual(total["baseline"]["effortCases"], 2)
        self.assertEqual(total["paprika"]["effortCases"], 0)
        self.assertEqual(total["paprika"]["transport"]["sent"], 1)
        self.assertEqual(total["paprika"]["businessReceipt"], {"unknown": 3})
        self.assertEqual(total["baseline"]["businessReceipt"]["accepted"], 1)
        self.rows[0]["businessReceipt"]["caseId"] = "held"
        self.assertEqual(self.report()["total"]["baseline"]["businessReceipt"], {"unknown": 3})

    def test_two_wrong_answers_are_not_correct(self):
        self.case["expected"][0]["type"] = "note"
        metrics = self.report()["total"]["prediction"]["type"]
        self.assertEqual((metrics["agree"], metrics["bothCorrect"]), (3, 1))

    def test_wrong_group_blocks_field_credit_not_page_credit(self):
        self.case["expected"][0]["pages"].reverse()
        metrics = self.report()["total"]["prediction"]
        self.assertEqual(metrics["pages"]["bothCorrect"], 4)
        self.assertEqual(metrics["group"]["bothCorrect"], 2)
        self.assertEqual(metrics["businessReference"]["paprikaCovered"], 0)

    def test_candidate_is_not_verified_and_wrong_record_is_not_verified(self):
        fields = self.case["expected"][0]["shipment"]
        fields["lookupStatus"] = "verified"
        baseline = json.loads(self.baseline.read_text())
        observed = baseline["prediction"]["documents"][0]["shipment"]
        observed.update(lookupStatus="verified", recordIds=["other"])
        self.baseline.write_text(json.dumps(baseline))
        metrics = self.report()["total"]["prediction"]
        self.assertEqual(metrics["lookupStatus"]["baselineCorrect"], 1)
        self.assertEqual(metrics["verification"]["baselineCorrect"], 0)
        self.assertEqual(metrics["recordIds"]["paprikaCorrect"], 1)
        self.assertEqual(metrics["verification"]["paprikaCorrect"], 0)
        observed.update(recordIds=["sample-1"])
        self.baseline.write_text(json.dumps(baseline))
        self.assertEqual(self.report()["total"]["prediction"]["verification"]["baselineCorrect"], 1)

    def test_duplicate_and_swapped_identical_occurrences(self):
        self.rows.append(self.rows[0])
        self.rows[1]["sourceIds"][1:] = ["copy-b", "copy-a"]
        total = self.report()["total"]
        self.assertEqual(total["baseline"]["states"]["duplicate"], 1)
        self.assertEqual(total["paprika"]["states"]["invalid"], 1)
        self.assertEqual(total["prediction"]["pages"]["expected"], 7)
        self.assertEqual(total["prediction"]["pages"]["paired"], 0)

    def test_reused_file_does_not_multiply_credit(self):
        self.batch["cases"].append(dict(self.case, caseId="extra"))
        self.rows.append(dict(self.rows[1], caseId="extra"))
        total = self.report()["total"]
        self.assertEqual(total["paprika"]["states"]["duplicate"], 2)
        self.assertEqual(total["prediction"]["pages"]["paprikaCovered"], 0)

    def test_reformatted_capture_still_counts_as_duplicate(self):
        self.batch["cases"].append(dict(self.case, caseId="copy"))
        capture = json.loads((self.root / "capture.json").read_text())
        (self.root / "second.json").write_text(json.dumps(capture, sort_keys=True))
        self.rows.append(dict(self.rows[1], caseId="copy", file="second.json"))
        self.assertEqual(self.report()["total"]["paprika"]["states"]["duplicate"], 2)

    def test_wrong_source_digest_invalidates_both_observations(self):
        self.case["sources"][0]["sha256"] = "0" * 64
        total = self.report()["total"]
        for side in ("baseline", "paprika"):
            self.assertEqual(total[side]["states"]["invalid"], 1)

    def test_bad_checksum_and_missing_file_preserve_roster(self):
        self.baseline.unlink()
        path = self.root / "capture.json"
        capture = json.loads(path.read_text())
        capture["captureSha256"] = "0" * 64
        path.write_text(json.dumps(capture))
        total = self.report()["total"]
        self.assertEqual(total["baseline"]["states"]["missingFile"], 1)
        self.assertEqual(total["paprika"]["states"]["invalid"], 1)
        self.assertEqual(total["prediction"]["group"]["expected"], 5)

    def test_unavailable_lineage_and_malformed_page_partition(self):
        baseline = json.loads(self.baseline.read_text())
        stage = baseline["prediction"]
        stage["lineage"] = "unavailable"
        for doc in stage["documents"]:
            del doc["pages"]
        self.baseline.write_text(json.dumps(baseline))
        total = self.report()["total"]
        self.assertEqual(total["prediction"]["pages"]["baselineCovered"], 0)
        self.assertEqual(total["review"]["pages"]["baselineCovered"], 4)
        baseline["review"]["documents"].pop()
        self.baseline.write_text(json.dumps(baseline))
        self.assertEqual(self.report()["total"]["baseline"]["states"]["invalid"], 1)

    def test_ambiguous_or_invalid_roster_fails_before_scoring(self):
        for mutation in (lambda b: b["cases"].append(self.case),
                         lambda b: b["cases"][0]["expected"].pop(),
                         lambda b: b["observations"][0].update(caseId="unknown"),
                         lambda b: b["cases"][0]["sources"][1].update(sourceId="first")):
            altered = copy.deepcopy(self.batch)
            mutation(altered)
            self.path.write_text(json.dumps(altered))
            self.assertIn("Invalid batch", run(CLI, self.path, code=2))


if __name__ == "__main__":
    unittest.main()
