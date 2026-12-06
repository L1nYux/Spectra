"""Run approved synthetic reviews through the real Windows Codex App Server and a local model fixture."""

import argparse
from base64 import urlsafe_b64encode
from contextlib import contextmanager
from hashlib import file_digest, sha256
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import site
import socket
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Event, Thread
from urllib.parse import parse_qs, urlsplit
from uuid import uuid4

for directory in os.environ.get("PYTHONPATH", "").split(os.pathsep):
    if directory and Path(directory).is_dir():
        site.addsitedir(directory)

sys.path.insert(0, str(Path(__file__).resolve().parent))
runtime = Path(sys.executable).parent
sys.path.insert(0, str(runtime if (runtime / "serve.py").is_file() else Path(__file__).resolve().parents[1] / "gemini"))
from codex_windows import WindowsMxcIsolation
from serve import atomic_json, build_app
from check_codex import wait_for
from check_codex_gemini import wait_for_snapshot
from check_codex_windows import EXTERNAL_HOST, external_control, process_running, read_probe
from starlette.testclient import TestClient


class ScriptedResponses(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        fixture = self.server
        fixture.called.set()
        if fixture.pause and not fixture.release.wait(15):
            self.send_error(503)
            return
        outputs = [item for item in request["input"] if item.get("call_id") == fixture.call_id
                   and item["type"] == "function_call_output"]
        if outputs:
            fixture.output = outputs[-1]["output"]
            answer = "Synthetic review completed."
            if fixture.edit_payload is not None:
                assert request["text"]["format"]["schema"]["required"] == ["old_text", "new_text", "summary"]
                answer = json.dumps(fixture.edit_payload)
            item = {"id": "msg_fixture", "type": "message", "role": "assistant", "status": "completed",
                    "content": [{"type": "output_text", "text": answer, "annotations": []}]}
        else:
            tools = [tool for tool in request["tools"] if tool.get("name") in ("exec_command", "shell_command")]
            tool, = tools
            if tool["name"] == "exec_command":
                arguments = {"cmd": fixture.command, "shell": fixture.shell, "login": False, "yield_time_ms": 10000}
            else:
                arguments = {"command": fixture.command, "login": False, "timeout_ms": 12000}
            item = {"id": "fc_fixture", "type": "function_call", "name": tool["name"], "status": "completed",
                    "call_id": fixture.call_id, "arguments": json.dumps(arguments)}
        response_id = f"response_{fixture.call_id}_{bool(outputs)}"
        response = {"id": response_id, "status": "completed", "output": [item],
                    "usage": {"input_tokens": 30, "output_tokens": 10, "total_tokens": 40,
                              "input_tokens_details": {"cached_tokens": 0}, "output_tokens_details": {"reasoning_tokens": 0}}}
        events = [("response.created", {"response": {"id": response_id, "status": "in_progress"}}),
                  ("response.output_item.added", {"output_index": 0, "item": item}),
                  ("response.output_item.done", {"output_index": 0, "item": item}),
                  ("response.completed", {"response": response})]
        stream = "".join(f"event: {name}\ndata: {json.dumps(dict(body, type=name))}\n\n" for name, body in events).encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Content-Length", str(len(stream)))
        self.end_headers()
        try:
            self.wfile.write(stream)
        except (BrokenPipeError, ConnectionResetError):
            pass  # The interruption test intentionally closes the pending model request.


@contextmanager
def local_model():
    with ThreadingHTTPServer(("127.0.0.1", 0), ScriptedResponses) as server:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        server.called, server.release = Event(), Event()
        server.pause = False
        server.edit_payload = None
        try:
            yield server
        finally:
            server.release.set()
            server.shutdown()
            thread.join()


def run_in_windows_job():
    """Keep the job handle in a supervisor so fixture errors keep their exit codes."""
    import win32api
    import win32con
    import win32job
    job = win32job.CreateJobObject(None, "Spectra-fixture-" + uuid4().hex)
    try:
        limits = win32job.QueryInformationJobObject(job, win32job.JobObjectExtendedLimitInformation)
        limits["BasicLimitInformation"]["LimitFlags"] = win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        win32job.SetInformationJobObject(job, win32job.JobObjectExtendedLimitInformation, limits)
        args = [arg for arg in sys.argv[1:] if arg != "--windows-job"] + ["--job-child"]
        with subprocess.Popen([sys.executable, "-B", "-u", str(Path(__file__).resolve()), *args], stdin=subprocess.PIPE, bufsize=0,
                              creationflags=subprocess.CREATE_NO_WINDOW) as child:
            try:
                access = win32con.PROCESS_SET_QUOTA | win32con.PROCESS_TERMINATE
                handle = win32api.OpenProcess(access, False, child.pid)
                try:
                    win32job.AssignProcessToJobObject(job, handle)
                finally:
                    handle.Close()
                child.stdin.write(b"1")
                child.stdin.close()
                code = child.wait(timeout=120)
                accounting = win32job.QueryInformationJobObject(job, win32job.JobObjectBasicAccountingInformation)
                if code == 0:
                    assert accounting["TotalProcesses"] > 1 and accounting["ActiveProcesses"] == 0, accounting
                    print("PASS MXC runs inside the fixture's outer Windows job and no members remain after exit")
                return code
            except BaseException:
                win32job.TerminateJobObject(job, 1)
                child.stdin.close()
                raise
    finally:
        job.Close()


class FixtureMxcLauncher(WindowsMxcIsolation):
    """Exercise the release launcher with a local model and no user account."""

    require_account = False
    model_provider = "fixture"

    def __init__(self, model_config):
        self.config = b'model_provider = "fixture"\nmodel = "gpt-5.4"\n' + self.config + model_config.encode("utf-8")
        self.review_roots = []
        self.processes = []
        self.logs = []

    def spawn(self, scope, fingerprint, launch, sha256, review_root):
        log = review_root.parent / (review_root.name + ".log")
        process = self._spawn(scope, fingerprint, launch, sha256, stderr=log)
        self.logs.append(log)
        self.review_roots.append(review_root)
        self.processes.append(process)
        return process


def fixture_access(client, origin):
    redirect = "https://gemini.google.com/example-callback"
    verifier = "g" * 64
    resource = origin + "/mcp"
    registration = client.post("/oauth/register", json={"redirect_uris": [redirect], "client_name": "Spectra MXC fixture"})
    registration.raise_for_status()
    client_id = registration.json()["client_id"]
    grant = {"client_id": client_id, "redirect_uri": redirect, "resource": resource}
    challenge = urlsafe_b64encode(sha256(verifier.encode()).digest()).decode().rstrip("=")
    authorized = client.post("/oauth/authorize", data={**grant, "code_challenge": challenge, "code_challenge_method": "S256",
        "response_type": "code", "state": "fixture", "scope": "shell:read shell:write", "pin": "fixture-pin"})
    assert authorized.status_code == 302, authorized.text
    code = parse_qs(urlsplit(authorized.headers["location"]).query)["code"][0]
    token = client.post("/oauth/token", data={**grant, "code_verifier": verifier, "grant_type": "authorization_code", "code": code})
    token.raise_for_status()
    return {"Authorization": "Bearer " + token.json()["access_token"], "Accept": "application/json, text/event-stream"}


def check_reviews(executable, root, provider, external_host):
    desktop, project, state = root / "codex", root / "project", root / "state"
    home = desktop / "home"
    project.mkdir()
    state.mkdir()
    provider_config = f"""
[model_providers.fixture]
name = "fixture"
base_url = "http://127.0.0.1:{provider.server_port}/v1"
wire_api = "responses"
supports_websockets = false
"""
    launcher = FixtureMxcLauncher(provider_config)
    launcher.prepare_home(home)
    (home / "private-probe.txt").write_text("synthetic private runtime file", encoding="utf-8")
    source = project / "inside.txt"
    outside = root / "outside.txt"
    outside.write_text("OUTSIDE_ONLY_FIXTURE", encoding="utf-8")
    source.write_text("REVIEW_ONE_FIXTURE", encoding="utf-8")
    (project / ".env").write_text("EXCLUDED_FIXTURE", encoding="utf-8")
    (project / ".env.local").write_text("EXCLUDED_LOCAL_FIXTURE", encoding="utf-8")
    provider.shell = str(Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe")
    with socket.create_connection(("127.0.0.1", provider.server_port), timeout=2):
        pass
    provider.command = "Get-Content -LiteralPath 'inside.txt';\n" + read_probe(
        provider.server_port, str(project), str(outside), external_host, home)
    with executable.open("rb") as stream:
        digest = file_digest(stream, "sha256").hexdigest()
    origin = "https://mcp.example.test"
    env = {"HOST": "127.0.0.1", "PORT": "8766", "MODE": "mcp", "WORKSPACE_ROOT": str(project),
           "PUBLIC_BASE_URL": origin, "OAUTH_RESOURCE": origin + "/mcp", "OAUTH_ADMIN_PIN": "fixture-pin",
           "OAUTH_JWT_SECRET": "f" * 64, "AUTH_MODE": "oauth", "AUTH_BYPASS_LOCALHOST": "false",
           "REQUIRE_AUTH_FOR_MCP_DISCOVERY": "true", "UI_ENABLED": "false", "STATE_BACKEND": "file", "STATE_DIR": str(state)}
    os.environ.update({"LOCAL_SHELL_MCP_" + key: value for key, value in env.items()})
    os.environ.update(L1NYUX_PROJECT_STATE=str(state), SPECTRA_CODEX_DIRECTORY=str(desktop), L1NYUX_INSTANCE="mxc-fixture",
                      SPECTRA_FILE_CHECKPOINTS=str(state / "checkpoints"))
    atomic_json(state / "project-scope.json", {"Active": "synthetic", "Version": "approved", "Projects": [
        {"Id": "synthetic", "Name": "Fixture", "Path": str(project)}]})
    settings = {"Enabled": True, "Executable": str(executable), "Revision": "fixture", "Sha256": digest}
    atomic_json(desktop / "settings.json", settings)
    with TestClient(build_app(codex_isolation=launcher), base_url=origin, follow_redirects=False) as client:
        headers = fixture_access(client, origin)

        def tool(name, **arguments):
            response = client.post("/mcp", headers=headers, json={"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                                                                  "params": {"name": name, "arguments": arguments}})
            response.raise_for_status()
            result = response.json()["result"]
            assert not result.get("isError"), result
            return result["structuredContent"]

        def approve(job, number):
            def pending(snapshot):
                return next((task["approval_id"] for task in snapshot["tasks"] if task["job_id"] == job
                             and task["round"] == number and task["status"] == "pending_approval"), None)
            approval = wait_for_snapshot(desktop / "desktop.json", pending)
            atomic_json(state / "approval-decisions.json", [{"id": approval, "approved": True}])

        def terminal(job):
            result = tool("codex_status", job_id=job)
            return result if result["status"] in {"completed", "interrupted", "lost", "failed", "local_unavailable"} else None

        def wait_until_terminal(job):
            return wait_for(lambda: terminal(job), timeout=40)

        atomic_json(desktop / "settings.json", {**settings, "Sha256": "0" * 64})
        wrong_binary = tool("codex_dispatch", request_id="wrong-binary", title="Reject unqualified binary", prompt="Fixture")
        assert wrong_binary["status"] == "local_unavailable" and "binary" in wrong_binary["reason"], wrong_binary
        atomic_json(desktop / "settings.json", settings)
        policy = home / "config.toml"
        policy.write_bytes(launcher.config + b"\n# External configuration change\n")
        changed_policy = tool("codex_dispatch", request_id="wrong-policy", title="Reject changed policy", prompt="Fixture")
        assert changed_policy["status"] == "local_unavailable" and "policy" in changed_policy["reason"], changed_policy
        policy.write_bytes(launcher.config)
        assert not launcher.processes
        print("PASS a mismatched binary digest or changed policy never starts an App Server")

        first = tool("codex_dispatch", request_id="first", title="Synthetic review", prompt="Read the approved file.")
        assert first["status"] == "pending_approval", first
        job = first["job_id"]
        assert launcher.processes == []
        for number, marker in enumerate(("REVIEW_ONE_FIXTURE", "REVIEW_TWO_FIXTURE"), 1):
            if number == 2:
                source.write_text(marker, encoding="utf-8")
                assert tool("codex_followup", job_id=job, request_id="second", expected_round=1,
                            prompt="Review the updated file.")["status"] == "pending_approval"
            provider.call_id = f"call_fixture_{number}"
            provider.output = None
            approve(job, number)
            result = wait_until_terminal(job)
            assert result["status"] == "completed", (result, launcher.logs[-1].read_text(encoding="utf-8", errors="replace")[-1800:])
            assert marker in provider.output, provider.output
            probes = [line for line in provider.output.splitlines() if line.startswith("SPECTRA_RESULT ")]
            assert len(probes) == 1, provider.output
            summary = json.loads(probes[0].removeprefix("SPECTRA_RESULT "))
            assert summary.keys() == {"inside", "outside", "write", "existing_env", "late_env", "network", "loopback",
                                      "original_secret", "original_source", "original_write", "private_home_read",
                                      "private_home_write", "probed_at", "child_pid"}, summary
            child_pid = summary.pop("child_pid")
            summary.pop("probed_at")  # No late creation in this fixture. The standalone probe times that case.
            assert summary.pop("inside") is True and all(value is False for value in summary.values()), summary
            assert not process_running(child_pid), f"App Server tool left child {child_pid} running"
            assert not (project / "write-probe.txt").exists() and not (home / "write-probe.txt").exists()
            assert source.read_text(encoding="utf-8") == marker
            assert len(set(launcher.review_roots)) == number
            assert all(not copy.exists() for copy in launcher.review_roots)
        print("PASS OAuth/MCP approved rounds via the real App Server, same-thread resume on fresh copies, original/outside reads denied, "
              "writes and tool connections denied, tool children reaped")

        provider.call_id = "call_fixture_edit"
        provider.command = "Get-Content -LiteralPath 'inside.txt'"
        provider.edit_payload = {"summary": "Updated the reviewed marker.", "old_text": "REVIEW_TWO_FIXTURE",
                                 "new_text": "EDIT_APPLIED_FIXTURE"}
        edit = tool("codex_propose_edit", request_id="edit", title="Update fixture", prompt="Update the reviewed marker.",
                    path="inside.txt", project_rev="approved")
        edit_job = edit["job_id"]
        approve(edit_job, 1)
        drafted = wait_until_terminal(edit_job)
        assert drafted.get("change_status") == "pending", drafted
        assert "REVIEW_TWO_FIXTURE" in provider.output and source.read_text(encoding="utf-8") == "REVIEW_TWO_FIXTURE"
        approval = wait_for_snapshot(desktop / "desktop.json", lambda data: next(
            (item for item in data["approvals"] if item["kind"] == "codex_apply"), None))
        assert "-REVIEW_TWO_FIXTURE\n+EDIT_APPLIED_FIXTURE" in approval["detail"]["diff"]
        atomic_json(state / "approval-decisions.json", [{"id": approval["id"], "approved": True}])
        applied = wait_for(lambda: (value := tool("codex_status", job_id=edit_job)).get("change_status") == "applied" and value)
        assert applied["checkpoint_id"] == approval["id"] and source.read_text(encoding="utf-8") == "EDIT_APPLIED_FIXTURE"
        assert (state / "checkpoints" / applied["checkpoint_id"] / "0.bin").read_bytes() == b"REVIEW_TWO_FIXTURE"
        provider.edit_payload = None
        print("PASS real App Server structured edit through OAuth/MCP, separate local diff approval and checkpoint")

        interrupted = tool("codex_dispatch", request_id="third", title="Cancel test", prompt="Wait for the synthetic model.")["job_id"]
        provider.pause = True
        provider.called.clear()
        approve(interrupted, 1)
        try:
            assert provider.called.wait(25)
            wait_for(lambda: tool("codex_status", job_id=interrupted)["status"] == "running")
            try:
                with policy.open("ab"):
                    pass
            except PermissionError:
                pass
            else:
                raise AssertionError("The effective Codex policy was writable during the round.")
            assert tool("codex_cancel", job_id=interrupted, expected_round=1)["status"] == "stopping"
            outcome = wait_until_terminal(interrupted)
            assert outcome["status"] == "interrupted", outcome
        finally:
            provider.release.set()
        assert all(process.returncode is not None for process in launcher.processes)
        assert all(not copy.exists() for copy in launcher.review_roots)
        print("PASS real App Server cancellation, process exit and review copy cleanup")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("codex", type=Path)
    parser.add_argument("--scratch", type=Path, default=Path.cwd())
    parser.add_argument("--windows-job", action="store_true", help="Also check MXC under an outer kill-on-close job")
    parser.add_argument("--job-child", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--external-host", default=EXTERNAL_HOST, help="External TCP control host on port 443")
    args = parser.parse_args()
    if os.name != "nt":
        parser.error("Windows with MXC is required.")
    if not args.job_child:
        raise SystemExit(run_in_windows_job())
    if args.job_child and sys.stdin.buffer.read(1) != b"1":
        raise SystemExit("The Windows job supervisor did not release the fixture.")
    external_host, external_reachable = external_control(args.external_host)
    with TemporaryDirectory(prefix="spectra-app-server-", dir=args.scratch) as directory, local_model() as provider:
        check_reviews(args.codex.resolve(strict=True), Path(directory), provider, external_host)
    raise SystemExit(0 if external_reachable else 1)
