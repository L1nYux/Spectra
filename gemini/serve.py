"""Single-machine LSM profile for Gemini's native Custom Apps."""
from hashlib import sha256
from pathlib import Path
from tempfile import NamedTemporaryFile
from threading import Lock, RLock, Thread
from functools import wraps
from datetime import datetime, timezone
from contextlib import asynccontextmanager
from uuid import uuid4
import fnmatch
import base64
import subprocess
import time
import difflib
import shutil
import pathspec
from urllib.parse import quote, urlsplit
import os
import json
import re
import stat
from typing import Literal

from comfy_bridge import Client as ComfyClient, TOOLS as COMFY_TOOLS, save_new_file
from codex_gemini import GeminiCodex, oauth_owner

from mcp.server.fastmcp import FastMCP
from mcp.server.transport_security import TransportSecuritySettings
from mcp.types import AudioContent, BlobResourceContents, CallToolResult, EmbeddedResource, ImageContent, ToolAnnotations
from starlette.applications import Starlette
from starlette.responses import JSONResponse, Response
from starlette.routing import Mount, Route
from pydantic import StrictInt
import uvicorn
from local_shell_mcp import oauth
from local_shell_mcp.auth import AuthMiddleware, RequestBodyLimitMiddleware, current_principal, require_scopes
from local_shell_mcp.settings import get_settings, validate_public_oauth_configuration

MAX_TEXT = 256 * 1024
MAX_MEDIA = 16 * 1024 * 1024
MEDIA_TYPES = {
    ".jpg": "image/jpeg", ".jpeg": "image/jpeg", ".png": "image/png", ".gif": "image/gif", ".webp": "image/webp",
    ".mp4": "video/mp4", ".webm": "video/webm", ".mov": "video/quicktime",
    ".wav": "audio/wav", ".mp3": "audio/mpeg", ".pdf": "application/pdf",
}
MAX_ENTRIES = 250
SCOPES = ("shell:read", "shell:write")
BLOCKED = {
    "node_modules", "__pycache__", "credentials", "secrets", "vendor",
    "workspace.json", "workspace.json.bak", "startup.txt",
}
KEY_TYPES = {".key", ".pem", ".pfx", ".p12", ".kdbx", ".p7b", ".ppk"}
DEVICE = re.compile(r"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(?:\.|$)", re.I)


def visible(name):
    lower = name.lower()
    return (
        bool(name) and not name.startswith(".") and not name.endswith((" ", "."))
        and lower not in BLOCKED and not DEVICE.match(name)
        and not re.search(r'[<>:"/\\|?*\x00-\x1f]', name)
        and Path(lower).suffix not in KEY_TYPES
        and not lower.startswith(("id_rsa", "id_ed25519", "id_ecdsa", "credentials.", "secrets."))
    )


def ordinary(path, check_hidden=True):
    info = path.lstat()
    flags = getattr(info, "st_file_attributes", 0)
    if path.is_symlink() or flags & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0):
        raise ValueError("Links and redirected folders are outside this workspace interface.")
    if check_hidden and flags & (getattr(stat, "FILE_ATTRIBUTE_HIDDEN", 0) | getattr(stat, "FILE_ATTRIBUTE_SYSTEM", 0)):
        raise ValueError("Hidden and system files are unavailable.")
    if stat.S_ISREG(info.st_mode) and info.st_nlink != 1:
        raise ValueError("Files with multiple hard links are unavailable.")
    if not (stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode)):
        raise ValueError("Only ordinary files and directories are supported.")
    return info


class Workspace:
    def __init__(self, root, identity=""):
        root = Path(root)
        if not root.is_absolute() or root == Path(root.anchor):
            raise ValueError("Select an absolute project directory below the drive root.")
        self.root = root
        self.identity = identity.encode("ascii")
        for directory in reversed(root.parents):
            ordinary(directory, check_hidden=False)
        ordinary(root)
        self.lock = Lock()

    def revision(self, data):
        return sha256(self.identity + data).hexdigest()

    def path(self, relative, directory=False, create=False):
        parts = relative.replace("\\", "/").split("/")
        if relative == "." and directory:
            ordinary(self.root)
            return self.root
        if not all(visible(part) for part in parts):
            raise ValueError("Use a visible project-relative path.")
        target = self.root
        ordinary(target)
        for index, part in enumerate(parts):
            target /= part
            try:
                info = ordinary(target)
            except FileNotFoundError:
                if create:
                    return self.root.joinpath(*parts)
                raise ValueError("The project path does not exist.") from None
            if (directory or index < len(parts) - 1) and not stat.S_ISDIR(info.st_mode):
                raise ValueError("The requested project directory does not exist.")
        if not directory and not stat.S_ISREG(info.st_mode):
            raise ValueError("Select a project text file.")
        return target

    def ensure_parent(self, target):
        pending = []
        current = target.parent
        while current != self.root:
            pending.append(current)
            current = current.parent
        for folder in reversed(pending):
            folder.mkdir(exist_ok=True)
            ordinary(folder)

    def list(self, path="."):
        folder = self.path(path, directory=True)
        entries = []
        for item in folder.iterdir():
            if not visible(item.name):
                continue
            try:
                info = ordinary(item)
            except (ValueError, OSError):
                continue
            entries.append({
                "path": item.relative_to(self.root).as_posix(),
                "kind": "directory" if stat.S_ISDIR(info.st_mode) else "file",
            })
            if len(entries) > MAX_ENTRIES:
                break
        entries.sort(key=lambda item: (item["kind"], item["path"].casefold()))
        return {"entries": entries[:MAX_ENTRIES], "truncated": len(entries) > MAX_ENTRIES}

    @staticmethod
    def read_bytes(target):
        with target.open("rb") as stream:
            return Workspace.read_text_stream(stream)

    @staticmethod
    def read_text_stream(stream):
        data = stream.read(MAX_TEXT + 1)
        if len(data) > MAX_TEXT or b"\x00" in data:
            raise ValueError("Only UTF-8 project text up to 256 KiB is supported.")
        try:
            data.decode("utf-8-sig")
        except UnicodeDecodeError:
            raise ValueError("The file is not UTF-8 text.") from None
        return data

    def read(self, path, start_line=1, end_line=None):
        with self.lock:
            data = self.read_bytes(self.path(path))
        lines = data.decode("utf-8-sig").splitlines(keepends=True)
        if start_line < 1 or (end_line is not None and end_line < start_line):
            raise ValueError("Use a valid inclusive line range.")
        return {"path": path, "text": "".join(lines[start_line-1:end_line]),
                "lines": len(lines), "revision": self.revision(data)}

    def write(self, path, content, revision, before=None):
        with self.lock:
            new_file = revision == "new"
            target = self.path(path, create=new_file)
            exists = target.exists()
            if exists == new_file:
                raise ValueError("The file changed. Read it again before editing.")
            original = self.read_bytes(target) if exists else b""
            if exists and self.revision(original) != revision:
                raise ValueError("The file changed. Read it again before editing.")
            if before is not None:
                text = original.decode("utf-8-sig")
                if not before or text.count(before) != 1:
                    raise ValueError("The old text must match exactly once.")
                content = text.replace(before, content, 1)
            data = content.encode("utf-8-sig" if original.startswith(b"\xef\xbb\xbf") else "utf-8")
            if len(data) > MAX_TEXT or b"\x00" in data:
                raise ValueError("Only UTF-8 project text up to 256 KiB is supported.")
            temp = None
            try:
                self.ensure_parent(target)
                with NamedTemporaryFile(dir=target.parent, prefix=".l1nyux-", delete=False) as stream:
                    temp = Path(stream.name)
                    stream.write(data)
                    stream.flush()
                    os.fsync(stream.fileno())
                if exists:
                    if self.revision(self.read_bytes(self.path(path))) != revision:
                        raise ValueError("The file changed. Read it again before editing.")
                    os.replace(temp, target)
                elif os.name == "nt":
                    os.rename(temp, target)
                else:
                    os.link(temp, target)
            finally:
                if temp is not None:
                    temp.unlink(missing_ok=True)
            return {"path": path, "revision": self.revision(data), "bytes": len(data)}

    def walk(self, path=".", *, check=None, read_ignore=None):
        root = self.path(path, directory=True)
        ignore = pathspec.GitIgnoreSpec.from_lines([])
        gitignore = self.root / ".gitignore"
        if gitignore.exists():
            ordinary(gitignore, check_hidden=False)
            data = (read_ignore or self.read_bytes)(gitignore)
            ignore = pathspec.GitIgnoreSpec.from_lines(data.decode("utf-8-sig").splitlines())
        count = 0
        for folder, dirs, files in os.walk(root, followlinks=False):
            def allowed(name, directory):
                if check is not None:
                    check()
                item = Path(folder) / name
                try:
                    ordinary(item)
                    return visible(name) and not ignore.match_file(item.relative_to(self.root).as_posix() + ("/" if directory else ""))
                except (OSError, ValueError):
                    return False
            dirs[:] = sorted(d for d in dirs if allowed(d, True))
            for name in sorted(files):
                if allowed(name, False):
                    count += 1
                    if count > 20000:
                        raise ValueError("Search exceeds 20000 files; narrow the directory.")
                    yield (Path(folder) / name).relative_to(self.root).as_posix()

    def glob(self, pattern, path=".", max_results=200):
        if not 1 <= max_results <= 1000 or len(pattern) > 512:
            raise ValueError("Use a bounded pattern and 1..1000 results.")
        matches = []
        for name in self.walk(path):
            if fnmatch.fnmatchcase(name, pattern) or (pattern.startswith("**/") and fnmatch.fnmatchcase(name, pattern[3:])):
                matches.append(name)
                if len(matches) > max_results:
                    break
        return {"paths": matches[:max_results], "truncated": len(matches) > max_results}

    def search(self, query, path=".", is_regex=False, glob=None, case_sensitive=False, max_results=100):
        if not query or len(query) > 256 or not 1 <= max_results <= 1000:
            raise ValueError("Use a nonempty query up to 256 characters and 1..1000 results.")
        # Accept a deliberately small regular language: no grouping, repetition,
        # backreferences or lookarounds. This avoids unbounded regex backtracking.
        if is_regex and re.search(r"[(){}*+\\]", query):
            raise ValueError("Regex groups, repetition and backreferences are unavailable; use a literal search.")
        pattern = re.compile(query if is_regex else re.escape(query), 0 if case_sensitive else re.I)
        matches = []
        for name in self.walk(path):
            if glob and not fnmatch.fnmatchcase(name, glob):
                continue
            try:
                lines = self.read_bytes(self.path(name)).decode("utf-8-sig").splitlines()
            except (ValueError, OSError):
                continue
            for number, line in enumerate(lines, 1):
                if pattern.search(line):
                    matches.append({"path": name, "line": number, "text": line[:2000]})
                    if len(matches) > max_results:
                        return {"matches": matches[:max_results], "truncated": True}
        return {"matches": matches, "truncated": False}

    def delete(self, path, revision):
        with self.lock:
            target = self.path(path)
            if self.revision(self.read_bytes(target)) != revision:
                raise ValueError("The file changed. Read it again before deleting.")
            target.unlink()
            return {"path": path, "deleted": True}

    def move(self, path, destination, revision):
        with self.lock:
            source = self.path(path)
            if self.revision(self.read_bytes(source)) != revision:
                raise ValueError("The file changed. Read it again before moving.")
            target = self.path(destination, create=True)
            if target.exists():
                raise ValueError("The destination already exists.")
            self.ensure_parent(target)
            # Windows rename is no-clobber; never use os.replace for moves.
            if os.name == "nt":
                os.rename(source, target)
            else:
                os.link(source, target)
                source.unlink()
            return {"path": destination, "revision": revision}


def atomic_json(path, value):
    atomic_bytes(path, json.dumps(value).encode("utf-8"))


def atomic_bytes(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = None
    try:
        with NamedTemporaryFile(dir=path.parent, prefix=".queue-", delete=False) as stream:
            temp = Path(stream.name)
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temp, path)
    finally:
        if temp:
            temp.unlink(missing_ok=True)


def run_command(executable, args, cwd, timeout_sec=30, limit=65536):
    if not isinstance(args, list) or not all(isinstance(a, str) and "\x00" not in a for a in args):
        raise ValueError("args must be a string array.")
    if not 1 <= timeout_sec <= 120 or not executable or any(c in executable for c in "\x00\r\n"):
        raise ValueError("Invalid executable or timeout (1..120 seconds).")
    started = time.monotonic()
    approved_env = {name: value for name, value in os.environ.items() if name.upper() in {
        "PATH", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "TEMP", "TMP", "LANG", "PATHEXT",
        "PROGRAMFILES", "PROGRAMFILES(X86)", "COMSPEC", "NUMBER_OF_PROCESSORS",
    }}
    proc = subprocess.Popen([executable, *args], cwd=cwd, shell=False, stdin=subprocess.DEVNULL, env=approved_env,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    buffers = [bytearray(), bytearray()]
    truncated = [False]
    def drain(stream, data):
        while chunk := stream.read(4096):
            remaining = max(0, limit - len(data))
            data.extend(chunk[:remaining])
            if len(chunk) > remaining:
                truncated[0] = True
    threads = [Thread(target=drain, args=(s, b), daemon=True) for s, b in zip((proc.stdout, proc.stderr), buffers)]
    for thread in threads:
        thread.start()
    timed_out = False
    try:
        proc.wait(timeout=timeout_sec)
    except subprocess.TimeoutExpired:
        timed_out = True
        if os.name == "nt":
            subprocess.run([str(Path(os.environ["SystemRoot"]) / "System32/taskkill.exe"), "/PID", str(proc.pid), "/T", "/F"], capture_output=True, timeout=10)
        else:
            proc.kill()
        proc.wait(timeout=10)
    for thread in threads:
        thread.join(timeout=2)
    stdout = buffers[0].decode("utf-8", errors="replace")
    stderr = buffers[1].decode("utf-8", errors="replace")
    joined = (stdout + stderr).encode("utf-8")
    if len(joined) > limit:
        truncated[0] = True
        stdout = stdout.encode("utf-8")[:limit].decode("utf-8", errors="ignore")
        stderr = stderr.encode("utf-8")[:max(0, limit-len(stdout.encode("utf-8")))].decode("utf-8", errors="ignore")
    return {"exit_code": proc.returncode, "stdout": stdout, "stderr": stderr,
            "truncated": truncated[0], "timed_out": timed_out, "duration_ms": int((time.monotonic()-started)*1000)}


def build_app(*, codex_isolation=None, on_stop=None):
    settings = get_settings()
    validate_public_oauth_configuration(settings)
    if (settings.auth_mode != "oauth" or settings.auth_bypass_localhost
            or not settings.require_auth_for_mcp_discovery or settings.host != "127.0.0.1"):
        raise RuntimeError("Gemini requires OAuth on a loopback listener.")
    project_state = os.environ.get("L1NYUX_PROJECT_STATE")
    state = Path(project_state) if project_state else None
    workspace = Workspace(settings.workspace_root)
    project_lock = RLock()
    approval_required = os.environ.get("L1NYUX_REQUIRE_WRITE_APPROVAL") == "1"
    file_requests = {}

    def scope():
        data = json.loads((state / "project-scope.json").read_text(encoding="utf-8-sig"))
        selected = next((p for p in data["Projects"] if p["Id"] == data["Active"]), {})
        return {"id": selected.get("Id"), "name": selected.get("Name"),
                "path": selected.get("Path"), "revision": data["Version"]}, data["Projects"]

    def current(project_rev=None):
        if state is None:
            return workspace
        active, _ = scope()
        if not active["path"]:
            raise ValueError("Choose an active project in Harness.")
        if project_rev is not None and project_rev != active["revision"]:
            raise ValueError("The active project changed. Call project_list and recheck the work.")
        return Workspace(active["path"], active["revision"])
    oauth.ALL_OAUTH_SCOPES = SCOPES
    origin = urlsplit(settings.public_base_url)
    mcp = FastMCP(
        "L1nyux Workspace (LSM)", stateless_http=True, json_response=True,
        instructions="Read the approved workspace first. Confirm scope, use small revision-checked edits, and report changes and verification.",
        transport_security=TransportSecuritySettings(
            enable_dns_rebinding_protection=True,
            allowed_hosts=[origin.netloc, f"127.0.0.1:{settings.port}"],
            allowed_origins=["https://gemini.google.com", "https://www.google.com", settings.public_base_url],
        ),
    )
    read_only = ToolAnnotations(readOnlyHint=True, destructiveHint=False, idempotentHint=True, openWorldHint=False)
    write = ToolAnnotations(readOnlyHint=False, destructiveHint=True, idempotentHint=False, openWorldHint=False)

    def check(scope):
        user = current_principal()
        if user is None:
            raise ValueError("OAuth authorization is required.")
        require_scopes(user, [scope])
        return user

    audit_lock = Lock()
    command_lock = project_lock
    command_results = {}

    def diff_stats(before, after):
        a, b = before.splitlines(), after.splitlines()
        if len(a) * len(b) > 2000000:
            return {"added": len(b), "deleted": len(a)}
        changes = difflib.SequenceMatcher(None, a, b).get_opcodes()
        return {"added": sum(j2-j1 for tag, _, _, j1, j2 in changes if tag != "equal"),
                "deleted": sum(i2-i1 for tag, i1, i2, _, _ in changes if tag != "equal")}

    def write_audit(active, tool, path, status, stats=None):
        try:
            record = {"ts": datetime.now(timezone.utc).isoformat(), "tool": tool,
                      "project_id": active["id"], "project_name": active["name"], "path": path,
                      "status": status, "summary": tool + ": " + status, "diff_stats": stats}
            log = Path(os.environ["LOCAL_SHELL_MCP_AUDIT_LOG_PATH"])
            log.parent.mkdir(parents=True, exist_ok=True)
            with audit_lock, log.open("a", encoding="utf-8") as stream:
                stream.write(json.dumps(record) + "\n")
                stream.flush()
                os.fsync(stream.fileno())
        except (OSError, ValueError, KeyError):
            pass

    def audited(function):
        @wraps(function)
        def invoke(*args, **kwargs):
            status = "error"
            result = None
            before = ""
            try:
                if function.__name__ in {"file_write", "file_edit", "file_delete"}:
                    check("shell:write")
                    try:
                        before = current().read(kwargs.get("path", ""))["text"]
                    except (ValueError, OSError):
                        pass
                result = function(*args, **kwargs)
                status = result.get("status", "ok") if isinstance(result, dict) else "ok"
                return result
            except ValueError:
                status = "denied"
                raise
            finally:
                try:
                    active = scope()[0] if state else {"id": "workspace", "name": workspace.root.name}
                    stats = None
                    if status == "ok" and function.__name__ in {"file_write", "file_edit", "file_delete"}:
                        after = "" if function.__name__ == "file_delete" else current().read(kwargs.get("path", ""))["text"]
                        stats = diff_stats(before, after)
                    write_audit(active, function.__name__, kwargs.get("path"), status, stats)
                except (OSError, ValueError, KeyError):
                    pass
        return invoke

    def codex_project():
        active, _ = scope()
        return Workspace(active["path"], active["revision"]), active["id"], active["revision"]

    codex_directory = os.environ.get("SPECTRA_CODEX_DIRECTORY")
    codex = GeminiCodex(Path(codex_directory), state, os.environ.get("L1NYUX_INSTANCE", "standalone"),
                        codex_project, atomic_json, codex_isolation, on_stop) if state and codex_directory else None

    def codex_call(permission, operation, *args):
        owner = oauth_owner(check(permission))
        if codex is None:
            return {"status": "local_unavailable", "reason": "Start the bridge from Spectra with an active project."}
        return codex.call(operation, owner, *args)

    codex_submit = ToolAnnotations(readOnlyHint=False, destructiveHint=False, idempotentHint=True, openWorldHint=True)
    codex_stop = ToolAnnotations(readOnlyHint=False, destructiveHint=False, idempotentHint=True, openWorldHint=False)

    @mcp.tool(annotations=codex_submit, structured_output=True)
    @audited
    def codex_dispatch(request_id: str, title: str, prompt: str) -> dict[str, object]:
        """Request a read-only Codex review of the active project. Use a unique request_id and reuse it for retries.
        Approve the full prompt in Spectra, then use codex_status with the returned job_id."""
        return codex_call("shell:write", "submit", request_id, title, prompt)

    @mcp.tool(annotations=read_only, structured_output=True)
    @audited
    def codex_status(job_id: str, after_seq: StrictInt = 0) -> dict[str, object]:
        """Read the latest round and bounded summary. Poll briefly and use next_seq to fetch later events."""
        return codex_call("shell:read", "status", job_id, after_seq)

    @mcp.tool(annotations=codex_submit, structured_output=True)
    @audited
    def codex_followup(job_id: str, request_id: str, expected_round: StrictInt, prompt: str) -> dict[str, object]:
        """Request one follow-up in the completed Codex thread. This requires a new desktop approval."""
        return codex_call("shell:write", "followup", job_id, request_id, expected_round, prompt)

    @mcp.tool(annotations=codex_stop, structured_output=True)
    @audited
    def codex_cancel(job_id: str, expected_round: StrictInt) -> dict[str, object]:
        """Cancel a pending round or request a stop. Poll codex_status for a running round's terminal state."""
        return codex_call("shell:write", "cancel", job_id, expected_round)

    if state is not None:
        @mcp.tool(annotations=read_only, structured_output=True)
        @audited
        def project_list() -> dict[str, object]:
            """List user-registered project names and the active project revision."""
            check("shell:read")
            active, all_projects = scope()
            return {"active_id": active["id"], "active_name": active["name"], "project_rev": active["revision"],
                    "projects": [{"id": p["Id"], "name": p["Name"]} for p in all_projects]}

        @mcp.tool(annotations=write, structured_output=True)
        @audited
        def project_select(id: str) -> dict[str, object]:
            """Request a registered project by id. Harness asks the user to approve the switch locally."""
            check("shell:write")
            active, all_projects = scope()
            match = next((p for p in all_projects if p["Id"] == id), None)
            if match is None:
                raise ValueError("Use a project id from project_list.")
            if id == active["id"]:
                return {"status": "already_active", "name": match["Name"]}
            with project_lock:
                request = state / "project-request.json"
                if request.exists():
                    return {"status": "pending", "message": "Harness already has a project-switch request."}
                temp = request.with_suffix(".tmp")
                temp.write_text(json.dumps({"id": id}), encoding="utf-8")
                os.replace(temp, request)
            return {"status": "pending", "name": match["Name"], "message": "Approve the request in Harness before proceeding."}

    @mcp.tool(annotations=read_only, structured_output=True)
    @audited
    def file_list(path: str = ".") -> dict[str, object]:
        """List one directory in the selected local engineering project."""
        check("shell:read")
        return current().list(path)

    @mcp.tool(annotations=read_only, structured_output=True)
    @audited
    def file_read(path: str, start_line: int = 1, end_line: int | None = None) -> dict[str, object]:
        """Read UTF-8 project text and its current revision. Line numbers start at 1."""
        check("shell:read")
        return current().read(path, start_line, end_line)

    @mcp.tool(annotations=read_only)
    @audited
    def file_read_media(path: str) -> CallToolResult:
        """Read an image, audio, video or PDF from the active project, up to 16 MiB. Videos and PDFs are embedded resources."""
        check("shell:read")
        workspace = current()
        with workspace.lock:
            target = workspace.path(path)
            mime = MEDIA_TYPES.get(target.suffix.lower())
            if not mime:
                raise ValueError("Choose a supported image, video, MP3, WAV or PDF.")
            with target.open("rb") as stream:
                data = stream.read(MAX_MEDIA + 1)
        if not data or len(data) > MAX_MEDIA:
            raise ValueError("Select a nonempty file up to 16 MiB, or upload the original in Gemini.")
        encoded = base64.b64encode(data).decode("ascii")
        if mime.startswith("image/"):
            part = ImageContent(type="image", mimeType=mime, data=encoded)
        elif mime.startswith("audio/"):
            part = AudioContent(type="audio", mimeType=mime, data=encoded)
        else:
            relative = target.relative_to(workspace.root).as_posix()
            resource = BlobResourceContents(uri="workspace://project/" + quote(relative), mimeType=mime, blob=encoded)
            part = EmbeddedResource(type="resource", resource=resource)
        return CallToolResult(content=[part])

    @mcp.tool(annotations=write, structured_output=True)
    @audited
    def file_write(path: str, content: str, revision: str, project_rev: str | None = None) -> dict[str, object]:
        """Create a text file with revision 'new' and project_rev from project_list, or replace using file_read's revision."""
        check("shell:write")
        if state is not None and revision == "new" and not project_rev:
            raise ValueError("Call project_list for project_rev before creating a file.")
        with project_lock:
            if approval_required:
                return queue_file("file_write", path, revision, project_rev, content=content)
            return current(project_rev).write(path, content, revision)

    @mcp.tool(annotations=write, structured_output=True)
    @audited
    def file_edit(path: str, old_text: str, new_text: str, revision: str) -> dict[str, object]:
        """Replace one unique exact span using the revision from a current file_read."""
        check("shell:write")
        with project_lock:
            if approval_required:
                return queue_file("file_edit", path, revision, content=new_text, old_text=old_text)
            return current().write(path, new_text, revision, old_text)

    @mcp.tool(annotations=read_only, structured_output=True)
    @audited
    def file_glob(pattern: str, path: str = ".", max_results: int = 200) -> dict[str, object]:
        """Find visible, nonignored project files by glob, without following links."""
        check("shell:read")
        return current().glob(pattern, path, max_results)

    @mcp.tool(annotations=read_only, structured_output=True)
    @audited
    def file_search(query: str, path: str = ".", is_regex: bool = False, glob: str | None = None,
                    case_sensitive: bool = False, max_results: int = 100) -> dict[str, object]:
        """Search UTF-8 files with bounded literal or simple regular expressions."""
        check("shell:read")
        return current().search(query, path, is_regex, glob, case_sensitive, max_results)

    def git(args):
        root = current().root
        marker = root / ".git"
        if not marker.is_dir():
            raise ValueError("Select the root of an ordinary Git checkout.")
        ordinary(marker, check_hidden=False)
        exe = shutil.which("git.exe" if os.name == "nt" else "git")
        if not exe:
            raise ValueError("Git is unavailable.")
        return run_command(str(Path(exe).resolve()), ["--no-pager", "--literal-pathspecs", "-c", "core.fsmonitor=false", *args], root, 10, 128*1024)

    @mcp.tool(annotations=read_only, structured_output=True)
    @audited
    def git_status() -> dict[str, object]:
        """Read repository status without running shell commands."""
        check("shell:read")
        return git(["status", "--short", "--untracked-files=normal"])

    @mcp.tool(annotations=read_only, structured_output=True)
    @audited
    def git_diff(path: str | None = None, staged: bool = False) -> dict[str, object]:
        """Read a bounded diff; external diff programs and text conversion are disabled."""
        check("shell:read")
        if path:
            current().path(path)
        flags = ["--no-ext-diff", "--no-textconv", "--no-renames", *(["--cached"] if staged else [])]
        if not path:
            names = git(["diff", "--name-only", "-z", *flags])
            if names["exit_code"] or names["truncated"]:
                return names
            pieces = []
            for name in names["stdout"].split("\0"):
                if not name:
                    continue
                try:
                    current().path(name)
                    pieces.append(name)
                except (ValueError, OSError):
                    pass
            if not pieces:
                return {"stdout": "", "stderr": "", "exit_code": 0, "truncated": False, "duration_ms": names["duration_ms"]}
        else:
            pieces = [path]
        return git(["diff", *flags, "--", *pieces])

    @mcp.tool(annotations=write, structured_output=True)
    @audited
    def file_delete(path: str, revision: str) -> dict[str, object]:
        """Delete one visible text file using its current revision. No recursive deletion."""
        check("shell:write")
        with project_lock:
            if approval_required:
                return queue_file("file_delete", path, revision)
            return current().delete(path, revision)

    @mcp.tool(annotations=write, structured_output=True)
    @audited
    def file_move(path: str, destination: str, revision: str) -> dict[str, object]:
        """Move a revision-checked text file to a new project-relative path; never overwrite."""
        check("shell:write")
        with project_lock:
            if approval_required:
                return queue_file("file_move", path, revision, destination=destination)
            return current().move(path, destination, revision)

    def command_state():
        directory = state or Path(os.environ["LOCAL_SHELL_MCP_STATE_DIR"])
        directory.mkdir(parents=True, exist_ok=True)
        return directory

    def comfy_connection():
        config_path = os.environ.get("SPECTRA_COMFY_SETTINGS")
        config = json.loads(Path(config_path).read_text(encoding="utf-8")) if config_path and Path(config_path).exists() else {}
        if not config.get("Gemini", True):
            raise ValueError("Gemini 模式的 ComfyUI 连接已禁用。")
        return ComfyClient(config.get("Url", "http://127.0.0.1:8188"))

    def comfy_read(path, maximum):
        target = current().path(path)
        with target.open("rb") as stream:
            data = stream.read(maximum + 1)
        if not data or len(data) > maximum:
            raise ValueError("文件为空或超过大小限制。")
        return data

    def comfy_save(path, data):
        target = current().path(path, create=True)
        # Parent must already exist; no implicit directory creation by a download.
        if not target.parent.is_dir():
            raise ValueError("请先创建下载目标的父目录。")
        save_new_file(target, data)

    @mcp.tool(annotations=read_only, structured_output=True, description=COMFY_TOOLS[0]["description"])
    @audited
    def comfyui_query(action: Literal["status", "nodes", "models", "queue", "history"], name: str = "",
                      prompt_id: str = "", limit: int = 20) -> dict[str, object]:
        check("shell:read")
        return comfy_connection().execute("comfyui_query", {"action": action, "name": name, "prompt_id": prompt_id, "limit": limit})

    @mcp.tool(annotations=write, structured_output=True, description=COMFY_TOOLS[1]["description"])
    @audited
    def comfyui_control(action: Literal["run", "cancel", "interrupt", "free", "upload", "download"],
                        workflow: dict | None = None, path: str = "", overrides: dict | None = None,
                        prompt_id: str = "", filename: str = "", subfolder: str = "", destination: str = "") -> dict[str, object]:
        check("shell:write")
        with command_lock:
            connection = comfy_connection()
            args = {"action": action, "path": path, "prompt_id": prompt_id, "filename": filename,
                    "subfolder": subfolder, "destination": destination}
            if workflow is not None:
                args["workflow"] = workflow
            if overrides is not None:
                args["overrides"] = overrides
            if action == "run" and path:
                if workflow:
                    raise ValueError("workflow 与 path 须二选一。")
                args["workflow"] = json.loads(comfy_read(path, 1024 * 1024).decode("utf-8-sig"))
                args.pop("path")
            if action == "download":
                target = current().path(destination, create=True)
                if target.exists() or not target.parent.is_dir():
                    raise ValueError("下载目标须为已有项目目录中的新文件。")
            if action == "upload":
                # Bind approval to these exact source bytes, not just a mutable path.
                source_hash = sha256(comfy_read(path, 16 * 1024 * 1024)).hexdigest()
            else:
                source_hash = None
            if len(json.dumps(args).encode("utf-8")) > 1024 * 1024:
                raise ValueError("请求超过审批队列大小限制，请缩小工作流。")
            id = enqueue("comfyui_control", "ComfyUI · " + action,
                         {"tool": "comfyui_control", "url": connection.url, "arguments": args, "source_hash": source_hash})
            return {"id": id, "status": "pending", "message": "Approve in Spectra, then call command_poll(id)."}

    def comfy_action(request):
        detail = request["detail"]
        connection = comfy_connection()
        if connection.url != detail["url"]:
            raise ValueError("ComfyUI 地址在审批后已改变，请重新申请。")
        args = detail["arguments"]
        if args.get("action") == "upload":
            data = comfy_read(args["path"], 16 * 1024 * 1024)
            if sha256(data).hexdigest() != detail.get("source_hash"):
                raise ValueError("上传文件在审批后已改变，请重新申请。")
            reader = lambda _path, _maximum: data
        else:
            reader = comfy_read
        return connection.execute("comfyui_control", args, reader, comfy_save)

    def active_scope():
        return scope()[0] if state else {"id": "workspace", "revision": "workspace"}

    def enqueue(kind, summary, detail):
        queue_path = command_state() / "pending-approvals.json"
        queue = json.loads(queue_path.read_text(encoding="utf-8")) if queue_path.exists() else []
        cutoff = time.time() - 3600
        kept = []
        pruned = False
        for item in queue:
            expired = False
            try:
                created = datetime.fromisoformat(str(item.get("created_at", "")))
                if created.tzinfo is None:
                    created = created.replace(tzinfo=timezone.utc)
                if created.timestamp() < cutoff:
                    expired = True
            except ValueError:
                pass
            if expired:
                pruned = True
                file_requests.pop(item.get("id"), None)
            else:
                kept.append(item)
        if pruned:
            queue = kept
            atomic_json(queue_path, queue)
        if len(queue) >= 100:
            raise ValueError("Approval queue is full.")
        active = active_scope()
        request = {"id": uuid4().hex, "kind": kind, "project_id": active["id"],
                   "project_rev": active["revision"], "summary": summary, "detail": detail,
                   "created_at": datetime.now(timezone.utc).isoformat()}
        queue.append(request)
        atomic_json(queue_path, queue)
        return request["id"]

    def queue_file(tool, path, revision, project_rev=None, **arguments):
        ws = current(project_rev)
        old = ""
        if revision != "new":
            before = ws.read(path)
            if before["revision"] != revision:
                raise ValueError("The file changed. Read it again before editing.")
            old = before["text"]
        elif not all(visible(part) for part in path.replace("\\", "/").split("/")):
            raise ValueError("Use a visible project-relative path.")
        elif (ws.root / path).exists():
            raise ValueError("The file changed. Read it again before editing.")
        content = arguments.get("content", "")
        if tool == "file_edit":
            original = arguments["old_text"]
            if not original or old.count(original) != 1:
                raise ValueError("The old text must match exactly once.")
            content = old.replace(original, content, 1)
        if len(content.encode("utf-8")) > MAX_TEXT:
            raise ValueError("Only UTF-8 project text up to 256 KiB is supported.")
        destination = arguments.get("destination")
        if destination and not all(visible(part) for part in destination.replace("\\", "/").split("/")):
            raise ValueError("Use a visible project-relative destination.")
        old_lines, new_lines = old.splitlines(), content.splitlines()
        if len(old_lines) * len(new_lines) > 2000000:
            raise ValueError("The change is too large to review in one approval.")
        preview = "" if tool == "file_move" else "\n".join(difflib.unified_diff(
            old_lines, new_lines, fromfile=path, tofile=path, lineterm=""))
        if len(preview) > MAX_TEXT:
            raise ValueError("The change is too large to review in one approval.")
        id = enqueue("file_write", tool + " · " + path, {"tool": tool, "path": path, "destination": destination, "diff": preview})
        file_requests[id] = (tool, path, revision, arguments)
        return {"id": id, "status": "pending", "message": "Approve in Harness, then call command_poll(id)."}

    def file_action(id, request):
        if id not in file_requests:
            raise ValueError("File approval expired when the sidecar restarted. Request it again.")
        tool, path, revision, args = file_requests.pop(id)
        ws = current(request["project_rev"] if state else None)
        prior = b"" if revision == "new" else ws.read_bytes(ws.path(path))
        if revision != "new" and ws.revision(prior) != revision:
            raise ValueError("The file changed after approval. Read it again.")
        names = [(path, revision == "new", prior)]
        if tool == "file_move":
            names.append((args["destination"], True, b""))
        checkpoint = command_state() / "checkpoints" / id
        entries = []
        for number, (name, new, data) in enumerate(names):
            backup = f"{number}.bin"
            atomic_bytes(checkpoint / backup, data)
            entries.append({"Path": name, "Backup": backup, "BeforeHash": sha256(data).hexdigest(), "WasNew": new, "AfterHash": None})
        manifest = {"checkpoint_id": id, "project_id": request["project_id"], "files": entries,
                    "created_at": datetime.now(timezone.utc).isoformat()}
        if tool in ("file_edit", "file_write"):
            result = ws.write(path, args["content"], revision, args.get("old_text"))
        elif tool == "file_delete":
            result = ws.delete(path, revision)
        else:
            result = ws.move(path, args["destination"], revision)
        after = b""
        for entry in entries:
            if (tool == "file_delete" or tool == "file_move") and entry["Path"] == path:
                continue
            after = ws.read_bytes(ws.path(entry["Path"]))
            entry["AfterHash"] = sha256(after).hexdigest()
        atomic_json(checkpoint / "manifest.json", manifest)
        stats = None if tool == "file_move" else diff_stats(prior.decode("utf-8-sig"), after.decode("utf-8-sig"))
        return {"id": id, "status": "ok", "checkpoint_id": id, "tool": tool, **result}, stats

    @mcp.tool(annotations=write, structured_output=True)
    @audited
    def command_run(executable: str, args: list[str], timeout_sec: int = 30) -> dict[str, object]:
        """Queue an exact executable/argument array for desktop approval. Never runs before approval."""
        check("shell:write")
        if not executable or not 1 <= timeout_sec <= 120 or any("\x00" in a for a in [executable, *args]):
            raise ValueError("Invalid executable, args or timeout.")
        resolved = shutil.which(executable) if not Path(executable).is_absolute() else executable
        if not resolved:
            raise ValueError("Executable was not found. Use a trusted executable path.")
        executable = str(Path(resolved).resolve(strict=True))
        if executable.startswith(("\\\\", "//")) or not Path(executable).is_file() or (os.name == "nt" and Path(executable).suffix.casefold() != ".exe"):
            raise ValueError("Use a native executable; shell script wrappers are not accepted.")
        ordinary(Path(executable))
        ws = current()
        with command_lock:
            id = enqueue("command_run", "Run " + executable,
                         {"executable": executable, "args": args, "cwd": str(ws.root), "timeout_sec": timeout_sec})
        return {"id": id, "status": "pending", "message": "Approve in Harness, then call command_poll(id)."}

    @mcp.tool(annotations=write, structured_output=True)
    def command_poll(id: str) -> dict[str, object]:
        """Apply one approved command or file change and return its cached result on repeat polling."""
        check("shell:write")
        run_spec = None
        with command_lock:
            if id in command_results:
                return command_results[id]
            directory = command_state()
            queue_path = directory / "pending-approvals.json"
            queue = json.loads(queue_path.read_text(encoding="utf-8")) if queue_path.exists() else []
            request = next((q for q in queue if q["id"] == id), None)
            if not request or request.get("kind") not in ("command_run", "file_write", "comfyui_control"):
                raise ValueError("Unknown or already consumed approval id.")
            decision_path = directory / "approval-decisions.json"
            decisions = json.loads(decision_path.read_text(encoding="utf-8")) if decision_path.exists() else []
            decision = next((d for d in decisions if d.get("id") == id), None)
            if decision is None:
                return {"id": id, "status": "pending"}
            active = active_scope()
            detail = request["detail"]
            tool = detail.get("tool", "command_run")
            path = detail.get("path")
            if state:
                audit_project = next((p for p in scope()[1] if p["Id"] == request["project_id"]), {})
                audit_scope = {"id": request["project_id"], "name": audit_project.get("Name")}
            else:
                audit_scope = {"id": "workspace", "name": workspace.root.name}
            if decision.get("approved") is not True or active["id"] != request["project_id"] or active["revision"] != request["project_rev"]:
                result = {"id": id, "status": "denied", "reason": decision.get("reason", "Denied or project changed.")}
                file_requests.pop(id, None)
                atomic_json(queue_path, [q for q in queue if q["id"] != id])
                write_audit(audit_scope, tool, path, "denied")
            else:
                # Consume before execution: restarting cannot execute the command twice.
                atomic_json(queue_path, [q for q in queue if q["id"] != id])
                if request["kind"] == "comfyui_control":
                    # Consume first and cache errors too; polling must not submit twice.
                    try:
                        output = comfy_action(request)
                        result = {"id": id, "status": "ok", "result": output}
                    except Exception as error:
                        result = {"id": id, "status": "error", "error": str(error)}
                    write_audit(audit_scope, tool, path, result["status"])
                elif request["kind"] == "file_write":
                    try:
                        result, stats = file_action(id, request)
                    except Exception:
                        write_audit(audit_scope, tool, path, "error")
                        raise
                    write_audit(audit_scope, tool, path, "ok", stats)
                else:
                    ws_root = current().root
                    if str(ws_root) != detail["cwd"]:
                        write_audit(audit_scope, tool, path, "denied")
                        raise ValueError("The project path changed.")
                    run_spec = (detail["executable"], detail["args"], ws_root, detail["timeout_sec"])
            if run_spec is None:
                if len(command_results) >= 100:
                    del command_results[next(iter(command_results))]
                command_results[id] = result
                return result
        try:
            cmd_res = run_command(*run_spec)
        except Exception:
            write_audit(audit_scope, tool, path, "error")
            raise
        write_audit(audit_scope, tool, path, "ok" if cmd_res["exit_code"] == 0 and not cmd_res["timed_out"] else "error")
        result = {"id": id, "status": "ok", **cmd_res}
        with command_lock:
            if len(command_results) >= 100:
                del command_results[next(iter(command_results))]
            command_results[id] = result
            return result

    async def reject_mcp_stream(_request):
        # FastMCP opens an SSE stream on GET even in stateless JSON mode.
        # The bridge uses POST, and Cloudflare Quick Tunnels do not support SSE.
        return Response(status_code=405, headers={"Allow": "POST"})

    inner = mcp.streamable_http_app()
    @asynccontextmanager
    async def lifespan(app):
        async with inner.router.lifespan_context(app):
            if codex is None:
                yield
            else:
                async with codex.lifespan():
                    yield

    app = Starlette(
        lifespan=lifespan,
        routes=[
            Route("/healthz", lambda req: JSONResponse({"ok": True, "instance": os.environ.get("L1NYUX_INSTANCE", "")})),
            Route("/.well-known/oauth-protected-resource/mcp", oauth.oauth_protected_resource),
            Route("/mcp/.well-known/oauth-protected-resource", oauth.oauth_protected_resource),
            Route("/.well-known/oauth-protected-resource", oauth.oauth_protected_resource),
            Route("/.well-known/oauth-authorization-server", oauth.oauth_server_metadata),
            Route("/.well-known/openid-configuration", oauth.oauth_server_metadata),
            Route("/oauth/register", oauth.oauth_register, methods=["POST"]),
            Route("/oauth/authorize", oauth.oauth_authorize_get),
            Route("/oauth/authorize", oauth.oauth_authorize_post, methods=["POST"]),
            Route("/oauth/token", oauth.oauth_token, methods=["POST"]),
            Route("/mcp", reject_mcp_stream, methods=["GET"]),
            Mount("/", app=inner),
        ],
    )
    app.add_middleware(AuthMiddleware)
    app.add_middleware(RequestBodyLimitMiddleware)
    return app


if __name__ == "__main__":
    settings = get_settings()
    config = uvicorn.Config(None, host=settings.host, port=settings.port, proxy_headers=False, access_log=False)
    server = uvicorn.Server(config)
    config.app = build_app(on_stop=lambda: setattr(server, "should_exit", True))
    server.run()
