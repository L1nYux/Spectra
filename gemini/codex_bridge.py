"""Local-only, approval-gated Codex tasks. The desktop and MCP adapters live outside this module."""

from contextlib import contextmanager
from dataclasses import asdict, dataclass
from hashlib import sha256
import json
import math
import os
from pathlib import Path
import sqlite3
import stat
import subprocess
from threading import Event, Lock, RLock
import time
from uuid import uuid4

from codex_app_server import (
    LocalUnavailable, ProtocolError, RequestRejected, SANDBOX_MODE, ordinary_path, overlaps, sandbox_policy,
)


TERMINAL = frozenset({"completed", "failed", "interrupted", "canceled", "denied", "expired", "lost", "local_unavailable"})
ACTIVE = ("starting", "running", "stopping")
MAX_RESULT = 16_384
MAX_PENDING = 24
SCHEMA = """
CREATE TABLE IF NOT EXISTS jobs (
    id TEXT PRIMARY KEY, owner TEXT NOT NULL, project TEXT NOT NULL,
    generation TEXT NOT NULL, scope TEXT NOT NULL, title TEXT NOT NULL,
    thread_id TEXT, last_seq INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS rounds (
    job_id TEXT NOT NULL REFERENCES jobs(id), number INTEGER NOT NULL,
    approval_id TEXT NOT NULL UNIQUE, prompt TEXT NOT NULL, boundary TEXT,
    approval_expires REAL NOT NULL, runtime_seconds REAL NOT NULL, state TEXT NOT NULL,
    turn_id TEXT, reason TEXT, result TEXT,
    PRIMARY KEY (job_id, number)
);
CREATE TABLE IF NOT EXISTS requests (
    owner TEXT NOT NULL, project TEXT NOT NULL, generation TEXT NOT NULL,
    action TEXT NOT NULL, request_id TEXT NOT NULL, digest TEXT NOT NULL,
    job_id TEXT NOT NULL, number INTEGER NOT NULL, receipt_state TEXT NOT NULL,
    PRIMARY KEY (owner, project, generation, action, request_id),
    FOREIGN KEY (job_id, number) REFERENCES rounds(job_id, number)
);
CREATE TABLE IF NOT EXISTS events (
    job_id TEXT NOT NULL, seq INTEGER NOT NULL, number INTEGER NOT NULL, kind TEXT NOT NULL,
    state TEXT NOT NULL, at REAL NOT NULL, reason TEXT,
    PRIMARY KEY (job_id, seq),
    FOREIGN KEY (job_id, number) REFERENCES rounds(job_id, number)
);
"""


class UnknownTask(ValueError):
    pass


class RequestConflict(ValueError):
    pass


class ScopeChanged(ValueError):
    pass


def opaque_id(value, limit):
    if not isinstance(value, str) or not value.strip() or "\0" in value or len(value.encode("utf-8")) > limit:
        raise ValueError("Invalid identifier.")
    return value


class StoppedBeforeTurn(Exception):
    pass


class ApprovalExpired(Exception):
    pass


@dataclass(frozen=True)
class ProjectScope:
    project: str
    generation: str
    root: str
    device: int
    inode: int

    @classmethod
    def capture(cls, project, generation, directory):
        project = opaque_id(project, 256)
        generation = opaque_id(generation, 256)
        root, info = ordinary_path(directory, stat.S_ISDIR)
        if root == Path(root.anchor) or not info.st_ino:
            raise ValueError("Select a project with a verifiable directory identity.")
        return cls(project, generation, str(root), info.st_dev, info.st_ino)


def checked_text(value, limit):
    if not isinstance(value, str):
        raise ValueError("Expected text.")
    value = value.replace("\r\n", "\n").replace("\r", "\n").strip()
    if not value or "\0" in value or len(value.encode("utf-8")) > limit:
        raise ValueError("Invalid or oversized text.")
    return value


def encoded(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"))


class TaskManager:
    """One live owner per database. API calls may arrive from multiple threads.

    current_scope is a trusted local callback returning the active ProjectScope.
    The caller binds owner to its authenticated subject. review(), decide(),
    run_approved() and local_status() are for the local desktop/worker only.
    run_approved() runs one claimed round on the caller's background thread.
    A process interruption never causes an automatic replay.
    """

    def __init__(self, database, current_scope, codex=None, *, approval_seconds=3600,
                 runtime_seconds=300, rpc_seconds=15, stop_seconds=5):
        for value in (approval_seconds, runtime_seconds, rpc_seconds, stop_seconds):
            if not math.isfinite(value) or value <= 0:
                raise ValueError("Timeouts must be finite and positive.")
        self.database = Path(database).resolve()
        self.current_scope = current_scope
        self.codex = codex
        self.approval_seconds = approval_seconds
        self.runtime_seconds = runtime_seconds
        self.rpc_seconds = rpc_seconds
        self.stop_seconds = stop_seconds
        self._db_gate = RLock()
        self._worker = Lock()
        self._closing = Event()
        self._unreaped = None
        self.database.parent.mkdir(parents=True, exist_ok=True)
        self._lease = self.database.with_suffix(self.database.suffix + ".lock").open("a+b")
        try:
            if os.name == "nt":
                import msvcrt
                self._lease.seek(0)
                msvcrt.locking(self._lease.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(self._lease, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as error:
            self._lease.close()
            raise RuntimeError("This Codex task database already has a live manager.") from error
        try:
            with self._transaction() as db:
                for statement in SCHEMA.strip().split(";"):
                    if statement.strip():
                        db.execute(statement)
                rows = db.execute("""
                    SELECT * FROM rounds WHERE state IN ('pending_approval', 'queued', 'starting', 'running', 'stopping')
                """).fetchall()
                for row in rows:
                    if row["state"] in ACTIVE:
                        self._change(db, row, "lost", "manager_restarted")
                    else:
                        self._change(db, row, "expired", "manager_restarted")
        except BaseException:
            self._lease.close()
            raise

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()

    def begin_shutdown(self):
        self._closing.set()
        with self._db_gate:
            if self._lease.closed:
                return
            with self._transaction() as db:
                for row in db.execute("SELECT * FROM rounds WHERE state IN ('pending_approval', 'queued')"):
                    self._change(db, row, "expired", "manager_stopping")

    def close(self):
        self.begin_shutdown()
        with self._worker, self._db_gate:
            if self._unreaped is not None:
                app, job_id, number = self._unreaped
                app.close()
                self._unreaped = None
                self._finish(job_id, number, "lost", "process_exit_confirmed")
            self._lease.close()

    @contextmanager
    def _transaction(self, write=True):
        with self._db_gate:
            if self._lease.closed:
                raise RuntimeError("The Codex task manager is closed.")
            db = sqlite3.connect(self.database, isolation_level=None)
            db.row_factory = sqlite3.Row
            try:
                db.execute("PRAGMA foreign_keys = ON")
                db.execute("BEGIN IMMEDIATE" if write else "BEGIN")
                yield db
                db.commit()
            finally:
                db.close()

    def _scope(self):
        try:
            scope = self.current_scope()
            actual = ProjectScope.capture(scope.project, scope.generation, scope.root)
            if actual != scope or Path(scope.root) in self.database.parents:
                raise ValueError
            return actual
        except (AttributeError, OSError, ValueError):
            raise ScopeChanged("The active Codex project scope is unavailable.") from None

    def _boundary(self, scope):
        if self.codex is None:
            raise LocalUnavailable("Project read isolation and tool network isolation are unverified on this host.")
        try:
            return self.codex.fingerprint(scope)
        except (OSError, ValueError):
            raise LocalUnavailable("The local Codex boundary could not be verified.") from None

    @staticmethod
    def _job(db, job_id):
        row = db.execute("SELECT * FROM jobs WHERE id = ?", (job_id,)).fetchone()
        if row is None:
            raise UnknownTask("Unknown task.")
        return row

    @staticmethod
    def _round(db, job_id, number=None):
        if number is None:
            return db.execute("SELECT * FROM rounds WHERE job_id = ? ORDER BY number DESC LIMIT 1", (job_id,)).fetchone()
        return db.execute("SELECT * FROM rounds WHERE job_id = ? AND number = ?", (job_id, number)).fetchone()

    @staticmethod
    def _event(db, row, kind, state, reason=None):
        job_id = row["job_id"]
        seq = db.execute("UPDATE jobs SET last_seq = last_seq + 1 WHERE id = ? RETURNING last_seq", (job_id,)).fetchone()[0]
        db.execute("INSERT INTO events VALUES (?, ?, ?, ?, ?, ?, ?)",
                   (job_id, seq, row["number"], kind, state, time.time(), reason))

    def _change(self, db, row, state, reason=None, result=None):
        if row["state"] in TERMINAL or row["state"] == state:
            return
        db.execute("UPDATE rounds SET state = ?, reason = ?, result = ? WHERE job_id = ? AND number = ?",
                   (state, reason, result, row["job_id"], row["number"]))
        self._event(db, row, "state", state, reason)

    @staticmethod
    def _receipt(job_id, number, state):
        return {"job_id": job_id, "round": number, "status": state}

    def submit(self, owner, request_id, title, prompt):
        return self._submit("dispatch", owner, request_id, prompt, title=checked_text(title, 256))

    def followup(self, owner, job_id, request_id, expected_round, prompt):
        return self._submit("followup", owner, request_id, prompt, job_id=job_id, expected_round=expected_round)

    def _submit(self, action, owner, request_id, prompt, *, title=None, job_id=None, expected_round=None):
        scope = self._scope()
        scope_json = encoded(asdict(scope))
        owner = opaque_id(owner, 512)
        if expected_round is not None and type(expected_round) is not int:
            raise ValueError("Use a valid round number.")
        request_id = opaque_id(request_id, 256)
        prompt = checked_text(prompt, 32_768)
        key = (owner, scope.project, scope.generation, action, request_id)
        digest = sha256(encoded([scope_json, title, prompt, job_id, expected_round]).encode()).hexdigest()
        with self._transaction() as db:
            if self._closing.is_set():
                raise LocalUnavailable("The local Codex task manager is stopping.")
            if action == "followup":
                job = self._owned(db, owner, job_id, scope)
            prior = db.execute("""
                SELECT * FROM requests WHERE owner = ? AND project = ? AND generation = ? AND action = ? AND request_id = ?
            """, key).fetchone()
            if prior:
                if prior["digest"] != digest:
                    raise RequestConflict("This request_id was already used for different input.")
                receipt = self._receipt(prior["job_id"], prior["number"], prior["receipt_state"])
                if prior["receipt_state"] == "local_unavailable":
                    receipt["reason"] = self._round(db, prior["job_id"], prior["number"])["reason"]
                return receipt
            if db.execute("SELECT COUNT(*) FROM rounds WHERE state IN ('pending_approval', 'queued')").fetchone()[0] >= MAX_PENDING:
                raise LocalUnavailable("The local Codex approval queue is full.")
            state, reason = "pending_approval", None
            try:
                boundary = self._boundary(scope)
            except LocalUnavailable as error:
                boundary, state, reason = None, "local_unavailable", str(error)
            if action == "dispatch":
                job_id, number = uuid4().hex, 1
                db.execute("INSERT INTO jobs (id, owner, project, generation, scope, title) VALUES (?, ?, ?, ?, ?, ?)",
                           (job_id, owner, scope.project, scope.generation, scope_json, title))
            else:
                previous = self._round(db, job_id)
                if type(expected_round) is not int or expected_round != 1 or previous["number"] != expected_round:
                    raise RequestConflict("The task has changed or already has a follow-up.")
                if previous["state"] != "completed" or not job["thread_id"]:
                    raise RequestConflict("A follow-up requires a completed first round.")
                if boundary != previous["boundary"]:
                    raise LocalUnavailable("The original project's Codex configuration or account changed.")
                number = 2
            db.execute("""
                INSERT INTO rounds (job_id, number, approval_id, prompt, boundary, approval_expires,
                                    runtime_seconds, state, reason) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
            """, (job_id, number, uuid4().hex, prompt, boundary, time.time() + self.approval_seconds,
                  self.runtime_seconds, state, reason))
            db.execute("INSERT INTO requests VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)", (*key, digest, job_id, number, state))
            self._event(db, self._round(db, job_id, number), "state", state, reason)
            receipt = self._receipt(job_id, number, state)
            return {**receipt, "reason": reason} if state == "local_unavailable" else receipt

    def _owned(self, db, owner, job_id, scope):
        job = self._job(db, job_id)
        if job["owner"] != owner or job["scope"] != encoded(asdict(scope)):
            raise UnknownTask("Unknown task.")
        return job

    def _approval_invalid(self, db, job, row):
        if time.time() >= row["approval_expires"]:
            self._change(db, row, "expired", "approval_expired")
            return True
        try:
            self._validate(job, row)
        except ScopeChanged:
            self._change(db, row, "denied", "project_scope_changed")
            return True
        except LocalUnavailable as error:
            self._change(db, row, "local_unavailable", str(error))
            return True
        return False

    def review(self, job_id, expected_round):
        with self._transaction() as db:
            job = self._job(db, job_id)
            row = self._round(db, job_id, expected_round)
            if row is None or row["state"] != "pending_approval" or self._approval_invalid(db, job, row):
                return None
            return self._review(job, row)

    def _review(self, job, row):
        return {
            "approval_id": row["approval_id"], "title": job["title"], "prompt": row["prompt"],
            "owner": job["owner"], "scope": json.loads(job["scope"]), "boundary": row["boundary"],
            "approval_expires": row["approval_expires"], "runtime_seconds": row["runtime_seconds"],
            "sends_content_to_codex": True, "tool_network": False, "approval_policy": "never",
            "sandbox": SANDBOX_MODE, **self._receipt(job["id"], row["number"], row["state"]),
        }

    def decide(self, approval_id, approved):
        if type(approved) is not bool:
            raise ValueError("A local approval decision must be boolean.")
        with self._transaction() as db:
            row = db.execute("SELECT * FROM rounds WHERE approval_id = ?", (approval_id,)).fetchone()
            if row is None:
                raise UnknownTask("Unknown approval.")
            job_id, number = row["job_id"], row["number"]
            if row["state"] == "pending_approval":
                job = self._job(db, job_id)
                if not self._approval_invalid(db, job, row):
                    self._change(db, row, "queued" if approved else "denied", None if approved else "approval_denied")
            return self._receipt(job_id, number, self._round(db, job_id, number)["state"])

    def cancel(self, owner, job_id, expected_round):
        if type(expected_round) is not int or expected_round < 1:
            raise ValueError("Use the current round number.")
        with self._transaction() as db:
            self._owned(db, owner, job_id, self._scope())
            return self._cancel(db, job_id, expected_round)

    def cancel_local(self, job_id, expected_round):
        with self._transaction() as db:
            return self._cancel(db, job_id, expected_round)

    def _cancel(self, db, job_id, expected_round):
        row = self._round(db, job_id)
        if row is None:
            raise UnknownTask("Unknown task.")
        if row["number"] != expected_round:
            raise RequestConflict("The task has moved to a different round.")
        if row["state"] in ("pending_approval", "queued"):
            self._change(db, row, "canceled", "cancel_requested")
        elif row["state"] in ("starting", "running"):
            self._change(db, row, "stopping", "cancel_requested")
        return self._receipt(job_id, expected_round, self._round(db, job_id, expected_round)["state"])

    def status(self, owner, job_id, after_seq=0, limit=50, *, verify_boundary=False):
        return self._status(job_id, after_seq, limit, owner=opaque_id(owner, 512), verify_boundary=verify_boundary)

    def local_status(self, job_id, after_seq=0, limit=50, *, round_number=None):
        if round_number is not None and (type(round_number) is not int or not 1 <= round_number <= 2):
            raise ValueError("Use a valid round number.")
        return self._status(job_id, after_seq, limit, round_number=round_number)

    def _status(self, job_id, after_seq, limit, *, owner=None, round_number=None, verify_boundary=False):
        if type(after_seq) is not int or not 0 <= after_seq < 2**63 or type(limit) is not int or not 1 <= limit <= 100:
            raise ValueError("Invalid event cursor or page size.")
        with self._transaction() as db:
            job = self._job(db, job_id) if owner is None else self._owned(db, owner, job_id, self._scope())
            row = self._round(db, job_id, round_number)
            if row is None:
                raise UnknownTask("Unknown round.")
            if verify_boundary and row["boundary"] is not None:
                self._validate(job, row)
            if row["state"] in ("pending_approval", "queued") and time.time() >= row["approval_expires"]:
                self._change(db, row, "expired", "approval_expired")
                row = self._round(db, job_id, row["number"])
            events = [dict(event) for event in db.execute("""
                SELECT seq, number AS round, kind, state, at, reason FROM events
                WHERE job_id = ? AND seq > ? ORDER BY seq LIMIT ?
            """, (job_id, after_seq, limit + 1))]
            return {
                **self._receipt(job_id, row["number"], row["state"]), "title": job["title"],
                "reason": row["reason"], "result": row["result"], "events": events[:limit],
                "next_seq": events[min(limit, len(events)) - 1]["seq"] if events else after_seq,
                "has_more": len(events) > limit,
            }

    def desktop_state(self):
        """Reconcile waiting rounds and collect one consistent local snapshot."""
        with self._transaction() as db:
            approvals, queued, tasks = [], [], []
            rounds = db.execute("""
                SELECT * FROM rounds ORDER BY
                    state IN ('pending_approval', 'queued', 'starting', 'running', 'stopping') DESC,
                    rowid DESC LIMIT 80
            """).fetchall()
            for row in rounds:
                job = self._job(db, row["job_id"])
                if row["state"] in ("pending_approval", "queued") and self._approval_invalid(db, job, row):
                    row = self._round(db, job["id"], row["number"])
                state = row["state"]
                if state == "pending_approval":
                    approvals.append(self._review(job, row))
                elif state == "queued":
                    queued.append((job["id"], row["number"]))
                tasks.append({**self._receipt(job["id"], row["number"], state), "title": job["title"],
                              "project_id": job["project"], "reason": row["reason"], "result": row["result"],
                              "approval_id": row["approval_id"] if state == "pending_approval" else None})
            return approvals, list(reversed(queued)), tasks

    def _validate(self, job, row):
        scope = self._scope()
        if encoded(asdict(scope)) != job["scope"]:
            raise ScopeChanged("The approved project scope changed.")
        if self._boundary(scope) != row["boundary"]:
            raise LocalUnavailable("The approved local Codex configuration changed.")
        return scope

    def _finish(self, job_id, number, state, reason=None, result=None):
        with self._transaction() as db:
            self._change(db, self._round(db, job_id, number), state, reason, result)

    def run_approved(self, job_id, number):
        """Claim via SQLite and execute once. Concurrent callers may wait for the worker."""
        if type(number) is not int or number < 1:
            raise ValueError("Use a valid round number.")
        with self._worker:
            claimed = False
            with self._transaction() as db:
                job, row = self._job(db, job_id), self._round(db, job_id, number)
                if row is None:
                    raise UnknownTask("Unknown round.")
                if row["state"] == "queued" and not self._closing.is_set():
                    if self._unreaped is not None:
                        self._change(db, row, "local_unavailable", "Previous Codex process exit is unconfirmed.")
                    elif not self._approval_invalid(db, job, row):
                        self._change(db, row, "starting")
                        row = self._round(db, job_id, number)
                        claimed = True
            if claimed:
                _TurnWorker(self, job, row).run()
            with self._transaction(write=False) as db:
                return self._receipt(job_id, number, self._round(db, job_id, number)["state"])


def protocol_id(value):
    if not isinstance(value, str) or not value or len(value) > 256:
        raise ProtocolError("Codex returned an invalid thread or turn ID.")
    return value


class _TurnWorker:
    def __init__(self, manager, job, row):
        self.manager, self.job, self.row = manager, job, row
        self.job_id, self.number = job["id"], row["number"]
        self.app = None
        self.thread_id = job["thread_id"]
        self.turn_id = None
        self.sent = False
        self.run_deadline = None
        self.stop_deadline = None
        self.stop_reason = None
        self.interrupt_id = None
        self.interrupt_replied = False
        self.next_check = 0
        self.early = []
        self.early_size = 0
        self.last_message = None
        self.final_answer = None
        self.terminal = False

    def run(self):
        outcome = ("failed", "local_worker_error")
        try:
            self._check()
            scope = self.manager._validate(self.job, self.row)
            self.app = self.manager.codex.open(scope, self.row["boundary"], self._check)
            hello = self._call("initialize", {
                "clientInfo": {"name": "spectra", "title": "Spectra", "version": "1.0"},
                "capabilities": {"experimentalApi": self.app.permission_profile is not None},
            })
            if not isinstance(hello.get("userAgent"), str):
                raise ProtocolError("Codex initialization returned invalid metadata.")
            home = hello.get("codexHome")
            if not isinstance(home, str) or Path(home) != Path(self.manager.codex.home).resolve():
                raise LocalUnavailable("Codex reported a different home directory.")
            self.app.initialized()
            if self.app.permission_profile is not None:
                self._verify_profile()
            self._thread()
            start_request = self._start_turn()
            started = self._wait(start_request, "turn_start_timeout", buffer=self._notification).get("turn")
            if not isinstance(started, dict):
                raise ProtocolError("Missing turn in the Codex response.")
            self.turn_id = protocol_id(started.get("id"))
            self._record_turn()
            for frame in self.early:
                self._notification(frame)
                if self.terminal:
                    break
            self.early.clear()
            self._run_turn()
        except StoppedBeforeTurn:
            outcome = ("canceled", self.stop_reason)
        except ApprovalExpired:
            outcome = ("expired", "approval_expired")
        except ScopeChanged:
            outcome = ("denied", "project_scope_changed")
        except LocalUnavailable as error:
            outcome = ("local_unavailable", str(error))
        except RequestRejected:
            outcome = ("failed", "codex_request_rejected")
        except TimeoutError as error:
            outcome = ("lost" if self.sent else "failed", str(error))
        except (OSError, ProtocolError):
            outcome = ("lost" if self.sent else "failed", "codex_connection_or_protocol_error")
        finally:
            self._cleanup(outcome)

    def _cleanup(self, outcome):
        if self.app is not None:
            try:
                self.app.close()
            except (OSError, subprocess.TimeoutExpired):
                self.manager._unreaped = (self.app, self.job_id, self.number)
                self.manager._finish(self.job_id, self.number, "stopping", "process_exit_unconfirmed")
                return
        if not self.terminal:
            self.manager._finish(self.job_id, self.number, *outcome)

    def _check(self, *, force=False):
        if not self.sent and time.time() >= self.row["approval_expires"]:
            raise ApprovalExpired
        now = time.monotonic()
        if force or now >= self.next_check:
            self.next_check = now + 0.1
            with self.manager._transaction() as db:
                row = self.manager._round(db, self.job_id, self.number)
                reason = row["reason"] if row["state"] == "stopping" else self._stop_reason(now)
                if reason and row["state"] != "stopping":
                    self.manager._change(db, row, "stopping", reason)
            if reason and self.stop_deadline is None:
                self.stop_reason = reason
                self.stop_deadline = now + self.manager.stop_seconds
        if self.stop_deadline is not None and not self.sent:
            raise StoppedBeforeTurn
        if self.stop_deadline is not None and now >= self.stop_deadline:
            raise TimeoutError(self.stop_reason)

    def _stop_reason(self, now):
        if self.manager._closing.is_set():
            return "manager_stopping"
        if self.sent and now >= self.run_deadline:
            return "runtime_timeout"
        try:
            self.manager._validate(self.job, self.row)
        except (ScopeChanged, LocalUnavailable):
            if not self.sent:
                raise
            return "local_boundary_changed"
        return None

    def _call(self, method, params):
        return self._wait(self.app.request(method, params), method + "_timeout")

    def _wait(self, request_id, timeout_reason, buffer=None):
        deadline = time.monotonic() + self.manager.rpc_seconds
        while True:
            self._check()
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                if self.sent and self.stop_deadline is None:
                    self.manager._finish(self.job_id, self.number, "stopping", timeout_reason)
                raise TimeoutError(timeout_reason)
            frame = self.app.receive(min(0.1, remaining))
            if frame is None:
                continue
            if self.app.is_response(frame, request_id):
                return self.app.result(frame)
            if buffer is not None:
                buffer(frame)

    def _verify_profile(self):
        try:
            readiness = self._call("windowsSandbox/readiness", {})
            available = self._call("permissionProfile/list", {"cwd": str(self.app.review_root), "limit": 100})
        except RequestRejected:
            raise LocalUnavailable("Codex could not verify the approved Windows permission profile.") from None
        profiles = available.get("data")
        if (readiness.get("status") != "ready" or not isinstance(profiles, list)
                or not any(isinstance(profile, dict) and profile.get("id") == self.app.permission_profile
                           and profile.get("allowed") is True for profile in profiles)):
            raise LocalUnavailable("Codex did not confirm the approved Windows permission profile.")

    def _thread(self):
        params = {"cwd": str(self.app.review_root), "approvalPolicy": "never"}
        if self.app.permission_profile is None:
            params["sandbox"] = SANDBOX_MODE
        else:
            params.update(permissions=self.app.permission_profile, runtimeWorkspaceRoots=[params["cwd"]])
        if self.thread_id is None:
            response = self._call("thread/start", {**params, "ephemeral": False})
        else:
            response = self._call("thread/resume", {**params, "threadId": self.thread_id, "excludeTurns": True})
        thread = response.get("thread")
        if not isinstance(thread, dict) or thread.get("ephemeral") is not False:
            raise ProtocolError("Codex did not return a persistent thread.")
        reported_id = protocol_id(thread.get("id"))
        if self.thread_id is not None and reported_id != self.thread_id:
            raise ProtocolError("Codex resumed a different thread.")
        policy = response.get("sandbox")
        if (not isinstance(policy, dict) or policy.get("type") != "readOnly"
                or policy.get("networkAccess") is not False or response.get("approvalPolicy") != "never"
                or not isinstance(response.get("cwd"), str) or Path(response["cwd"]) != self.app.review_root):
            raise LocalUnavailable("Codex did not confirm the requested thread settings.")
        if self.app.permission_profile is not None:
            active_profile = response.get("activePermissionProfile")
            if not isinstance(active_profile, dict) or active_profile.get("id") != self.app.permission_profile:
                raise LocalUnavailable("Codex reported a different thread permission profile.")
        self.thread_id = reported_id
        with self.manager._transaction() as db:
            db.execute("UPDATE jobs SET thread_id = ? WHERE id = ?", (self.thread_id, self.job_id))

    def _start_turn(self):
        with self.manager._transaction() as db:
            row = self.manager._round(db, self.job_id, self.number)
            if row["state"] == "stopping" or self.manager._closing.is_set():
                self.stop_reason = row["reason"] or "manager_stopping"
                raise StoppedBeforeTurn
            if time.time() >= row["approval_expires"]:
                raise ApprovalExpired
            self.manager._validate(self.job, row)
            params = {
                "threadId": self.thread_id, "cwd": str(self.app.review_root),
                "approvalPolicy": "never",
                "input": [{"type": "text", "text": row["prompt"], "text_elements": []}],
            }
            if self.app.permission_profile is None:
                params["sandboxPolicy"] = sandbox_policy()
            else:
                params.update(permissions=self.app.permission_profile, runtimeWorkspaceRoots=[params["cwd"]])
            request = self.app.request("turn/start", params)
            self.sent = True
            self.run_deadline = time.monotonic() + row["runtime_seconds"]
            return request

    def _record_turn(self):
        with self.manager._transaction() as db:
            row = self.manager._round(db, self.job_id, self.number)
            db.execute("UPDATE rounds SET turn_id = ? WHERE job_id = ? AND number = ?",
                       (self.turn_id, self.job_id, self.number))
            if row["state"] == "starting":
                self.manager._change(db, row, "running")

    def _run_turn(self):
        while not self.terminal:
            self._check()
            if self.stop_deadline is not None and self.interrupt_id is None:
                self.interrupt_id = self.app.request("turn/interrupt", {"threadId": self.thread_id, "turnId": self.turn_id})
            frame = self.app.receive(0.1)
            if frame is None:
                continue
            if self.interrupt_id is not None and self.app.is_response(frame, self.interrupt_id):
                self._interrupt_response(frame)
            else:
                self._notification(frame)

    def _interrupt_response(self, frame):
        if self.interrupt_replied:
            return
        kind = "interrupt_ack"
        try:
            self.app.result(frame)
        except RequestRejected:
            kind = "interrupt_rejected"
        with self.manager._transaction() as db:
            row = self.manager._round(db, self.job_id, self.number)
            self.manager._event(db, row, kind, row["state"])
        self.interrupt_replied = True

    def _notification(self, frame):
        if "id" in frame or frame.get("method") not in ("turn/completed", "item/completed"):
            return
        method, params = frame["method"], frame.get("params")
        if not isinstance(params, dict) or params.get("threadId") != self.thread_id:
            return
        if method == "turn/completed":
            turn = params.get("turn")
            if not isinstance(turn, dict):
                return
            turn_id = turn.get("id")
        else:
            turn_id = params.get("turnId")
        if self.turn_id is None:
            self.early_size += len(encoded(frame))
            if self.early_size > 2 * 1024 * 1024 or len(self.early) >= 128:
                raise ProtocolError("Too many Codex notifications before the turn response.")
            self.early.append(frame)
        elif turn_id == self.turn_id:
            if method == "item/completed":
                self._message(params.get("item"))
            else:
                self._complete(turn)

    def _message(self, item):
        if not isinstance(item, dict) or item.get("type") != "agentMessage":
            return
        value = item.get("text")
        if isinstance(value, str) and value:
            # Lone surrogates are accepted by json.loads but cannot go into SQLite.
            value = value[:MAX_RESULT].encode("utf-8", "replace").decode("utf-8")
            self.last_message = value
            if item.get("phase") == "final_answer":
                self.final_answer = value

    def _complete(self, turn):
        state = turn.get("status")
        if state not in ("completed", "failed", "interrupted"):
            return
        if isinstance(turn.get("items"), list):
            for item in turn["items"]:
                self._message(item)
        reason = {"completed": None, "failed": "codex_turn_failed", "interrupted": self.stop_reason}[state]
        self.manager._finish(self.job_id, self.number, state, reason, self.final_answer or self.last_message)
        self.terminal = True
