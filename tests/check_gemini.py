import base64
import hashlib
import os
from pathlib import Path
import runpy
import site
import sys
import tempfile
from urllib.parse import parse_qs, urlsplit

for _path in os.environ.get("PYTHONPATH", "").split(os.pathsep):
    if _path and os.path.isdir(_path):
        site.addsitedir(_path)

from starlette.testclient import TestClient
from comfy_fixture import FakeComfy

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "gemini"))


def verify(serve, root, dynamic=False, approvals=False):
    project = root / "fixture-project"
    project.mkdir()
    (project / "notes.txt").write_bytes(b"first\nsecond\n")
    (project / ".env").write_text("fixture secret", encoding="utf-8")
    (root / "outside.txt").write_text("outside project", encoding="utf-8")
    try:
        os.link(root / "outside.txt", project / "linked.txt")
    except OSError:
        pass
    origin = "https://mcp.example.test"
    resource = origin + "/mcp"
    pin = "fixture-pin-not-for-use"
    env = {
        "HOST": "127.0.0.1", "PORT": "8766", "MODE": "mcp",
        "WORKSPACE_ROOT": str(project), "PUBLIC_BASE_URL": origin, "OAUTH_RESOURCE": resource,
        "OAUTH_ADMIN_PIN": pin, "OAUTH_JWT_SECRET": "f" * 64, "AUTH_MODE": "oauth",
        "AUTH_BYPASS_LOCALHOST": "false", "REQUIRE_AUTH_FOR_MCP_DISCOVERY": "true",
        "UI_ENABLED": "false", "REMOTE_ENABLED": "false", "FILE_DOWNLOAD_ENABLED": "false",
        "STATE_BACKEND": "file", "STATE_DIR": str(root / "state"),
        "AUDIT_LOG_PATH": str(root / "state" / "audit.jsonl"),
    }
    state = root / "state"
    alternate = root / "second-project"
    if dynamic:
        state.mkdir()
        alternate.mkdir()
        (alternate / "notes.txt").write_bytes(b"first\nsecond\n")
        scope = {"Active": "first", "Version": "scope-one", "Projects": [
            {"Id": "first", "Name": "Project One", "Path": str(project)},
            {"Id": "second", "Name": "Project Two", "Path": str(alternate)},
        ]}
        (state / "project-scope.json").write_text(__import__("json").dumps(scope), encoding="utf-8")
        os.environ["L1NYUX_PROJECT_STATE"] = str(state)
        os.environ["SPECTRA_CODEX_DIRECTORY"] = str(root / "codex")
    else:
        os.environ.pop("L1NYUX_PROJECT_STATE", None)
        os.environ.pop("SPECTRA_CODEX_DIRECTORY", None)
    os.environ.update({"LOCAL_SHELL_MCP_" + key: value for key, value in env.items()})
    os.environ["L1NYUX_REQUIRE_WRITE_APPROVAL"] = "1" if approvals else "0"
    app = runpy.run_path(str(serve))["build_app"]()
    with TestClient(app, base_url=origin, follow_redirects=False) as client:
        info = client.get("/.well-known/oauth-protected-resource/mcp").json()
        assert info["resource"] == resource and set(info["scopes_supported"]) == {"shell:read", "shell:write"}
        assert client.get("/.well-known/oauth-authorization-server").json()["issuer"] == origin
        headers = {"Accept": "application/json, text/event-stream", "Origin": "https://gemini.google.com"}
        auth = dict(headers)

        def rpc(method, params=None, authenticated=True):
            return client.post("/mcp", headers=auth if authenticated else headers,
                               json={"jsonrpc": "2.0", "id": 1, "method": method, "params": params or {}})

        assert rpc("tools/list", authenticated=False).status_code == 401
        redirect = "https://gemini.google.com/example-callback"
        r = client.post("/oauth/register", json={"redirect_uris": [redirect], "client_name": "Test Gemini"})
        assert r.is_success, r.text
        client_id = r.json()["client_id"]
        verifier = "g" * 64
        challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
        request = {
            "client_id": client_id, "redirect_uri": redirect, "code_challenge": challenge,
            "code_challenge_method": "S256", "response_type": "code", "state": "fixture",
            "resource": resource, "scope": "shell:read shell:write",
        }
        r = client.get("/oauth/authorize", params=request)
        assert r.is_success and "Admin PIN" in r.text, r.text
        r = client.post("/oauth/authorize", data={**request, "pin": pin})
        assert r.status_code == 302, r.text
        data = parse_qs(urlsplit(r.headers["location"]).query)
        assert data["state"] == ["fixture"]
        token_request = {
            "client_id": client_id, "redirect_uri": redirect, "code_verifier": verifier,
            "grant_type": "authorization_code", "code": data["code"][0], "resource": resource,
        }
        r = client.post("/oauth/token", data=token_request)
        assert r.is_success, r.text
        auth["Authorization"] = "Bearer " + r.json()["access_token"]
        assert client.post("/oauth/token", data=token_request).status_code == 400

        stream = client.get("/mcp", headers={**auth, "Accept": "text/event-stream"})
        assert stream.status_code == 405 and stream.headers["allow"] == "POST", stream.text

        initial = rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                     "clientInfo": {"name": "Gemini test client", "version": "1"}})
        assert initial.is_success and initial.json()["result"]["serverInfo"]["name"] == "L1nyux Workspace (LSM)", initial.text
        tools = rpc("tools/list").json()["result"]["tools"]
        names = {"file_list", "file_read", "file_read_media", "file_edit", "file_write", "file_glob", "file_search",
                 "file_delete", "file_move", "git_status", "git_diff", "command_run", "command_poll", "comfyui_query", "comfyui_control",
                 "codex_dispatch", "codex_propose_edit", "codex_status", "codex_followup", "codex_cancel"}
        if dynamic:
            names |= {"project_list", "project_select"}
        assert {tool["name"] for tool in tools} == names
        edit = next(tool for tool in tools if tool["name"] == "codex_propose_edit")
        assert set(edit["inputSchema"]["required"]) == {"request_id", "title", "prompt", "path", "project_rev"}, edit
        print("PASS native OAuth discovery, DCR, PIN, S256 PKCE and MCP tool listing")

        def tool(name, **arguments):
            response = rpc("tools/call", {"name": name, "arguments": arguments})
            assert response.is_success, response.text
            return response.json()["result"]

        def ok(name, **arguments):
            result = tool(name, **arguments)
            assert not result.get("isError"), result
            value = result["structuredContent"]
            if approvals and name in {"file_write", "file_edit", "file_delete", "file_move"}:
                import json
                assert value["status"] == "pending", value
                id = value["id"]
                assert ok("command_poll", id=id)["status"] == "pending"
                (state / "approval-decisions.json").write_text(json.dumps([{"id": id, "approved": True}]), encoding="utf-8")
                value = ok("command_poll", id=id)
                assert value["checkpoint_id"] == id
                manifest = json.loads((state / "checkpoints" / id / "manifest.json").read_text(encoding="utf-8"))
                assert manifest["files"] and manifest["checkpoint_id"] == id
            return value

        unavailable = ok("codex_dispatch", request_id="disabled", title="Fixture", prompt="Review notes.txt")
        assert unavailable["status"] == "local_unavailable", unavailable
        if dynamic:
            assert "disabled" in unavailable["reason"] and ok("codex_status", job_id=unavailable["job_id"])["status"] == "local_unavailable"
        print("PASS signed OAuth Codex discovery and production fail-closed tool responses")

        with FakeComfy() as comfy:
            import json
            assert ok("comfyui_query", action="status")["system"]["system"]["comfyui_version"] == "fixture"
            graph = {"1": {"class_type": "TestImage", "inputs": {"text": "approved content"}}}
            workflow_file = project / "workflow.json"
            workflow_file.write_text(json.dumps(graph), encoding="utf-8")
            pending = ok("comfyui_control", action="run", path="workflow.json")
            workflow_file.write_text('{"nodes":[]}', encoding="utf-8")
            id = pending["id"]
            assert ok("command_poll", id=id)["status"] == "pending" and not comfy.prompts
            (state / "approval-decisions.json").write_text(json.dumps([{"id": id, "approved": True}]), encoding="utf-8")
            result = ok("command_poll", id=id)
            assert result["status"] == "ok" and len(comfy.prompts) == 1, result
            assert comfy.prompts[0]["prompt"] == graph
            assert ok("command_poll", id=id) == result and len(comfy.prompts) == 1
            prompt_id = result["result"]["prompt_id"]
            comfy.finish(prompt_id)
            assert ok("comfyui_query", action="history", prompt_id=prompt_id)["jobs"][prompt_id]["status"]["completed"]
            downloaded = ok("comfyui_control", action="download", filename="result.png", destination="result.png")
            id = downloaded["id"]
            assert not (project / "result.png").exists()
            (state / "approval-decisions.json").write_text(json.dumps([{"id": id, "approved": True}]), encoding="utf-8")
            assert ok("command_poll", id=id)["status"] == "ok"
            assert (project / "result.png").read_bytes() == comfy.media
            assert tool("comfyui_control", action="download", filename="result.png", destination="../escape.png")["isError"]
            assert tool("comfyui_control", action="download", filename="result.png", destination="result.png")["isError"]
            denied = ok("comfyui_control", action="interrupt")
            before = len(comfy.calls)
            (state / "approval-decisions.json").write_text(json.dumps([{"id": denied["id"], "approved": False}]), encoding="utf-8")
            assert ok("command_poll", id=denied["id"])["status"] == "denied" and len(comfy.calls) == before
            # Upload approval is bound to the bytes the user reviewed.
            (project / "upload.png").write_bytes(b"original")
            upload = ok("comfyui_control", action="upload", path="upload.png")
            (project / "upload.png").write_bytes(b"changed")
            (state / "approval-decisions.json").write_text(json.dumps([{"id": upload["id"], "approved": True}]), encoding="utf-8")
            assert ok("command_poll", id=upload["id"])["status"] == "error"
            for name in ("workflow.json", "result.png", "upload.png"):
                (project / name).unlink()
            print("PASS Gemini ComfyUI queries, frozen graph approvals, single submission, output download, denial and upload revision")

        assert [entry["path"] for entry in ok("file_list")["entries"]] == ["notes.txt"]
        for filename, kind, mime in [("photo.png", "image", "image/png"), ("clip.mp4", "resource", "video/mp4"),
                                     ("sound.wav", "audio", "audio/wav"), ("paper.pdf", "resource", "application/pdf")]:
            payload = bytes(range(256))
            (project / filename).write_bytes(payload)
            result = tool("file_read_media", path=filename)
            assert not result.get("isError"), result
            part = result["content"][0]
            assert part["type"] == kind
            value = part.get("resource", part)
            assert value["mimeType"] == mime and base64.b64decode(value.get("blob") or value["data"]) == payload
        assert tool("file_read_media", path="../outside.mp4")["isError"]
        assert tool("file_read_media", path="notes.txt")["isError"]
        print("PASS MCP image, audio, video and PDF payloads and project boundaries")
        record = ok("file_read", path="notes.txt", start_line=2)
        assert record["text"] == "second\n"
        change = ok("file_edit", path="notes.txt", old_text="second", new_text="updated", revision=record["revision"])
        assert change["revision"] != record["revision"]
        assert (project / "notes.txt").read_text(encoding="utf-8") == "first\nupdated\n"
        assert tool("file_write", path="notes.txt", content="stale", revision=record["revision"])["isError"]
        args = {"project_rev": "scope-one"} if dynamic else {}
        ok("file_write", path="new.txt", content="new file\n", revision="new", **args)
        assert tool("file_write", path="new.txt", content="override", revision="new", **args)["isError"]
        assert tool("file_write", path="orphan_dir/sub/bad.txt", content="nope", revision="stale")["isError"]
        assert not (project / "orphan_dir").exists()
        for path in ("../outside.txt", ".env", "linked.txt", "notes.txt:secret", r"C:\Windows\win.ini"):
            assert tool("file_read", path=path)["isError"], path
        assert tool("run_shell", command="echo fixture")["isError"]
        print("PASS project list/read/edit/create, conflict protection, secret and outside-file isolation")
        ok("file_write", path="nested/deep/test.txt", content="needle\nNeedle two\n", revision="new", **args)
        assert ok("file_glob", pattern="**/*.txt")["paths"] == ["new.txt", "notes.txt", "nested/deep/test.txt"]
        (project / ".gitignore").write_text("nested/\n", encoding="utf-8")
        if os.name == "nt":
            import ctypes
            ctypes.windll.kernel32.SetFileAttributesW(str(project / ".gitignore"), 0x02)
        assert "nested/deep/test.txt" not in ok("file_glob", pattern="**/*.txt")["paths"]
        if os.name == "nt":
            import ctypes
            ctypes.windll.kernel32.SetFileAttributesW(str(project / ".gitignore"), 0x80)
        (project / ".gitignore").unlink()
        assert len(ok("file_search", query="needle")["matches"]) == 2
        assert len(ok("file_search", query="^needle", is_regex=True, case_sensitive=True)["matches"]) == 1
        assert tool("file_search", query="(a+)+$", is_regex=True)["isError"]
        assert tool("file_search", query="fixture", path="../")["isError"]
        rev = ok("file_read", path="nested/deep/test.txt")["revision"]
        assert tool("file_move", path="nested/deep/test.txt", destination="moved.txt", revision="stale")["isError"]
        ok("file_move", path="nested/deep/test.txt", destination="moved.txt", revision=rev)
        assert tool("file_delete", path="moved.txt", revision="stale")["isError"]
        ok("file_delete", path="moved.txt", revision=rev)
        assert not (project / "moved.txt").exists()
        import sys, json
        request = ok("command_run", executable=sys.executable, args=["-c", "from pathlib import Path; Path('approved.txt').write_text('approved')"])
        assert ok("command_poll", id=request["id"])["status"] == "pending"
        assert not (project / "approved.txt").exists()
        (state / "approval-decisions.json").write_text(json.dumps([{"id": request["id"], "approved": True}]), encoding="utf-8")
        result = ok("command_poll", id=request["id"])
        assert result["exit_code"] == 0 and (project / "approved.txt").read_text() == "approved"
        assert ok("command_poll", id=request["id"]) == result
        denied = ok("command_run", executable=sys.executable, args=["-c", "raise Exception('must not execute')"])
        (state / "approval-decisions.json").write_text(json.dumps([{"id": denied["id"], "approved": False, "reason": "fixture denial"}]), encoding="utf-8")
        assert ok("command_poll", id=denied["id"])["status"] == "denied"
        events = [json.loads(line) for line in (state / "audit.jsonl").read_text(encoding="utf-8").splitlines()]
        tool_events = [e for e in events if "tool" in e]
        assert tool_events and all({"ts", "tool", "project_id", "project_name", "path", "status", "summary", "diff_stats"} <= e.keys() for e in tool_events)
        assert any(e["status"] == "denied" for e in tool_events)
        if approvals:
            assert any(e["tool"] == "file_edit" and e["path"] == "notes.txt" and e["status"] == "ok"
                       and e["diff_stats"] == {"added": 1, "deleted": 1} for e in tool_events)
        assert sum(e["tool"] == "command_run" and e["status"] == "ok" for e in tool_events) == 1
        print("PASS P05 glob/ignore/search, nested create, revision move/delete, approval-only commands and audit schema")
        if dynamic:
            selected = ok("project_list")
            assert selected["active_name"] == "Project One" and "Path" not in str(selected)
            assert ok("project_select", id="second")["status"] == "pending"
            assert ok("project_list")["active_id"] == "first"
            assert (state / "project-request.json").exists()
            scope.update({"Active": "second", "Version": "scope-two"})
            (state / "project-scope.json").write_text(__import__("json").dumps(scope), encoding="utf-8")
            assert ok("project_list")["active_id"] == "second"
            assert tool("file_edit", path="notes.txt", old_text="second", new_text="stale", revision=record["revision"])["isError"]
            assert tool("file_write", path="invalid.txt", content="stale", revision="new", project_rev="scope-one")["isError"]
            assert ok("file_read", path="notes.txt")["text"] == "first\nsecond\n"
            print("PASS project switch requires desktop approval and invalidates revisions across projects")


if __name__ == "__main__":
    import sys
    with tempfile.TemporaryDirectory() as directory:
        verify(Path(sys.argv[1]), Path(directory), dynamic="--projects" in sys.argv[2:], approvals="--approvals" in sys.argv[2:])
