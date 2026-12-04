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
from unittest.mock import patch

for directory in os.environ.get("PYTHONPATH", "").split(os.pathsep):
    if directory:
        site.addsitedir(directory)
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "gemini"))
from comfy_fixture import FakeComfy
from mcp.server.fastmcp import FastMCP
from local_shell_mcp import auth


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
        token = auth._CURRENT_PRINCIPAL.set(auth.Principal(email=None, subject="fixture", claims={"scope": "shell:read shell:write"}))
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
        finally:
            auth._CURRENT_PRINCIPAL.reset(token)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory:
        verify(Path(directory))
