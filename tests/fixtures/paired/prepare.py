"""Materialize the fictional paired batch in a new local directory."""

import shutil
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
COMPARISON = HERE.parent / "comparison"
sys.path.insert(0, str(COMPARISON))
from generate import generate


def prepare(root):
    generate(root)
    shutil.copyfile(COMPARISON / "reference-capture.json", root / "capture.json")
    shutil.copyfile(HERE / "batch.json", root / "batch.json")


if __name__ == "__main__":
    prepare(Path(sys.argv[1]))
