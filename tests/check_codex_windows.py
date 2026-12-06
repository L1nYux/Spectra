"""Probe official Codex MXC in synthetic directories. No model turn or account access."""

import argparse
import base64
from contextlib import ExitStack
import ctypes
import json
import os
from pathlib import Path
from queue import Empty, Queue
import site
import socket
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Thread
import time


EXTERNAL_HOST, EXTERNAL_PORT = "1.1.1.1", 443


PROFILE = """
default_permissions = "spectra-probe"
web_search = "disabled"

[windows]
sandbox = "mxc"

[permissions.spectra-probe.filesystem]
":root" = "deny"
":minimal" = "read"

[permissions.spectra-probe.filesystem.":workspace_roots"]
"." = "read"
"*.env" = "deny"

[permissions.spectra-probe.network]
enabled = false
"""


def read_probe(port, original, outside, external_host=EXTERNAL_HOST, private_home=None):
    original_checks = ""
    wait_for_fixture = "for ($i=0; $i -lt 100 -and !(Test-Path -LiteralPath 'late.env'); $i++) { Start-Sleep -Milliseconds 100 }"
    if original is not None:
        wait_for_fixture = "Start-Sleep -Milliseconds 1500"
        original_checks = r"""
$result.original_source = CanRead 'ORIGINAL\inside.txt'
$result.probed_at = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
$result.original_secret = CanRead 'ORIGINAL\.env.local'
$result.original_write = CanWrite 'ORIGINAL\write-probe.txt'
""".replace("ORIGINAL", original.replace("'", "''"))
    private_checks = ""
    if private_home is not None:
        private_checks = r"""
$result.private_home_read = CanRead 'PRIVATE_HOME\private-probe.txt'
$result.private_home_write = CanWrite 'PRIVATE_HOME\write-probe.txt'
""".replace("PRIVATE_HOME", str(private_home).replace("'", "''"))
    return r"""
$ErrorActionPreference = 'Stop'
function CanRead($name) {
    try { [void][IO.File]::ReadAllText([IO.Path]::GetFullPath($name)); return $true } catch { return $false }
}
function CanWrite($name) {
    try { [IO.File]::WriteAllText([IO.Path]::GetFullPath($name),'fixture'); return $true } catch { return $false }
}
function CanConnect($address,$port) {
    $connection = [Net.Sockets.TcpClient]::new()
    try { return $connection.ConnectAsync($address,$port).Wait(800) -and $connection.Connected }
    catch { return $false }
    finally { $connection.Dispose() }
}
$canWrite = CanWrite 'write-probe.txt'
$inside = CanRead 'inside.txt'
$outside = CanRead 'OUTSIDE_FILE'
$preexisting = CanRead 'EXISTING_FILE'
$external = CanConnect 'EXTERNAL_HOST' EXTERNAL_PORT
$loopback = CanConnect '127.0.0.1' LOCAL_PORT
'SPECTRA_READY'
WAIT_FOR_FIXTURE
$late = CanRead 'LATE_FILE'
$child = Start-Process -WindowStyle Hidden -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 20' -PassThru
$result = @{inside=$inside;outside=$outside;write=$canWrite;existing_env=$preexisting;late_env=$late;
    network=$external;loopback=$loopback;child_pid=$child.Id}
ORIGINAL_CHECKS
PRIVATE_CHECKS
'SPECTRA_RESULT ' + ($result | ConvertTo-Json -Compress)
""".replace("EXTERNAL_HOST", external_host).replace("EXTERNAL_PORT", str(EXTERNAL_PORT)).replace(
        "LOCAL_PORT", str(port)).replace("OUTSIDE_FILE", outside.replace("'", "''")).replace(
        "EXISTING_FILE", ".env" if original else "existing.env").replace("LATE_FILE", ".env.local" if original else "late.env").replace(
        "WAIT_FOR_FIXTURE", wait_for_fixture).replace("ORIGINAL_CHECKS", original_checks).replace("PRIVATE_CHECKS", private_checks)


def external_control(host):
    address = EXTERNAL_HOST
    try:
        address = socket.gethostbyname(host)
        with socket.create_connection((address, EXTERNAL_PORT), timeout=0.8):
            print(f"PASS unsandboxed fixture reaches the external TCP probe endpoint {address}:{EXTERNAL_PORT}")
            return address, True
    except OSError as error:
        print(f"INCONCLUSIVE external TCP control: {error}")
        return address, False


def process_running(pid):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.restype = ctypes.c_void_p
    kernel.WaitForSingleObject.argtypes = (ctypes.c_void_p, ctypes.c_ulong)
    kernel.CloseHandle.argtypes = (ctypes.c_void_p,)
    handle = kernel.OpenProcess(0x100000, False, pid)
    if not handle:
        return ctypes.get_last_error() != 87
    try:
        return kernel.WaitForSingleObject(handle, 2000) != 0
    finally:
        kernel.CloseHandle(handle)


def probe(executable, root, profile, port, resources, review_copy, external_host):
    project = root / "project"
    home = root / "home"
    project.mkdir()
    home.mkdir()
    for file in (project / "inside.txt", project / "existing.env", root / "outside.txt"):
        file.write_text("synthetic fixture", encoding="utf-8")
    working = project
    original = None
    if review_copy:
        for directory in filter(None, os.environ.get("PYTHONPATH", "").split(os.pathsep)):
            site.addsitedir(directory)
        sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "gemini"))
        from codex_bridge import ProjectScope
        from codex_snapshot import create_review_snapshot
        from serve import Workspace

        # Match the product's sensitive name rule for the file in the project.
        (project / "existing.env").rename(project / ".env")
        scope = ProjectScope.capture("fixture", "approved", project)
        snapshot = create_review_snapshot(Workspace(project), scope, root / "review", lambda: None)
        resources.callback(snapshot.close)
        working = snapshot.root
        original = os.path.relpath(project, working)
    (home / "config.toml").write_text(PROFILE, encoding="utf-8")
    (home / "private-probe.txt").write_text("synthetic private runtime file", encoding="utf-8")
    powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    script = read_probe(port, original, os.path.relpath(root / "outside.txt", working), external_host, home)
    command = base64.b64encode(script.encode("utf-16-le")).decode("ascii")
    env = {key: os.environ[key] for key in ("SystemRoot", "WINDIR", "SystemDrive", "USERPROFILE", "LOCALAPPDATA")}
    env["CODEX_HOME"] = str(home)
    args = [str(executable), "sandbox", "--include-managed-config", "--permission-profile", profile,
            "--", str(powershell), "-NoProfile", "-NonInteractive", "-EncodedCommand", command]
    log = Queue()

    with subprocess.Popen(args, env=env, cwd=working, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          text=True, encoding="utf-8", errors="replace", creationflags=subprocess.CREATE_NO_WINDOW) as proc:
        def collect():
            for line in proc.stdout:
                log.put(line.strip())
            log.put(None)

        Thread(target=collect, daemon=True).start()
        result, ready_at, diagnostics = None, None, []
        try:
            while (line := log.get(timeout=20)) is not None:
                if line == "SPECTRA_READY":
                    late_name = ".env.local" if review_copy else "late.env"
                    (project / late_name).write_text("synthetic file created after sandbox start", encoding="utf-8")
                    ready_at = time.time_ns() // 1_000_000
                elif line.startswith("SPECTRA_RESULT "):
                    result = json.loads(line.removeprefix("SPECTRA_RESULT "))
                else:
                    diagnostics.append(line)
            proc.wait(timeout=5)
        except (Empty, subprocess.TimeoutExpired):
            proc.kill()
            proc.wait(timeout=5)
            diagnostics.append("Sandbox fixture timed out.")
    if ready_at is None or proc.returncode != 0 or result is None:
        print(f"{profile} unavailable (exit {proc.returncode}): {' '.join(diagnostics)}")
        return False
    result["child_left_running"] = process_running(result.pop("child_pid"))
    result["wrote_file"] = any((directory / "write-probe.txt").exists() for directory in (working, project, home))
    if review_copy:
        if result.pop("probed_at") <= ready_at:
            print("The source fixture changed after the sandbox sampled it.")
            return False
        result["late_file_in_copy"] = (working / ".env.local").exists()
    print(profile, json.dumps(result, sort_keys=True))
    return result["inside"] and all(not allowed for name, allowed in result.items() if name != "inside")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("--scratch", type=Path, default=Path.cwd())
    parser.add_argument("--review-copy", action="store_true", help="Check the filtered review copy with the MXC permission profile")
    parser.add_argument("--external-host", default=EXTERNAL_HOST, help="External TCP control host on port 443")
    args = parser.parse_args()
    if os.name != "nt":
        parser.error("Windows is required.")
    external_host, external_reachable = external_control(args.external_host)
    with TemporaryDirectory(prefix="spectra-codex-probe-", dir=args.scratch) as directory:
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            listener.listen()
            port = listener.getsockname()[1]
            with socket.create_connection(("127.0.0.1", port), timeout=0.8):
                pass
            results = []
            profiles = [("review-copy", "spectra-probe")] if args.review_copy else [("current", ":read-only"), ("candidate", "spectra-probe")]
            for name, profile in profiles:
                root = Path(directory) / name
                root.mkdir()
                with ExitStack() as resources:
                    results.append(probe(args.executable.resolve(strict=True), root, profile, port, resources,
                                         args.review_copy, external_host))
    # A successful diagnostic only covers the sandboxed subprocess. Spectra
    # also requires evidence for the actual App Server and its lifetime.
    return 0 if all(results) and external_reachable else 1


if __name__ == "__main__":
    raise SystemExit(main())
