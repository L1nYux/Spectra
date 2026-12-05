"""Real Gemini MCP handlers, OAuth verification, desktop files and JSONL child processes."""

import asyncio
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from hashlib import sha256
import json
import os
from pathlib import Path
import site
import sys
from tempfile import TemporaryDirectory
from unittest.mock import Mock, patch

for directory in os.environ.get("PYTHONPATH", "").split(os.pathsep):
    if directory:
        site.addsitedir(directory)

from check_codex import SubprocessIsolation, THREAD_ID, wait_for
from local_shell_mcp import auth, oauth
from mcp.server.fastmcp import FastMCP
from starlette.requests import Request
from codex_gemini import NO_BACKEND, bounded_summary
import serve


ORIGIN = "https://mcp.example.test"
RESOURCE = ORIGIN + "/mcp"


def wait_for_snapshot(snapshot, check, timeout=8):
    last_read_error = None

    def lookup():
        nonlocal last_read_error
        try:
            text = snapshot.read_text(encoding="utf-8")
        except (FileNotFoundError, PermissionError) as error:
            # Windows may briefly deny reads while the publisher replaces the file.
            last_read_error = error
            return None
        last_read_error = None
        return check(json.loads(text))

    try:
        return wait_for(lookup, timeout=timeout)
    except AssertionError:
        if last_read_error is not None:
            raise AssertionError(f"Could not read desktop snapshot: {snapshot}") from last_read_error
        raise


def verify_snapshot_polling():
    snapshot = Mock()
    snapshot.read_text.side_effect = [FileNotFoundError(), PermissionError(), '{"ready": false}', '{"ready": true}']
    assert wait_for_snapshot(snapshot, lambda data: data["ready"])
    assert snapshot.read_text.call_count == 4

    snapshot.read_text.side_effect = PermissionError("persistent denial")
    try:
        wait_for_snapshot(snapshot, lambda data: True, timeout=0.03)
    except AssertionError as error:
        assert isinstance(error.__cause__, PermissionError)
    else:
        raise AssertionError("Persistent snapshot denial did not time out.")

    snapshot.read_text.side_effect = None
    snapshot.read_text.return_value = "invalid JSON"
    try:
        wait_for_snapshot(snapshot, lambda data: True)
    except json.JSONDecodeError:
        pass
    else:
        raise AssertionError("Malformed snapshot JSON was ignored.")
    print("PASS snapshot polling retries transient file errors, bounds persistent denial and rejects malformed JSON")


def verify(root):
    project, alternate, desktop, state = [root / name for name in ("project", "other", "codex", "state")]
    for directory in (project, alternate, desktop / "home", state):
        directory.mkdir(parents=True)
    (project / "main.py").write_text("first version", encoding="utf-8")
    scope_file, settings_file = state / "project-scope.json", desktop / "settings.json"
    decisions, snapshot = state / "approval-decisions.json", desktop / "desktop.json"

    def scope(selected="one", revision="v1", path=project):
        serve.atomic_json(scope_file, {"Active": selected, "Version": revision, "Projects": [
            {"Id": "one", "Name": "Fixture", "Path": str(path)},
            {"Id": "two", "Name": "Other", "Path": str(alternate)},
        ]})

    binary = root / "codex.exe"
    binary.write_bytes(b"fixture")

    def settings(enabled=True, revision="s1", executable=binary):
        serve.atomic_json(settings_file, {"Enabled": enabled, "Executable": str(executable), "Revision": revision,
                                         "Sha256": sha256(b"fixture").hexdigest()})

    scope()
    env = {"HOST": "127.0.0.1", "PORT": "8766", "MODE": "mcp", "WORKSPACE_ROOT": str(project),
           "PUBLIC_BASE_URL": ORIGIN, "OAUTH_RESOURCE": RESOURCE, "OAUTH_ADMIN_PIN": "fixture-pin",
           "OAUTH_JWT_SECRET": "f" * 64, "AUTH_MODE": "oauth", "AUTH_BYPASS_LOCALHOST": "false",
           "REQUIRE_AUTH_FOR_MCP_DISCOVERY": "true", "UI_ENABLED": "false", "STATE_BACKEND": "file",
           "STATE_DIR": str(state), "AUDIT_LOG_PATH": str(state / "audit.jsonl")}
    os.environ.update({"LOCAL_SHELL_MCP_" + key: value for key, value in env.items()})
    os.environ.update({"L1NYUX_PROJECT_STATE": str(state), "SPECTRA_CODEX_DIRECTORY": str(desktop), "L1NYUX_INSTANCE": "fixture"})

    def registered(isolation=None):
        handlers, annotations = {}, {}
        original = FastMCP.tool

        def capture(self, *args, **kwargs):
            register = original(self, *args, **kwargs)

            def decorate(function):
                handlers[function.__name__] = function
                annotations[function.__name__] = kwargs.get("annotations")
                return register(function)
            return decorate

        with patch.object(FastMCP, "tool", capture):
            app = serve.build_app(codex_isolation=isolation)
        assert annotations["codex_status"].readOnlyHint and not annotations["codex_dispatch"].readOnlyHint
        assert annotations["codex_cancel"].idempotentHint and not annotations["codex_followup"].readOnlyHint
        return app, handlers

    def principal(subject="local-user", client="client-one", scopes="shell:read shell:write"):
        bearer = oauth.issue_access_token(client_id=client, scope=scopes, resource=RESOURCE, subject=subject)
        request = Request({"type": "http", "method": "POST", "scheme": "https", "path": "/mcp",
                           "headers": [(b"host", b"mcp.example.test"), (b"authorization", ("Bearer " + bearer).encode())]})
        return auth._verify_oauth(request, serve.get_settings())

    @contextmanager
    def authenticated(user):
        token = auth._CURRENT_PRINCIPAL.set(user)
        try:
            yield
        finally:
            auth._CURRENT_PRINCIPAL.reset(token)

    def must_fail(call, message=None, http_status=None):
        try:
            call()
        except Exception as error:
            if message is not None:
                assert message in str(error), str(error)
            if http_status is not None:
                assert getattr(error, "status_code", None) == http_status
            return str(error)
        raise AssertionError("An invalid Codex call succeeded.")

    def approval(job, number=1):
        def lookup(data):
            for item in data["approvals"]:
                match = next((t for t in data["tasks"] if t["job_id"] == job and t["round"] == number), None)
                if match and item["id"] == match["approval_id"]:
                    return item
        return wait_for_snapshot(snapshot, lookup)

    def decide(id, approved=True):
        serve.atomic_json(decisions, [{"id": id, "approved": approved}])

    async def checks():
        app, tools = registered()
        with authenticated(principal()):
            async with app.router.lifespan_context(app):
                assert "disabled" in tools["codex_dispatch"]("disabled", "Review", "Review project")["reason"]
                settings(executable=root / "missing" / "codex.exe")
                assert "codex.exe" in tools["codex_dispatch"]("missing", "Review", "Review project")["reason"]
                settings()
                unavailable = tools["codex_dispatch"]("unavailable", "Review", "Review project")
                assert unavailable["status"] == "local_unavailable" and unavailable["reason"] == NO_BACKEND, unavailable
                assert tools["codex_status"](unavailable["job_id"])["reason"] == NO_BACKEND
        print("PASS disabled, missing executable and unverified production isolation")

        fixture = SubprocessIsolation(root, "early")
        app, tools = registered(fixture)
        dispatch, status, follow, cancel, poll = (tools[name] for name in (
            "codex_dispatch", "codex_status", "codex_followup", "codex_cancel", "command_poll"))
        owner = principal()
        async with app.router.lifespan_context(app):
            must_fail(lambda: dispatch("auth", "Review", "Inspect"), "OAuth")
            with authenticated(auth.Principal(None, "local-cli", {"auth": "local-cli"})):
                must_fail(lambda: dispatch("auth", "Review", "Inspect"), "OAuth")
            with authenticated(principal(scopes="shell:read")):
                must_fail(lambda: dispatch("auth", "Review", "Inspect"), http_status=403)
                must_fail(lambda: follow("unknown", "follow", 1, "Inspect"), http_status=403)
                must_fail(lambda: cancel("unknown", 1), http_status=403)
            with authenticated(principal(scopes="shell:write")):
                must_fail(lambda: status("unknown"), http_status=403)

            def submit(_):
                with authenticated(owner):
                    return dispatch("first", "Review", "Inspect\r\nmain.py")

            with ThreadPoolExecutor(max_workers=8) as pool:
                receipts = list(pool.map(submit, range(16)))
            assert all(item == receipts[0] for item in receipts)
            job = receipts[0]["job_id"]
            pending = approval(job)
            assert pending["kind"] == "codex_turn" and pending["detail"]["prompt"] == "Inspect\nmain.py"
            assert pending["detail"]["root"] == str(project)
            assert not fixture.processes
            assert not (desktop / "review").exists()
            for stranger in (principal(subject="other-user"), principal(client="client-two")):
                with authenticated(stranger):
                    invalid = must_fail(lambda: status(job), "Unknown task.")
                    assert must_fail(lambda: status("missing"), "Unknown task.") == invalid
                    assert must_fail(lambda: cancel(job, 1), "Unknown task.") == invalid
                    assert must_fail(lambda: follow(job, "same", 1, "Check again"), "Unknown task.") == invalid
            with authenticated(owner):
                must_fail(lambda: dispatch("first", "Review", "different"), "request_id")
                must_fail(lambda: poll(pending["id"]), "Unknown")
                serve.atomic_json(state / "pending-approvals.json", [pending])
                must_fail(lambda: poll(pending["id"]), "Unknown")
                (state / "pending-approvals.json").unlink()
                decide(pending["id"])
                first = wait_for(lambda: (value := status(job))["status"] == "completed" and value)
                assert first["result"] == "评审 turn-1" and first["next_seq"] >= 4
                assert status(job, first["next_seq"])["events"] == []
                assert dispatch("first", "Review", "Inspect\nmain.py") == receipts[0]

                followup = follow(job, "again", 1, "Inspect tests/test_main.py")
                assert followup == {"job_id": job, "round": 2, "status": "pending_approval"}
                second = approval(job, 2)
                assert second["id"] != pending["id"] and len(fixture.processes) == 1
                assert second["detail"]["prompt"] == "Inspect tests/test_main.py"
                assert status(job)["status"] == "pending_approval"
                must_fail(lambda: cancel(job, 1), "different round")
                decide(second["id"])
                value = wait_for(lambda: (value := status(job))["status"] == "completed" and value)
                assert value["result"] == "评审 turn-2"
                must_fail(lambda: follow(job, "third", 2, "No third round"), "follow-up")
                wire = [json.loads(line) for line in (root / "wire.jsonl").read_text(encoding="utf-8").splitlines()]
                assert [frame["params"]["threadId"] for frame in wire if frame.get("method") == "turn/start"] == [THREAD_ID] * 2
                assert [Path(frame["params"]["cwd"]) for frame in wire if frame.get("method") == "turn/start"] == fixture.review_roots
                assert len(set(fixture.review_roots)) == 2
                wait_for(lambda: all(not path.exists() for path in fixture.review_roots))
                assert sum(frame.get("method") == "thread/resume" for frame in wire) == 1
                print("PASS signed subject/client and scope isolation, concurrent deduplication, two approvals and same-thread resume")

                isolated = dispatch("isolated", "Review", "Check old project")["job_id"]
                old_approval = approval(isolated)
                scope("two", "v2")
                must_fail(lambda: status(isolated), "Unknown task.")
                decide(old_approval["id"])
                wait_for_snapshot(snapshot, lambda data: any(t["job_id"] == isolated and t["status"] == "denied"
                                                            for t in data["tasks"]))
                scope("one", "v3")
                sensitive = dispatch("directory", "Review", "Inspect original directory")["job_id"]
                old_approval = approval(sensitive)
                project.rename(root / "original")
                project.mkdir()
                must_fail(lambda: status(sensitive), "Unknown task.")
                decide(old_approval["id"])
                wait_for_snapshot(snapshot, lambda data: any(t["job_id"] == sensitive and t["status"] == "denied"
                                                            for t in data["tasks"]))
                assert len(fixture.processes) == 2

                fixture.mode = "cancel"
                running = dispatch("running", "Review", "Look around")["job_id"]
                decide(approval(running)["id"])
                wait_for(lambda: status(running)["status"] == "running")
                assert cancel(running, 1)["status"] == cancel(running, 1)["status"] == "stopping"
                wait_for(lambda: any(e["kind"] == "interrupt_ack" for e in status(running)["events"]))
                (root / "release").touch()
                wait_for(lambda: status(running)["status"] == "interrupted")
                (root / "release").unlink()

                local_job = dispatch("desktop-stop", "Review", "Stop from task center")["job_id"]
                decide(approval(local_job)["id"])
                wait_for(lambda: status(local_job)["status"] == "running")
                control = state / "codex-control-fixture" / f"cancel-{local_job}-1.json"
                serve.atomic_json(control, {})
                wait_for(lambda: status(local_job)["status"] == "stopping" and not control.exists())
                (root / "release").touch()
                wait_for(lambda: status(local_job)["status"] == "interrupted")
                (root / "release").unlink()

                setting_job = dispatch("changed", "Review", "Check settings")["job_id"]
                decide(approval(setting_job)["id"])
                wait_for(lambda: status(setting_job)["status"] == "running")
                settings(False, "s2")
                assert status(setting_job)["status"] == "local_unavailable"
                wait_for_snapshot(snapshot, lambda data: any(t["job_id"] == setting_job and t["status"] == "stopping"
                                                            for t in data["tasks"]))
                (root / "release").touch()
                wait_for(lambda: fixture.processes[-1].poll() is not None)
                (root / "release").unlink()
                settings(True, "s3")
                pending_job = dispatch("restart-pending", "Review", "Old approval")["job_id"]
                approval(pending_job)
                final_job = dispatch("restart-running", "Review", "Stop with bridge")["job_id"]
                decide(approval(final_job)["id"])
                wait_for(lambda: status(final_job)["status"] == "running")
                (root / "release").touch()
        assert all(child.poll() is not None for child in fixture.processes)
        app, tools = registered(fixture)
        with authenticated(owner):
            async with app.router.lifespan_context(app):
                assert tools["codex_status"](pending_job)["status"] == "expired"
                assert tools["codex_status"](final_job)["status"] == "interrupted"
        summary = bounded_summary("Finding main.py:12\nC:\\Private\\file.txt\nhttps://example.test/\nAPI key: sk-abcdefghijklm", 160)
        assert "main.py:12" in summary and not any(word in summary for word in ("Private", "example.test", "sk-"))
        print("PASS scope and directory replacement, cancel ACK, settings shutdown, persisted restart and summary filtering")

    asyncio.run(checks())


if __name__ == "__main__":
    verify_snapshot_polling()
    with TemporaryDirectory() as directory:
        verify(Path(directory).resolve())
