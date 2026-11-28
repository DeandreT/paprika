"""Check the approved field projection (fields.json and manifest.json) in the synthetic receiving ZIP."""

import argparse
import json
import re
from pathlib import Path
from zipfile import BadZipFile, ZipFile


FIXTURE = Path(__file__).resolve().parents[1] / "tests" / "fixtures" / "receiving"


class Mismatch(ValueError):
    pass


def require(condition, message):
    if not condition:
        raise Mismatch(message)


def read_entry(archive, name):
    entries = [info for info in archive.infolist() if info.filename == name]
    require(len(entries) == 1, f"Expected exactly one {name}.")
    require(entries[0].file_size <= 4 * 1024 * 1024, f"{name} exceeds the fixture size limit.")
    return json.loads(archive.read(entries[0]), object_pairs_hook=unique_keys)


def unique_keys(pairs):
    obj = dict(pairs)
    require(len(obj) == len(pairs), "Duplicate JSON property in export.")
    return obj


def span_text(page, ref):
    # The server counts UTF-16 code units, not Python characters.
    start, length = ref["offset"], ref["length"]
    if type(start) is not int or type(length) is not int or start < 0 or length <= 0:
        return None
    raw = page.encode("utf-16-le")
    if (start + length) * 2 > len(raw):
        return None
    return raw[start * 2:(start + length) * 2].decode("utf-16-le", errors="replace")


def check(export_path):
    expected = json.loads((FIXTURE / "expected.json").read_text(encoding="utf-8"))
    pages = json.loads((FIXTURE / "pages.json").read_text(encoding="utf-8"))
    with ZipFile(export_path) as archive:
        fields = read_entry(archive, "fields.json")
        manifest = read_entry(archive, "manifest.json")

    require(type(fields["schemaVersion"]) is int and fields["schemaVersion"] == expected["schemaVersion"],
            "Unsupported fields.json version.")
    require(isinstance(fields["packetId"], str) and fields["packetId"] and fields["packetId"] == manifest["id"]
            and type(fields["revision"]) is int and fields["revision"] >= 1
            and type(manifest["revision"]) is int and fields["revision"] == manifest["revision"],
            "Packet or revision differs from manifest.")
    workflow = manifest["workflow"]
    require(re.fullmatch("[a-f0-9]{64}", fields["workflowHash"]) and fields["workflowHash"] == workflow["hash"],
            "Workflow differs from manifest.")
    policy = workflow["capabilities"]["extraction"]
    identity = fields["definition"]
    require(identity["id"] == policy["definitionId"] == expected["definition"]["id"]
            and type(identity["version"]) is int and type(policy["version"]) is int
            and identity["version"] == policy["version"] == expected["definition"]["version"]
            and identity["sha256"] == policy["sha256"] == expected["definition"]["sha256"],
            "Unexpected extraction definition.")
    require(len(manifest["sources"]) == 1, "Expected one fixture source.")
    source = manifest["sources"][0]
    require(isinstance(source["id"], str) and source["id"] and source["name"] == expected["sourceName"]
            and type(source["pageCount"]) is int and source["pageCount"] == len(pages),
            "Fixture source name or page count differs.")
    require(source["sha256"] == expected["sourceSha256"], "The source digest differs from the synthetic PDF.")
    require(len(manifest["documents"]) == len(fields["documents"]) == len(expected["documents"]) == 1,
            "Expected one approved receiving document.")
    document, mapping, truth = fields["documents"][0], manifest["documents"][0], expected["documents"][0]
    require(isinstance(mapping["id"], str) and mapping["id"] and document["documentId"] == mapping["id"]
            and document["type"] == mapping["type"] == truth["type"],
            "Document identity or type differs.")
    require([p["pageNumber"] for p in mapping["pages"]] == list(range(1, len(pages) + 1))
            and len({p["pageId"] for p in mapping["pages"]}) == len(pages)
            and all(type(p["pageNumber"]) is int and isinstance(p["pageId"], str) and p["pageId"]
                    and p["sourceId"] == source["id"] for p in mapping["pages"]),
            "Source pages are missing, duplicated, or out of order.")
    require([f["name"] for f in document["fields"]] == [f["name"] for f in truth["fields"]],
            "Field names or definition order differ from the fixture.")
    # Simulated PDF text uses its producer's native line ending on every page.
    line_endings = ["\n", "\r\n"]
    for field, want in zip(document["fields"], truth["fields"]):
        name = want["name"]
        require(all(field[k] == want[k] for k in ("kind", "status", "value")),
                f"{name}: kind, review status, or value differs.")
        require(len(field["evidence"]) == len(want["evidence"]), f"{name}: evidence count differs.")
        for ref, original in zip(field["evidence"], want["evidence"]):
            require(set(ref) == {"pageId", "sourceId", "pageNumber", "offset", "length"},
                    f"{name}: expected only the approved evidence reference properties.")
            number = original["pageNumber"]
            page = mapping["pages"][number - 1]
            require(type(ref["pageNumber"]) is int and ref["pageNumber"] == number
                    and ref["pageId"] == page["pageId"] and ref["sourceId"] == source["id"],
                    f"{name}: evidence points to the wrong source page.")
            line_endings = [eol for eol in line_endings
                            if span_text(pages[number - 1].replace("\n", eol), ref) == original["text"]]
            require(line_endings, f"{name}: evidence span does not select the original printed text.")
    return len(document["fields"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("export", type=Path, help="Approved ZIP from the synthetic receiving workflow")
    args = parser.parse_args()
    try:
        count = check(args.export)
    except Mismatch as error:
        parser.exit(1, f"FAIL: {error}\n")
    except (OSError, ValueError, BadZipFile, IndexError, KeyError, TypeError, RuntimeError):
        parser.exit(2, "Invalid ZIP or fixture JSON. Supply the approved export for this fixture.\n")
    print(f"PASS: {count} approved fields, review statuses, and source spans match the receiving fixture (field projection).")


if __name__ == "__main__":
    main()
