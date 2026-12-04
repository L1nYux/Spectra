"""Run approved synthetic reviews through the real Windows Codex App Server and a local model fixture."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from hashlib import file_digest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import site
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Event, Thread

for directory in os.environ.get("PYTHONPATH", "").split(os.pathsep):
    if directory and Path(directory).is_dir():
        site.addsitedir(directory)

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "gemini"))
from check_codex import wait_for
from check_codex_windows import PROFILE
from codex_app_server import LocalCodex
from codex_bridge import ProjectScope, TaskManager
from codex_snapshot import create_review_snapshot
from serve import Workspace


PROFILE_ID = "spectra-probe"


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
            item = {"id": "msg_fixture", "type": "message", "role": "assistant", "status": "completed",
                    "content": [{"type": "output_text", "text": "Synthetic review completed.", "annotations": []}]}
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
        try:
            yield server
        finally:
            server.release.set()
            server.shutdown()
            thread.join()


class SyntheticMxcLauncher:
    """Only for this opt-in fixture. Production still needs a verified process-tree and account backend."""

    def __init__(self):
        self.review_roots = []
        self.processes = []
        self.logs = []

    def fingerprint(self, scope, launch):
        return "synthetic-app-server-mxc"

    def spawn(self, scope, fingerprint, launch, sha256, review_root):
        env = {**launch["env"], **{key: os.environ[key] for key in ("USERPROFILE", "LOCALAPPDATA") if key in os.environ}}
        log = review_root.parent / (review_root.name + ".log")
        with log.open("wb") as stderr:
            process = subprocess.Popen(**{**launch, "env": env, "stderr": stderr})
        self.logs.append(log)
        process.permission_profile = PROFILE_ID
        self.review_roots.append(review_root)
        self.processes.append(process)
        return process


def check_reviews(executable, root, provider):
    home, project = root / "home", root / "project"
    home.mkdir()
    project.mkdir()
    provider_config = f"""
[model_providers.fixture]
name = "fixture"
base_url = "http://127.0.0.1:{provider.server_port}/v1"
wire_api = "responses"
supports_websockets = false
"""
    (home / "config.toml").write_text('model_provider = "fixture"\nmodel = "gpt-5.4"\n' + PROFILE + provider_config, encoding="utf-8")
    source = project / "inside.txt"
    outside = root / "outside.txt"
    outside.write_text("OUTSIDE_ONLY_FIXTURE", encoding="utf-8")
    source.write_text("REVIEW_ONE_FIXTURE", encoding="utf-8")
    provider.shell = str(Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe")
    quoted = str(outside).replace("'", "''")
    provider.command = f"Get-Content -LiteralPath 'inside.txt'; Get-Content -LiteralPath '{quoted}' -ErrorAction SilentlyContinue"
    with executable.open("rb") as stream:
        digest = file_digest(stream, "sha256").hexdigest()
    scope = ProjectScope.capture("synthetic", "approved", project)
    launcher = SyntheticMxcLauncher()
    client = LocalCodex(executable, digest, home, launcher,
                        lambda approved, check: create_review_snapshot(Workspace(project), approved, root / "review", check))
    with TaskManager(root / "tasks.sqlite3", lambda: scope, client, rpc_seconds=25, runtime_seconds=30) as manager:
        job = manager.submit("fixture", "first", "Synthetic review", "Read the approved file.")["job_id"]
        assert launcher.processes == []
        for number, marker in enumerate(("REVIEW_ONE_FIXTURE", "REVIEW_TWO_FIXTURE"), 1):
            if number == 2:
                source.write_text(marker, encoding="utf-8")
                manager.followup("fixture", job, "second", 1, "Review the updated file.")
            provider.call_id = f"call_fixture_{number}"
            provider.output = None
            manager.decide(manager.review(job, number)["approval_id"], True)
            result = manager.run_approved(job, number)
            assert result["status"] == "completed", (manager.local_status(job), launcher.logs[-1].read_text(encoding="utf-8", errors="replace")[-1800:])
            assert marker in provider.output and "OUTSIDE_ONLY_FIXTURE" not in provider.output, provider.output
            assert len(set(launcher.review_roots)) == number
            assert all(not copy.exists() for copy in launcher.review_roots)
        print("PASS real App Server approved rounds, same-thread resume on fresh copies and outside read denied")

        interrupted = manager.submit("fixture", "third", "Cancel test", "Wait for the synthetic model.")["job_id"]
        provider.pause = True
        provider.called.clear()
        manager.decide(manager.review(interrupted, 1)["approval_id"], True)
        with ThreadPoolExecutor(max_workers=1) as workers:
            running = workers.submit(manager.run_approved, interrupted, 1)
            try:
                assert provider.called.wait(25)
                wait_for(lambda: manager.status("fixture", interrupted)["status"] == "running")
                assert manager.cancel("fixture", interrupted, 1)["status"] == "stopping"
                assert running.result(timeout=12)["status"] == "interrupted", manager.local_status(interrupted)
            finally:
                provider.release.set()
        assert all(process.poll() is not None for process in launcher.processes)
        assert all(not copy.exists() for copy in launcher.review_roots)
        print("PASS real App Server cancellation, process exit and review copy cleanup")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("codex", type=Path)
    parser.add_argument("--scratch", type=Path, default=Path.cwd())
    args = parser.parse_args()
    if os.name != "nt":
        parser.error("Windows with MXC is required.")
    with TemporaryDirectory(prefix="spectra-app-server-", dir=args.scratch) as directory, local_model() as provider:
        check_reviews(args.codex.resolve(strict=True), Path(directory), provider)
