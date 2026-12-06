"""Fault injection through registered Gemini tools, using only synthetic files."""
import json
import os
from pathlib import Path
import runpy
import site
import subprocess
import sys
from unittest.mock import patch

for directory in os.environ.get("PYTHONPATH", "").split(os.pathsep):
    if directory:
        site.addsitedir(directory)

from local_shell_mcp import auth
from mcp.server.fastmcp import FastMCP


def start(serve, fault=None, client_id="fixture-client"):
    sys.path.insert(0, str(serve.parent))
    build = runpy.run_path(str(serve))["build_app"]
    functions = {}
    register = FastMCP.tool

    def capture(self, *args, **kwargs):
        decorate = register(self, *args, **kwargs)

        def tool(function):
            functions[function.__name__] = function
            return decorate(function)
        return tool

    if fault:
        write = build.__globals__["atomic_json"]

        def inject(path, value):
            if fault == "after" and path.name == "manifest.json":
                os._exit(72)
            if fault == "before" and path.name == "pending-approvals.json" and not value:
                os._exit(71)
            if fault == "unconfirmed" and path.name == "operation.json" and value["applied"]:
                os._exit(73)
            if fault == path.name:
                raise PermissionError("simulated storage failure")
            write(path, value)
            if fault in ("external_match", "external_match_exit") and path.name == "operation.json" and value["started"]:
                target = Path(value["project_root"]) / value["files"][0]["Path"]
                assert target.read_bytes() == b"\xef\xbb\xbforiginal"
                target.write_bytes(b"\xef\xbb\xbfapproved")
                if fault == "external_match_exit":
                    os._exit(74)
        build.__globals__["atomic_json"] = inject
    with patch.object(FastMCP, "tool", capture):
        build()
    auth._CURRENT_PRINCIPAL.set(auth.Principal(email=None, subject="fixture", claims={
        "scope": "shell:read shell:write", "sub": "fixture", "iss": "https://mcp.example.test",
        "aud": "https://mcp.example.test/mcp", "client_id": client_id,
    }))
    return functions


def decide(state, approval):
    (state / "approval-decisions.json").write_text(json.dumps([{"id": approval, "approved": True}]), encoding="utf-8")


def verify(serve, root, checkpoints):
    project, other, state = (root / name for name in ("project", "other", "state"))
    for directory in (project, other, state):
        directory.mkdir(parents=True)
    settings = {
        "HOST": "127.0.0.1", "PORT": "8766", "MODE": "mcp", "WORKSPACE_ROOT": str(project),
        "PUBLIC_BASE_URL": "https://mcp.example.test", "OAUTH_RESOURCE": "https://mcp.example.test/mcp",
        "OAUTH_ADMIN_PIN": "fixture-pin", "OAUTH_JWT_SECRET": "f" * 64, "AUTH_MODE": "oauth",
        "AUTH_BYPASS_LOCALHOST": "false", "REQUIRE_AUTH_FOR_MCP_DISCOVERY": "true",
        "UI_ENABLED": "false", "STATE_BACKEND": "file", "STATE_DIR": str(state),
        "AUDIT_LOG_PATH": str(state / "audit.jsonl"),
    }
    os.environ.update({"LOCAL_SHELL_MCP_" + key: value for key, value in settings.items()})
    os.environ.update({"L1NYUX_PROJECT_STATE": str(state), "L1NYUX_REQUIRE_WRITE_APPROVAL": "1",
                       "SPECTRA_FILE_CHECKPOINTS": str(checkpoints)})
    scope_path = state / "project-scope.json"
    scope = {"Projects": [{"Id": "first", "Name": "Fixture", "Path": str(project)},
                          {"Id": "second", "Name": "Other", "Path": str(other)}]}

    def select(id, version):
        scope.update(Active=id, Version=version)
        scope_path.write_text(json.dumps(scope), encoding="utf-8")

    def queue(tools, name, **args):
        pending = tools[name](**args)
        id = pending["id"]
        assert pending["status"] == "pending" and tools["command_poll"](id)["status"] == "pending"
        decide(state, id)
        return id

    def record(id, name):
        return json.loads((checkpoints / id / name).read_text(encoding="utf-8"))

    select("first", "v1")
    tools = start(serve, "operation.json")
    id = queue(tools, "file_write", path="untouched.txt", revision="new", project_rev="v1", content="untouched")
    assert tools["command_poll"](id)["status"] == "pending"
    assert not (project / "untouched.txt").exists() and not (checkpoints / id / "operation.json").exists()
    assert any(item["id"] == id for item in json.loads((state / "pending-approvals.json").read_text(encoding="utf-8")))
    print("PASS journal write failure leaves the approval and project file untouched")

    restarted = start(serve)
    try:
        restarted["command_poll"](id)
    except ValueError as error:
        assert "expired" in str(error)
    else:
        raise AssertionError("An unprepared approval survived the lost in-memory request")
    tools = start(serve, "manifest.json")
    id = queue(tools, "file_write", path="new.txt", revision="new", project_rev="v1", content="")
    pending = tools["command_poll"](id)
    assert pending["status"] == "recovery_pending" and tools["command_poll"](id) == pending
    assert (project / "new.txt").read_bytes() == b"" and not (checkpoints / id / "manifest.json").exists()
    operation = record(id, "operation.json")
    assert operation["approval_id"] == id and operation["project_rev"] == "v1"
    assert operation["project_root"] == str(project) and operation["root_identity"]
    assert operation["files"][0]["WasNew"] and operation["files"][0]["AfterHash"] and operation["applied"]
    select("second", "v2")
    tools = start(serve)
    recovered = record(id, "manifest.json")["result"]
    assert recovered["status"] == "ok" and not (other / "new.txt").exists()
    try:
        tools["command_poll"](id)
    except ValueError:
        pass
    else:
        raise AssertionError("Cross-project poll exposed a result")
    select("first", "v3")
    tools = start(serve, client_id="another-client")
    try:
        tools["command_poll"](id)
    except ValueError:
        pass
    else:
        raise AssertionError("Another OAuth client could poll a file approval")
    tools = start(serve)
    assert tools["command_poll"](id) == tools["command_poll"](id) == recovered
    print("PASS manifest failure recovers after project switch, with stable results and OAuth/project checks")

    pending = queue(tools, "file_write", path="switched.txt", revision="new", project_rev="v3", content="never")
    select("second", "v4")
    assert tools["command_poll"](pending)["status"] == "denied"
    assert not (project / "switched.txt").exists() and not (other / "switched.txt").exists()
    select("first", "v5")

    target = project / "external-match.txt"
    target.write_bytes(b"\xef\xbb\xbforiginal")
    tools = start(serve, "external_match")
    revision = tools["file_read"](target.name)["revision"]
    id = queue(tools, "file_edit", path=target.name, old_text="original", new_text="approved", revision=revision)
    result = tools["command_poll"](id)
    assert result["status"] == "conflict" and "did not record" in result["reason"], result
    assert target.read_bytes() == b"\xef\xbb\xbfapproved" and not record(id, "operation.json")["applied"]
    assert not (checkpoints / id / "manifest.json").exists()
    assert start(serve)["command_poll"](id) == result
    print("PASS an external writer matching the approved bytes cannot create a rollback checkpoint")

    for fault, file, outcome, code in (("before", "interrupted.txt", "interrupted", 71),
                                        ("after", "replace.txt", "ok", 72),
                                        ("after", "conflict.txt", "conflict", 72),
                                        ("unconfirmed", "unconfirmed.txt", "conflict", 73),
                                        ("external_match_exit", "external-crash.txt", "conflict", 74)):
        (project / file).write_bytes(b"\xef\xbb\xbforiginal")
        child = subprocess.run([sys.executable, "-B", __file__, "crash", str(serve), fault, file], timeout=45)
        assert child.returncode == code, child.returncode
        id = (state / "last-id.txt").read_text()
        assert not (checkpoints / id / "manifest.json").exists()
        expected = b"\xef\xbb\xbforiginal" if fault == "before" else b"\xef\xbb\xbfapproved"
        assert (project / file).read_bytes() == expected
        if file == "conflict.txt":
            expected = b"external edit"
            (project / file).write_bytes(expected)
        tools = start(serve)
        assert tools["command_poll"](id)["status"] == outcome
        assert (project / file).read_bytes() == expected
        assert (checkpoints / id / "0.bin").read_bytes() == b"\xef\xbb\xbforiginal"
        if outcome != "ok":
            assert record(id, "outcome.json")["status"] == outcome
            assert not (checkpoints / id / "manifest.json").exists()
    print("PASS restart distinguishes confirmed mutations from ambiguous after-state matches, retaining backups")

    for name, file, payload, extra in (("file_delete", "gone.txt", b"delete me", {}),
                                       ("file_move", "source.txt", b"move me", {"destination": "target.txt"})):
        (project / file).write_bytes(payload)
        tools = start(serve, "manifest.json")
        revision = tools["file_read"](file)["revision"]
        id = queue(tools, name, path=file, revision=revision, **extra)
        assert tools["command_poll"](id)["status"] == "recovery_pending"
        tools = start(serve)
        assert tools["command_poll"](id)["status"] == "ok" and not (project / file).exists()
        if extra:
            assert (project / "target.txt").read_bytes() == payload
    print("PASS startup recovers deletion and both sides of a move")


if __name__ == "__main__":
    if sys.argv[1] == "crash":
        serve, fault, file = Path(sys.argv[2]), sys.argv[3], sys.argv[4]
        tools = start(serve, fault)
        revision = tools["file_read"](file)["revision"]
        id = tools["file_edit"](file, "original", "approved", revision)["id"]
        state = Path(os.environ["L1NYUX_PROJECT_STATE"])
        decide(state, id)
        (state / "last-id.txt").write_text(id)
        tools["command_poll"](id)
        raise AssertionError("The process should have exited in the injected filesystem call")
    verify(*(Path(path).resolve() for path in sys.argv[1:4]))
