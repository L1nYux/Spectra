"""The fixed local Codex launch and the App Server's JSONL stdio transport."""

from dataclasses import dataclass
from hashlib import file_digest
import json
import os
from pathlib import Path
from queue import Empty, Full, Queue
import stat
from string import hexdigits
import subprocess
from threading import Event, Thread


MAX_FRAME = 1024 * 1024
SANDBOX_MODE = "read-only"


class LocalUnavailable(RuntimeError):
    """The local execution boundary is missing or has changed."""


class ProtocolError(RuntimeError):
    pass


class RequestRejected(ProtocolError):
    pass


def ordinary_path(value, kind):
    """Reject aliases through links, junctions, device paths and UNC shares."""
    path = Path(value)
    if not path.is_absolute() or path.anchor.startswith(("\\\\", "//")) or ".." in path.parts:
        raise ValueError("Use an absolute local path.")
    for parent in reversed(path.parents):
        check_path(parent, stat.S_ISDIR)
    info = check_path(path, kind)
    return path.resolve(strict=True), info


def check_path(path, kind):
    info = path.lstat()
    reparse = getattr(info, "st_file_attributes", 0) & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0)
    if reparse or not kind(info.st_mode):
        raise ValueError("Use an ordinary file or directory.")
    return info


def overlaps(left, right):
    return left.is_relative_to(right) or right.is_relative_to(left)


def sandbox_policy():
    # The pinned protocol's legacy policy disables writes and tool networking.
    # The local isolation backend must enforce the approved read set.
    return {"type": "readOnly", "networkAccess": False}


@dataclass(frozen=True)
class LocalCodex:
    """Only trusted local code supplies this backend.

    isolation.fingerprint(scope, launch) must return a stable, nonempty proof
    identifier or raise LocalUnavailable. It binds the effective config and
    account, tool egress restrictions, process-tree containment, and the policy
    allowing only a per-turn copy of the approved original scope.

    isolation.spawn(scope, fingerprint, launch, sha256, review_root) must recheck
    the proof, enforce that read-only copy boundary for the lifetime of all tool
    processes, and protect the verified executable against replacement through
    launch. Its Popen-like result exposes binary stdin/stdout, kill() for the
    contained tree and wait(timeout) for confirmed tree exit. Verification and
    launch must be bounded. Launch failures must clean up any partially started tree.
    A backend using a named permission profile exposes its id as permission_profile
    on the returned process. The client verifies and reapplies it on each round.
    """

    executable: Path
    sha256: str
    home: Path
    isolation: object
    create_snapshot: object

    def _launch(self, scope):
        if self.isolation is None:
            raise LocalUnavailable("Project read isolation and tool network isolation are unverified on this host.")
        try:
            if (Path(self.executable).name.casefold() != "codex.exe" or len(self.sha256) != 64
                    or any(character not in hexdigits for character in self.sha256)):
                raise ValueError
            executable, info = ordinary_path(self.executable, stat.S_ISREG)
            home, _ = ordinary_path(self.home, stat.S_ISDIR)
            root = Path(scope.root)
            if (info.st_nlink != 1 or overlaps(home, root) or executable.is_relative_to(root)):
                raise ValueError
        except (OSError, ValueError):
            raise LocalUnavailable("The pinned Codex executable or private Codex home is invalid.") from None
        # The backend supplies and validates the effective private configuration.
        # Do not carry PATH, proxy, provider, tunnel or OAuth variables from Gemini.
        env = {key: os.environ[key] for key in ("SystemRoot", "WINDIR", "SystemDrive") if key in os.environ}
        env["CODEX_HOME"] = str(home)
        return {
            "args": (str(executable), "app-server", "--listen", "stdio://"),
            "executable": str(executable), "cwd": str(home), "env": env,
            "shell": False, "stdin": subprocess.PIPE, "stdout": subprocess.PIPE,
            "stderr": subprocess.DEVNULL, "bufsize": -1, "close_fds": True,
            "creationflags": getattr(subprocess, "CREATE_NO_WINDOW", 0),
        }

    def fingerprint(self, scope):
        launch = self._launch(scope)
        isolation = self.isolation.fingerprint(scope, {**launch, "sha256": self.sha256.lower()})
        if not isinstance(isolation, str) or not isolation or len(isolation) > 256:
            raise LocalUnavailable("The local Codex boundary could not be verified.")
        return json.dumps([launch["executable"], self.sha256.lower(), launch["cwd"], "review-copy-v1", isolation])

    def open(self, scope, fingerprint, check):
        if self.fingerprint(scope) != fingerprint:
            raise LocalUnavailable("The approved local Codex configuration changed.")
        launch = self._launch(scope)
        try:
            with open(launch["executable"], "rb") as stream:
                if file_digest(stream, "sha256").hexdigest() != self.sha256.lower():
                    raise LocalUnavailable("The pinned Codex executable failed its digest check.")
        except OSError:
            raise LocalUnavailable("The pinned Codex executable could not be verified.") from None
        isolation_id = json.loads(fingerprint)[-1]
        snapshot = self.create_snapshot(scope, check)
        try:
            review_root, _ = ordinary_path(snapshot.root, stat.S_ISDIR)
            if overlaps(review_root, Path(scope.root)) or overlaps(review_root, Path(launch["cwd"])):
                raise LocalUnavailable("The Codex review copy overlaps the project or Codex home.")
            check(force=True)
            process = self.isolation.spawn(scope, isolation_id, launch, self.sha256.lower(), review_root)
        except BaseException:
            snapshot.close()
            raise
        return AppServer(process, snapshot, review_root)


class AppServer:
    """One reader and one writer per process, consumed by one turn worker."""

    def __init__(self, process, snapshot, review_root):
        self.process = process
        self.snapshot = snapshot
        self.review_root = review_root
        self.permission_profile = getattr(process, "permission_profile", None)
        self._incoming = Queue(maxsize=32)
        self._outgoing = Queue(maxsize=32)
        self._closed = Event()
        self._next_id = 0
        self._reader = Thread(target=self._read, daemon=True)
        self._writer = Thread(target=self._write, daemon=True)
        self._reader.start()
        self._writer.start()

    def _deliver(self, value):
        while not self._closed.is_set():
            try:
                self._incoming.put(value, timeout=0.1)
                return
            except Full:
                continue

    def _read(self):
        try:
            while not self._closed.is_set():
                line = self.process.stdout.readline(MAX_FRAME + 1)
                if not line:
                    raise ConnectionError("Codex stdout closed.")
                if len(line) > MAX_FRAME or not line.endswith(b"\n"):
                    raise ProtocolError("Oversized or incomplete Codex JSONL frame.")
                frame = json.loads(line.decode("utf-8"))
                if not isinstance(frame, dict):
                    raise ProtocolError("Codex sent a non-object JSONL frame.")
                self._deliver(frame)
        except (UnicodeError, ValueError, RecursionError):
            self._deliver(ProtocolError("Invalid Codex JSONL frame."))
        except (OSError, ProtocolError) as error:
            self._deliver(error)

    def _write(self):
        try:
            while not self._closed.is_set():
                try:
                    data = self._outgoing.get(timeout=0.1)
                except Empty:
                    continue
                remaining = memoryview(data)
                while remaining:
                    count = self.process.stdin.write(remaining)
                    if not count:
                        raise BrokenPipeError("Codex stdin closed.")
                    remaining = remaining[count:]
                self.process.stdin.flush()
        except (OSError, ValueError):
            self._deliver(ConnectionError("Codex stdin closed."))

    def _send(self, frame):
        data = json.dumps(frame, ensure_ascii=True, separators=(",", ":")).encode("ascii") + b"\n"
        if len(data) > MAX_FRAME:
            raise ProtocolError("Outgoing Codex JSONL frame is too large.")
        try:
            self._outgoing.put_nowait(data)
        except Full:
            raise ProtocolError("Codex is not reading its input.") from None

    def request(self, method, params):
        self._next_id += 1
        self._send({"id": self._next_id, "method": method, "params": params})
        return self._next_id

    def initialized(self):
        self._send({"method": "initialized", "params": {}})

    def receive(self, timeout):
        try:
            frame = self._incoming.get(timeout=timeout)
        except Empty:
            return None
        if isinstance(frame, Exception):
            raise frame
        if "method" in frame and "id" in frame:
            request_id = frame["id"]
            if type(request_id) not in (int, str):
                raise ProtocolError("Invalid Codex server request ID.")
            # There is no approval, token refresh, elicitation or tool callback
            # path from App Server back into Spectra.
            self._send({"id": request_id, "error": {"code": -32601, "message": "Client request denied."}})
            return None
        return frame

    @staticmethod
    def is_response(frame, request_id):
        return "method" not in frame and type(frame.get("id")) is int and frame["id"] == request_id

    @staticmethod
    def result(frame):
        if "error" in frame:
            raise RequestRejected("Codex rejected the request.")
        result = frame.get("result")
        if not isinstance(result, dict):
            raise ProtocolError("Codex returned an invalid response.")
        return result

    def close(self):
        self._closed.set()
        try:
            self.process.kill()
        except ProcessLookupError:
            pass
        self.process.wait(timeout=3)
        self._reader.join(timeout=0.25)
        self._writer.join(timeout=0.25)
        if not self._reader.is_alive():
            self.process.stdout.close()
        if not self._writer.is_alive():
            self.process.stdin.close()
        self.snapshot.close()
