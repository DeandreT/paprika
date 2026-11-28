import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from zipfile import ZipFile

SCRIPT = Path(__file__).resolve().parents[1] / "scripts" / "check-receiving-export.py"
spec = importlib.util.spec_from_file_location("receiving_export", SCRIPT)
checker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(checker)


class ReceivingExportTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.TemporaryDirectory()
        self.addCleanup(self.root.cleanup)
        self.archive = Path(self.root.name) / "approved.zip"

    def export(self, endings=("\n", "\n"), mutate=lambda fields: None, mutate_manifest=lambda manifest: None):
        expected = json.loads((checker.FIXTURE / "expected.json").read_text())
        pages = json.loads((checker.FIXTURE / "pages.json").read_text())
        definition = expected["definition"]
        ids = {"id": "paperwork", "hash": "b" * 64, "capabilities": {"extraction": {
            "definitionId": definition["id"], "version": definition["version"], "sha256": definition["sha256"]}}}
        document = expected["documents"][0]
        document["documentId"] = "doc"
        manifest_pages = [{"sourceId": "s", "pageId": f"p{i}", "pageNumber": i} for i in (1, 2)]
        for field in document["fields"]:
            for ref in field["evidence"]:
                i = ref["pageNumber"] - 1
                text = ref.pop("text")
                offset = pages[i].replace("\n", endings[i]).index(text)
                ref.update(manifest_pages[i], offset=offset, length=len(text))
        fields = {"schemaVersion": 1, "workflowHash": ids["hash"], "packetId": "packet", "revision": 4,
                  "definition": definition, "documents": [document]}
        manifest = {"id": "packet", "revision": 4, "workflow": ids, "sources": [
            {"id": "s", "sha256": expected["sourceSha256"], "name": expected["sourceName"], "pageCount": 2}],
            "documents": [{"type": "bol", "id": "doc", "pages": manifest_pages}]}
        mutate(fields)
        mutate_manifest(manifest)
        with ZipFile(self.archive, "w") as archive:
            for name, obj in [("manifest.json", manifest), ("fields.json", fields)]:
                archive.writestr(name, json.dumps(obj))

    def test_producer_newlines_independent_of_checker_os(self):
        for newline in ("\n", "\r\n"):
            self.export((newline, newline))
            self.assertEqual(6, checker.check(self.archive))
        self.export(("\n", "\r\n"))
        with self.assertRaisesRegex(checker.Mismatch, "span"):
            checker.check(self.archive)

    def test_wrong_value_stale_revision_and_bad_evidence_are_rejected(self):
        for mutate in (
            lambda f: f.update(revision=5),
            lambda f: f["documents"][0]["fields"][2].update(value="3003"),
            lambda f: f["documents"][0]["fields"][-1].pop("value"),
            lambda f: f["documents"][0]["fields"][-1].update(status="missing"),
            lambda f: f["documents"][0]["fields"][3]["evidence"][0].update(sourceId="another"),
            lambda f: f["documents"][0]["fields"][3]["evidence"][0].update(offset=0),
        ):
            self.export(mutate=mutate)
            result = subprocess.run([sys.executable, "-B", SCRIPT, self.archive], capture_output=True, text=True)
            self.assertNotEqual(0, result.returncode)
            self.assertNotIn("Traceback", result.stderr)
            self.assertNotIn("Example Receivng Freight", result.stderr)

    def test_definition_order_and_evidence_projection(self):
        self.export(mutate=lambda f: f["documents"][0]["fields"].reverse())
        with self.assertRaisesRegex(checker.Mismatch, "definition order"):
            checker.check(self.archive)
        self.export(mutate=lambda f: f["documents"][0]["fields"][0]["evidence"][0].update(text="excerpt"))
        with self.assertRaisesRegex(checker.Mismatch, "reference properties"):
            checker.check(self.archive)

    def test_manifest_must_identify_the_fixture_and_its_page_order(self):
        for mutate in (
            lambda m: m["sources"][0].update(pageCount=2.0),
            lambda m: m["sources"][0].update(sha256="c" * 64),
            lambda m: m["workflow"]["capabilities"]["extraction"].update(version=True),
            lambda m: m["workflow"].update(hash="a" * 64),
            lambda m: m["documents"][0]["pages"].reverse(),
            lambda m: m["documents"][0]["pages"][1].update(pageId="p1"),
        ):
            self.export(mutate_manifest=mutate)
            with self.assertRaises(checker.Mismatch):
                checker.check(self.archive)


if __name__ == "__main__":
    unittest.main()
