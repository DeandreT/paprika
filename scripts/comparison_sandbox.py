"""Owned local Simulation host and read-only adapter for Paprika's SQLite capture format."""

import contextlib
import ctypes
import http.client
import json
import os
import re
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
import uuid
from itertools import chain
from pathlib import Path

from comparison_evidence import CAPTURE, HUMAN_ACTIONS, capture_digest, intake_key, read_capture, read_json, require, sha


MARKER = "comparison-sandbox.json"
FROZEN = "initial-capture.json"


def json_bytes(value):
    return (json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False) + "\n").encode("utf-8")


def write_new(path, value):
    # Publish complete files only, without overwriting a concurrent writer's evidence.
    with tempfile.NamedTemporaryFile("wb", dir=path.parent, delete=False) as temp:
        staged = Path(temp.name)
        try:
            temp.write(json_bytes(value))
            temp.close()
            os.link(staged, path)
        finally:
            temp.close()
            staged.unlink(missing_ok=True)


@contextlib.contextmanager
def new_directory(path):
    """Publish a complete directory in one rename, never replacing even an empty directory."""
    require(not path.exists(), "Destination directory already exists.")
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=path.parent) as work:
        staged = Path(work) / "new"
        staged.mkdir(mode=0o700)
        yield staged
        if os.name == "nt":  # os.rename on Windows always refuses an existing destination.
            staged.rename(path)
            return
        libc = ctypes.CDLL(None, use_errno=True)
        if sys.platform == "darwin" and hasattr(libc, "renamex_np"):
            status = libc.renamex_np(os.fsencode(staged), os.fsencode(path), 4)  # RENAME_EXCL
        elif sys.platform.startswith("linux") and hasattr(libc, "renameat2"):
            status = libc.renameat2(-100, os.fsencode(staged), -100, os.fsencode(path), 1)  # AT_FDCWD, NOREPLACE
        else:
            raise ValueError("This platform lacks atomic no-replace directory publication.")
        if status != 0:
            err = ctypes.get_errno()
            raise OSError(err, os.strerror(err), str(path))


def sandbox_marker(root, app=None, identity=None):
    if app:
        require(app.name == "paprika.Api.dll" and app.is_file(), "Expected a local published paprika.Api.dll.")
    path = root / MARKER
    if identity and not root.exists():
        require(shutil.which("dotnet"), "The .NET runtime is required for isolated local submission.")
        require(app.with_suffix(".runtimeconfig.json").is_file(), "Incomplete published Paprika package.")
        marker = {"schema": "comparison-sandbox/v1", "path": str(root), "appSha256": sha(app.read_bytes()), **identity}
        with new_directory(root) as staged:
            write_new(staged / MARKER, marker)
    require(path.is_file(), "Expected a new path or a runner-owned comparison sandbox.")
    marker = read_json(path)
    require(marker["schema"] == "comparison-sandbox/v1" and marker["path"] == str(root),
            "Invalid comparison sandbox marker.")
    if identity:
        require(all(marker[k] == v for k, v in identity.items()), "Sandbox belongs to a different intake.")
    if app:
        require(sha(app.read_bytes()) == marker["appSha256"],
                "Use the same trusted Paprika assembly that created the sandbox.")
    data = root / "data"
    require(data.resolve() == data and (data / "jobs.sqlite").resolve() == data / "jobs.sqlite",
            "Sandbox database must be local to the owned directory.")
    return marker


def request(port, path, body=None, headers=None, timeout=10):
    # A numeric loopback peer; no DNS, system proxy, cookies or redirects.
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=timeout)
    try:
        conn.request("GET" if body is None else "POST", path, body, headers or {})
        response = conn.getresponse()
        require(response.status == 200, f"Local Paprika {path.split('?')[0]} returned HTTP {response.status}.")
        return json.loads(response.read())
    finally:
        conn.close()


@contextlib.contextmanager
def host(root, app, marker, timeout):
    dotnet = shutil.which("dotnet")
    require(dotnet, "The .NET runtime is required for isolated local submission.")
    env = {k: os.environ[k] for k in ("SystemRoot", "WINDIR", "PATH", "ProgramFiles", "DOTNET_ROOT", "LANG")
           if k in os.environ}
    with tempfile.TemporaryDirectory(prefix="host-", dir=root) as directory:
        clean = Path(directory)
        # No inherited appsettings, launch profile, development secrets, storage or provider configuration.
        env.update(HOME=directory, USERPROFILE=directory, LOCALAPPDATA=directory, APPDATA=directory,
                   TEMP=directory, TMP=directory, TMPDIR=directory, DOTNET_NOLOGO="1",
                   DOTNET_ENVIRONMENT="Production", ASPNETCORE_ENVIRONMENT="Production")
        with socket.socket() as reservation:
            reservation.bind(("127.0.0.1", 0))
            port = reservation.getsockname()[1]
        args = [dotnet, str(app), "--contentRoot", directory, "--paprika:DataDirectory", str(root / "data"),
                "--paprika:Mode", "simulation", "--paprika:Hosting:LocalPort", str(port),
                "--paprika:Storage:Provider", "filesystem", "--paprika:Operations:Mode", "local"]
        webroot = app.parent / "wwwroot"
        if webroot.is_dir():
            args += ["--webroot", str(webroot)]
        log = clean / "startup.log"
        with log.open("wb") as output:
            proc = subprocess.Popen(args, cwd=clean, env=env, stdin=subprocess.DEVNULL, stdout=output,
                                    stderr=subprocess.STDOUT, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        try:
            origin = f"http://127.0.0.1:{port}"
            deadline = time.monotonic() + timeout
            # The short free-port selection race is safe: only proceed when OUR process reports binding it.
            while True:
                listening = re.search(r"Now listening on: (\S+)", log.read_text("utf-8", errors="replace"))
                if listening:
                    require(listening[1] == origin, "This package did not bind the requested isolated loopback port.")
                    break
                require(proc.poll() is None, "Isolated Paprika failed to start or bind its own port.")
                require(time.monotonic() < deadline, "Timed out starting isolated Paprika.")
                time.sleep(.1)
            config = request(port, "/api/config")
            require(config["mode"] == "simulation" and config["ocrConfigured"] is False
                    and config["classifierConfigured"] is False and request(port, "/api/connectors/") == [],
                    "Expected Simulation with no providers or connectors.")
            catalog = request(port, "/api/workflows")
            require(not any(p["configured"] for p in catalog["classifierProviders"] if p["id"] != "local"),
                     "A classifier provider is configured.")
            require(not any(r["configured"] for r in catalog.get("pageReaders", [])),
                    "An optional page reader is configured.")
            choices = [e for e in catalog["entries"] if e["kind"] == "workflow" and e["id"] == marker["workflowId"]
                       and e["version"] == marker["workflowVersion"] and e["status"] == "published"]
            require(len(choices) == 1 and choices[0]["workflow"]["mode"] == "simulation" and
                    not choices[0]["workflow"].get("capabilities") and
                    choices[0]["workflow"].get("pageReader") is None,
                    "Select a published Simulation workflow with the default page reader and no optional execution or delivery capabilities.")
            require(proc.poll() is None, "Isolated Paprika stopped.")
            yield port
        finally:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()


def upload(port, files, marker):
    boundary = uuid.uuid4().hex
    prefix = f"--{boundary}\r\nContent-Disposition: form-data; ".encode()
    parts = []
    for name in ("workflowId", "workflowVersion"):
        parts.extend((prefix, f'name="{name}"\r\n\r\n{marker[name]}\r\n'.encode()))
    for name, raw in files:
        parts.extend((prefix, f'name="files"; filename="{name}"\r\nContent-Type: application/octet-stream\r\n\r\n'
                      .encode("utf-8"), raw, b"\r\n"))
    parts.append(f"--{boundary}--\r\n".encode())
    return request(port, "/api/packets", b"".join(parts), {"X-paprika": "1", "Idempotency-Key": marker["key"],
                   "Content-Type": "multipart/form-data; boundary=" + boundary})


def envelope(text, rows):
    return {"sha256": sha(text.encode("utf-8")), "packetJson": text, "referenceJson": rows}


def collect(root, marker, attachments, receipt=None):
    """The only storage-dependent adapter. All evidence comes from one SQLite snapshot."""
    db_path = root / "data" / "jobs.sqlite"
    require(db_path.is_file(), "Missing sandbox database.")
    initial = root / FROZEN
    try:
        with contextlib.closing(sqlite3.connect(db_path.as_uri() + "?mode=ro", uri=True, timeout=5)) as db:
            db.execute("BEGIN")
            row = db.execute("SELECT packet_id FROM intake_keys WHERE key=?", (marker["key"],)).fetchone()
            require(row and (receipt is None or row[0] == receipt["id"]), "Intake receipt packet ID mismatch.")
            pid = row[0]
            frozen = db.execute("SELECT json FROM artifacts WHERE packet_id=? AND name GLOB 'predicted-*'",
                                (pid,)).fetchall()
            require(len(frozen) == 1, "Missing or non-unique immutable prediction artifact.")
            raw = frozen[0][0]
            def references(revision):
                rows = db.execute("SELECT document_id,json FROM reference_results WHERE packet_id=? AND revision=? "
                                  "ORDER BY document_id", (pid, revision))
                result = []
                for document_id, text in rows:
                    require(json.loads(text)["documentId"] == document_id, "Reference row disagrees with its document key.")
                    result.append(text)
                return result
            current_row = db.execute("SELECT json FROM packets WHERE id=?", (pid,)).fetchone()
            require(current_row, "Missing current packet.")
            current = json.loads(current_row[0])
            if initial.exists():
                capture = read_json(initial)
                read_capture(capture, attachments)
                require(capture["prediction"]["packetJson"] == raw and capture["intake"]["packetId"] == pid
                        and capture["intake"]["key"] == marker["key"] and capture["review"] is None,
                        "Immutable prediction differs from the initial capture.")
            else:
                require(receipt and current["revision"] == 1 and current["status"] == "review",
                        "Missing original pre-review capture; cannot reconstruct initial reference evidence.")
                intake = {k: marker[k] for k in ("workflowId", "workflowVersion", "key")}
                capture = {"schema": CAPTURE, "intake": {**intake, "packetId": pid, "workflowSha256": receipt["workflowSha256"]},
                           "prediction": envelope(raw, references(1)), "review": None}
                capture["captureSha256"] = capture_digest(capture)
                read_capture(capture, attachments)
                write_new(initial, capture)
            # Choose the latest actual review save, not a later extraction/automation revision.
            if current["revision"] > 1:
                revisions = db.execute("SELECT json FROM revisions WHERE packet_id=? AND revision>1 "
                                       "ORDER BY revision DESC", (pid,))
                for (text,) in chain([current_row], revisions):
                    packet = json.loads(text)
                    rev = packet["revision"]
                    if any(a["revision"] == rev and a["action"] in HUMAN_ACTIONS for a in packet["audit"]):
                        capture["review"] = envelope(text, references(rev))
                        capture["captureSha256"] = capture_digest(capture)
                        break
            return capture
    except sqlite3.DatabaseError as exc:
        raise ValueError("Unreadable or unsupported sandbox evidence storage.") from exc


def submit(root, app, attachments, files, workflow, version, timeout):
    identity = dict(workflowId=workflow, workflowVersion=version, key=intake_key(attachments, workflow, version))
    marker = sandbox_marker(root, app, identity)
    with host(root, app, marker, timeout) as port:
        packet = upload(port, files, marker)
        pid = packet["id"]
        deadline = time.monotonic() + timeout
        while packet["status"] in ("queued", "processing"):
            remaining = deadline - time.monotonic()
            require(remaining > 0, "Timed out waiting for processing. Retry with the same sandbox.")
            packet = request(port, f"/api/packets/{pid}", timeout=min(10, remaining))
            if packet["status"] in ("queued", "processing"):
                time.sleep(min(.2, remaining))
        require(packet["status"] in ("review", "approved"), f"Processing ended in {packet['status']}.")
        return collect(root, marker, attachments, packet)
