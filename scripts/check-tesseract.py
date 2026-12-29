"""Run configured local OCR tests and require every real-engine case to pass."""

import os
from pathlib import Path
import subprocess
import tempfile
import xml.etree.ElementTree as ET


CLASSIFIER = "TesseractCanRunOfflineOrFeedOnlyTextToExplicitClaudeClassifier"
REQUIRED = {
    CLASSIFIER,
    "ReadsRealEnglishPdfAndNativeImageThroughUploadReviewAndNewRunWithoutHttp",
    "UnavailablePdfRasterFailsActionablyAndRetryKeepsCompletedPage",
}


def main():
    directory = os.environ.get("PAPRIKA_TEST_TESSERACT_DIRECTORY", "").strip()
    version = os.environ.get("PAPRIKA_TEST_TESSERACT_VERSION", "").strip()
    if not Path(directory).is_absolute() or not version:
        raise SystemExit("Set PAPRIKA_TEST_TESSERACT_DIRECTORY (absolute) and PAPRIKA_TEST_TESSERACT_VERSION.")
    engine = "tesseract.exe" if os.name == "nt" else "tesseract"
    for filename in (engine, "tessdata/eng.traineddata"):
        if not (Path(directory) / filename).is_file():
            raise SystemExit(f"Missing {filename} in the configured Tesseract directory.")

    with tempfile.TemporaryDirectory() as results:
        subprocess.run([
            "dotnet", "test", "server.Tests/paprika.Tests.csproj",
            "--filter", f"FullyQualifiedName~TesseractWorkflowTests|FullyQualifiedName~{CLASSIFIER}",
            "--results-directory", results, "--logger", "trx;LogFileName=ocr.trx",
        ], cwd=Path(__file__).resolve().parents[1], check=True)
        tests = ET.parse(Path(results) / "ocr.trx").findall(".//{*}UnitTestResult")
        passed = {test.attrib["testName"].split(".")[-1] for test in tests if test.get("outcome") == "Passed"}
        if missing := REQUIRED - passed:
            raise SystemExit("Missing or skipped OCR tests: " + ", ".join(sorted(missing)))


if __name__ == "__main__":
    main()
