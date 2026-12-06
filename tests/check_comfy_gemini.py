"""Exercise registered Gemini handlers without a socket/event loop.

Useful in Windows sandboxes that prohibit asyncio's loopback self-pipe.
The normal check_gemini.py additionally tests the OAuth/HTTP transport.
"""
import json
import os
from pathlib import Path
import runpy
import site
import sys
import tempfile
from types import SimpleNamespace
from unittest.mock import Mock, patch

for directory in os.environ.get("PYTHONPATH", "").split(os.pathsep):
    if directory:
        site.addsitedir(directory)
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "gemini"))
from comfy_fixture import FakeComfy
from mcp.server.fastmcp import FastMCP
from local_shell_mcp import auth


def principal(subject="fixture", client_id="fixture-client"):
    origin = "https://mcp.example.test"
    return auth.Principal(email=None, subject=subject, claims={
        "scope": "shell:read shell:write", "sub": subject, "iss": origin,
        "client_id": client_id, "aud": origin + "/mcp",
    })


def verify_approval_binding(state, tools, runtime, comfy, decide):
    queue_path = state / "pending-approvals.json"
    scope_path = state / "project-scope.json"
    scope = json.loads(scope_path.read_text(encoding="utf-8"))
    scope["Projects"].append({**scope["Projects"][0], "Id": "two"})
    poll = tools["command_poll"]
    command = Mock(return_value={"exit_code": 0, "timed_out": False, "stdout": "approved command output"})
    cases = [
        (lambda: tools["command_run"](sys.executable, []), lambda: command.call_count),
        (lambda: tools["comfyui_control"]("interrupt"), lambda: len(comfy.calls)),
    ]
    now = 1_800_000_000

    def set_scope(**changes):
        scope_path.write_text(json.dumps({**scope, **changes}), encoding="utf-8")

    def reject_owner(id):
        try:
            poll(id)
        except ValueError as error:
            assert "OAuth client" in str(error)
        else:
            raise AssertionError("Approval was accessible without its OAuth owner")

    with patch.dict(runtime, {"time": SimpleNamespace(time=lambda: now), "run_command": command}):
        for queue, execution_count in cases:
            set_scope()
            before = execution_count()
            id = queue()["id"]
            for other in (principal(subject="another-subject"), principal(client_id="another-client")):
                token = auth._CURRENT_PRINCIPAL.set(other)
                try:
                    reject_owner(id)
                finally:
                    auth._CURRENT_PRINCIPAL.reset(token)
            assert poll(id)["status"] == "pending" and execution_count() == before
            decide(id)
            token = auth._CURRENT_PRINCIPAL.set(principal(client_id="another-client"))
            try:
                reject_owner(id)
                assert execution_count() == before
            finally:
                auth._CURRENT_PRINCIPAL.reset(token)
            result = poll(id)
            assert result["status"] == "ok" and poll(id) == result and execution_count() == before + 1
            token = auth._CURRENT_PRINCIPAL.set(principal(subject="another-subject"))
            try:
                reject_owner(id)
            finally:
                auth._CURRENT_PRINCIPAL.reset(token)
            for change in ({"Version": "different-revision"}, {"Active": "two"}):
                set_scope(**change)
                blocked = poll(id)
                assert blocked["status"] == "denied" and blocked.keys() == {"id", "status", "reason"}
            set_scope()
            pending = queue()["id"]
            set_scope(Version="different-revision")
            assert poll(pending)["status"] == "denied"
            set_scope()
            pending = queue()["id"]
            decide(pending)
            write_json = runtime["atomic_json"]

            def switch_during_consume(path, value):
                write_json(path, value)
                if path == queue_path:
                    set_scope(Version="changed-during-consume")

            with patch.dict(runtime, {"atomic_json": switch_during_consume}):
                assert poll(pending)["status"] == "denied"
            set_scope()
            pending = queue()["id"]
            decide(pending)
            now += 3600
            assert poll(pending)["status"] == "expired"
            blocked = poll(id)
            assert blocked["status"] == "result_expired" and blocked["executed"] is True
            assert blocked.keys() == {"id", "status", "reason", "executed"}

            legacy = queue()["id"]
            entries = json.loads(queue_path.read_text(encoding="utf-8"))
            next(entry for entry in entries if entry["id"] == legacy).pop("owner")
            queue_path.write_text(json.dumps(entries), encoding="utf-8")
            decide(legacy)
            reject_owner(legacy)
            assert execution_count() == before + 1
    print("PASS command and ComfyUI approvals bind OAuth owner, project ID, revision and one-hour expiry before execution and on repeat polling")


def verify_execution_crosses_expiry(tools, runtime, decide):
    poll = tools["command_poll"]
    now = 1_800_000_000

    def finish_command(*args, **kwargs):
        nonlocal now
        now += 2
        return {"exit_code": 0, "timed_out": False, "stdout": "executed once"}

    command = Mock(side_effect=finish_command)
    with patch.dict(runtime, {"time": SimpleNamespace(time=lambda: now), "run_command": command}):
        id = tools["command_run"](sys.executable, [])["id"]
        decide(id)
        now += 3599
        result = poll(id)
        assert result["status"] == "ok" and result["exit_code"] == 0 and result["stdout"] == "executed once", result
        expired = poll(id)
        assert expired["status"] == "result_expired" and expired["executed"] is True and "stdout" not in expired, expired
        assert poll(id) == expired
        command.assert_called_once()

        id = tools["command_run"](sys.executable, [])["id"]
        decide(id)
        now += 3600
        result = poll(id)
        assert result["status"] == "expired" and "before execution" in result["reason"], result
        command.assert_called_once()
    print("PASS a command crossing the approval deadline returns its first result once and distinguishes later expiry from nonexecution")


def verify_directory_binding(project, state, tools, runtime, comfy, decide):
    control = tools["comfyui_control"]
    poll = tools["command_poll"]
    command = tools["command_run"]
    upload = project / "upload.png"
    upload.write_bytes(b"same approved bytes")
    workflow = project / "workflow.json"
    workflow.write_text(json.dumps(comfy.prompts[0]["prompt"]), encoding="utf-8")
    requests = [command(sys.executable, ["-c", "print('fixture')"]), control("run", path=workflow.name),
                control("upload", path=upload.name), control("download", filename="result.png", destination="stale.png")]
    original = project.with_name("original-project")
    replacement = project.with_name("replacement-project")

    def replace_project():
        project.rename(original)
        project.mkdir()
        for name in (upload.name, workflow.name):
            (project / name).write_bytes((original / name).read_bytes())

    replace_project()
    before = len(comfy.calls)
    with patch.dict(runtime, {"run_command": Mock()}) as patched:
        for request in requests:
            decide(request["id"])
            result = poll(request["id"])
            assert result["status"] == "denied" and "directory changed" in result["reason"], result
            assert poll(request["id"]) == result
        patched["run_command"].assert_not_called()
    assert len(comfy.calls) == before and not (project / "stale.png").exists()
    project.rename(replacement)
    original.rename(project)

    id = control("download", filename="result.png", destination="late.png")["id"]
    decide(id)
    open_request = comfy.open

    def replace_during_download(request):
        project.rename(original)
        replacement.rename(project)
        return open_request(request)

    with patch.object(comfy, "open", side_effect=replace_during_download):
        result = poll(id)
    assert result["status"] == "denied" and comfy.calls[-1][1] == "/view", result
    assert not (project / "late.png").exists() and not (original / "late.png").exists()
    project.rename(replacement)
    original.rename(project)

    queue_path = state / "pending-approvals.json"
    for request, key in [(command(sys.executable, []), "root_identity"),
                         (control("run", path=workflow.name), "directory")]:
        entries = json.loads(queue_path.read_text(encoding="utf-8"))
        next(entry for entry in entries if entry["id"] == request["id"])["detail"].pop(key)
        queue_path.write_text(json.dumps(entries), encoding="utf-8")
        decide(request["id"])
        assert poll(request["id"])["status"] == "denied"
    print("PASS command and ComfyUI file approvals reject same-path directory replacements and legacy unbound requests")


def verify(root):
    project, state = root / "project", root / "state"
    project.mkdir()
    state.mkdir()
    (state / "project-scope.json").write_text(json.dumps({"Active": "one", "Version": "v1", "Projects": [
        {"Id": "one", "Name": "Fixture", "Path": str(project)}]}), encoding="utf-8")
    config = root / "comfyui.json"
    config.write_text(json.dumps({"Url": "http://127.0.0.1:8188", "Gemini": True}), encoding="utf-8")
    settings = {"HOST": "127.0.0.1", "PORT": "8766", "MODE": "mcp", "WORKSPACE_ROOT": str(project),
                "PUBLIC_BASE_URL": "https://mcp.example.test", "OAUTH_RESOURCE": "https://mcp.example.test/mcp",
                "OAUTH_ADMIN_PIN": "fixture-pin", "OAUTH_JWT_SECRET": "f" * 64, "AUTH_MODE": "oauth",
                "AUTH_BYPASS_LOCALHOST": "false", "REQUIRE_AUTH_FOR_MCP_DISCOVERY": "true", "UI_ENABLED": "false",
                "STATE_BACKEND": "file", "STATE_DIR": str(state), "AUDIT_LOG_PATH": str(state / "audit.jsonl")}
    os.environ.update({"LOCAL_SHELL_MCP_" + key: value for key, value in settings.items()})
    os.environ.update({"L1NYUX_PROJECT_STATE": str(state), "L1NYUX_REQUIRE_WRITE_APPROVAL": "1", "SPECTRA_COMFY_SETTINGS": str(config)})
    submissions = root / "submissions"
    os.environ["SPECTRA_COMFY_TASKS"] = str(submissions)
    functions, annotations = {}, {}
    original = FastMCP.tool

    def capture(self, *args, **kwargs):
        register = original(self, *args, **kwargs)

        def decorate(function):
            functions[function.__name__] = function
            annotations[function.__name__] = kwargs.get("annotations")
            return register(function)
        return decorate

    namespace = runpy.run_path(str(Path(__file__).resolve().parents[1] / "gemini" / "serve.py"))
    with patch.object(FastMCP, "tool", capture):
        namespace["build_app"]()
    query, control, poll = (functions[name] for name in ("comfyui_query", "comfyui_control", "command_poll"))
    assert annotations["comfyui_query"].readOnlyHint is True
    assert annotations["comfyui_control"].readOnlyHint is False

    def decide(id, approved=True):
        (state / "approval-decisions.json").write_text(json.dumps([{"id": id, "approved": approved}]), encoding="utf-8")

    with FakeComfy() as comfy:
        try:
            query("status")
            raise AssertionError("Unauthenticated query accepted")
        except ValueError:
            pass
        token = auth._CURRENT_PRINCIPAL.set(auth.Principal(email=None, subject="fixture", claims={"scope": "shell:read"}))
        assert query("status")["system"]["system"]["comfyui_version"] == "fixture"
        try:
            control("free")
            raise AssertionError("Read-only principal executed write")
        except Exception as error:
            assert getattr(error, "status_code", None) == 403
        auth._CURRENT_PRINCIPAL.reset(token)
        token = auth._CURRENT_PRINCIPAL.set(principal())
        try:
            graph = {"1": {"class_type": "TestImage", "inputs": {"text": "reviewed graph"}}}
            (project / "workflow.json").write_text(json.dumps(graph), encoding="utf-8")
            id = control("run", path="workflow.json")["id"]
            assert poll(id)["status"] == "pending" and not comfy.prompts
            (project / "workflow.json").write_text('{"nodes":[]}', encoding="utf-8")
            decide(id)
            result = poll(id)
            assert result["status"] == "ok" and comfy.prompts[0]["prompt"] == graph, result
            assert poll(id) == result and len(comfy.prompts) == 1
            records = [json.loads(path.read_text(encoding="utf-8")) for path in submissions.glob("*.json")]
            assert len(records) == 1 and records[0]["PromptId"] == result["result"]["prompt_id"]
            assert records[0]["Source"] == "Gemini" and records[0]["ProjectId"] == "one"
            assert records[0]["ProjectIdentity"] == namespace["directory_identity"](project)
            assert records[0]["Url"] == "http://127.0.0.1:8188"
            comfy.finish(result["result"]["prompt_id"])
            assert query("history", prompt_id=result["result"]["prompt_id"])["jobs"]
            print("PASS registered Gemini handlers enforce OAuth scopes, freeze reviewed graphs and submit once")

            id = control("download", filename="result.png", destination="result.png")["id"]
            assert not (project / "result.png").exists()
            decide(id)
            assert poll(id)["status"] == "ok" and (project / "result.png").read_bytes() == comfy.media
            for destination in ("result.png", "../escape.png", ".env"):
                try:
                    control("download", filename="result.png", destination=destination)
                    raise AssertionError("Invalid output path accepted")
                except (ValueError, OSError):
                    pass
            id = control("interrupt")["id"]
            before = len(comfy.calls)
            decide(id, False)
            assert poll(id)["status"] == "denied" and len(comfy.calls) == before
            print("PASS Gemini downloads await approval, reject escaping/overwrite and respect denial")

            (project / "upload.png").write_bytes(b"original")
            id = control("upload", path="upload.png")["id"]
            (project / "upload.png").write_bytes(b"changed")
            decide(id)
            assert poll(id)["status"] == "error"
            id = control("free")["id"]
            config.write_text(json.dumps({"Url": "http://127.0.0.1:8189", "Gemini": True}), encoding="utf-8")
            decide(id)
            assert poll(id)["status"] == "error"
            config.write_text(json.dumps({"Url": "http://127.0.0.1:8188", "Gemini": False}), encoding="utf-8")
            try:
                query("status")
                raise AssertionError("Disabled Gemini connection accepted")
            except ValueError:
                pass
            config.write_text(json.dumps({"Url": "http://127.0.0.1:8188", "Gemini": True}), encoding="utf-8")
            id = control("run", workflow=graph)["id"]
            scope = json.loads((state / "project-scope.json").read_text())
            scope["Version"] = "v2"
            (state / "project-scope.json").write_text(json.dumps(scope), encoding="utf-8")
            decide(id)
            assert poll(id)["status"] == "denied" and len(comfy.prompts) == 1
            print("PASS changed upload bytes, endpoint, enable switch and project scope invalidate approvals")
            id = control("run", workflow={"1": {"class_type": "TestImage", "inputs": {"text": "fixture-timeout"}}})["id"]
            decide(id)
            result = poll(id)
            assert result["status"] == "confirmation" and poll(id) == result and len(comfy.prompts) == 2
            record = json.loads((submissions / (result["result"]["submission_id"] + ".json")).read_text(encoding="utf-8"))
            assert record["State"] == "confirmation" and not record.get("PromptId")
            print("PASS Gemini persists ambiguous POST results and does not repeat the approved submit")
            id = control("cancel", prompt_id="job-2")["id"]
            assert not (root / "cancellations").exists()
            decide(id)
            result = poll(id)
            assert result["status"] == "ok" and result["result"]["status"] == "cancel_requested" and poll(id) == result
            receipt, = [json.loads(path.read_text(encoding="utf-8")) for path in (root / "cancellations").glob("*.json")]
            assert receipt["Url"] == records[0]["Url"] and receipt["PromptId"] == "job-2" and receipt["RequestedUtc"]
            print("PASS Gemini writes the shared cancellation receipt after approval")
            runtime = namespace["build_app"].__globals__
            verify_approval_binding(state, functions, runtime, comfy, decide)
            verify_execution_crosses_expiry(functions, runtime, decide)
            verify_directory_binding(project, state, functions, runtime, comfy, decide)
        finally:
            auth._CURRENT_PRINCIPAL.reset(token)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory:
        verify(Path(directory))
