"""CPU-only App Server protocol, approval and recovery checks."""

from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
import json
import os
from pathlib import Path
from queue import Queue
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Event, Thread
from types import SimpleNamespace
import time
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "gemini"))
from codex_app_server import MAX_FRAME, LocalCodex
from codex_bridge import ProjectScope, RequestConflict, TaskManager, UnknownTask
from codex_snapshot import ReviewSnapshot


SCRIPT = Path(__file__).resolve()
THREAD_ID = "fixture-thread"
PERMISSION_PROFILE = "fixture-review"


def fake_server(mode, root, process):
    trace = root / "wire.jsonl"
    turn = {"id": "turn-1", "status": "inProgress", "items": [], "error": None}
    initialized = False
    review_root = None
    named_profile = mode.startswith("profile-")

    def send(frame):
        process.stdout.write(json.dumps(frame).encode("ascii") + b"\n")
        process.stdout.flush()

    def ended(state, active=None, **fields):
        send({"method": "turn/completed", "params": {
            "threadId": THREAD_ID, "turn": {**(active or turn), "status": state, **fields},
        }})

    while line := process.stdin.readline():
        frame = json.loads(line)
        with trace.open("a", encoding="utf-8") as stream:
            stream.write(json.dumps(frame) + "\n")
        method, params, rid = frame.get("method"), frame.get("params", {}), frame.get("id")
        if method == "initialize":
            assert params["clientInfo"]["name"] == "spectra"
            assert params["capabilities"]["experimentalApi"] is named_profile
            send({"id": rid, "result": {"userAgent": "fixture/1.0", "codexHome": process.home}})
        elif method == "initialized":
            initialized = True
        elif method == "windowsSandbox/readiness" and named_profile:
            send({"id": rid, "result": {"status": "ready"}})
        elif method == "permissionProfile/list" and named_profile:
            send({"id": rid, "result": {"data": [{"id": PERMISSION_PROFILE, "allowed": mode != "profile-denied"}]}})
        elif method in ("thread/start", "thread/resume"):
            assert initialized and params["approvalPolicy"] == "never"
            if named_profile:
                assert "sandbox" not in params and params["permissions"] == PERMISSION_PROFILE
                assert params["runtimeWorkspaceRoots"] == [params["cwd"]]
                if mode == "profile-thread-rejected":
                    send({"id": rid, "error": {"code": -32603, "message": "MXC fixture startup failed"}})
                    continue
            else:
                assert params["sandbox"] == "read-only"
            review_root = Path(params["cwd"])
            assert review_root.is_dir() and not review_root.is_relative_to(root / "project")
            if method == "thread/resume":
                assert params["threadId"] == THREAD_ID and params["excludeTurns"] is True
                turn["id"] = "turn-2"
            (root / "thread-request").touch()
            while mode == "hold-thread" and not (root / "release").exists():
                if process.stopped.wait(0.01):
                    return
            reply = {
                "thread": {"id": THREAD_ID, "ephemeral": False}, "approvalPolicy": "never", "cwd": params["cwd"],
                "sandbox": {"type": "readOnly", "networkAccess": mode == "unsafe-settings"},
            }
            if named_profile:
                reply["activePermissionProfile"] = {"id": ":read-only" if mode == "profile-mismatch" else PERMISSION_PROFILE}
            send({"id": rid, "result": reply})
        elif method == "turn/start":
            assert params["approvalPolicy"] == "never" and params["threadId"] == THREAD_ID
            if named_profile:
                assert "sandboxPolicy" not in params and params["permissions"] == PERMISSION_PROFILE
                assert params["runtimeWorkspaceRoots"] == [params["cwd"]]
            else:
                assert params["sandboxPolicy"] == {"type": "readOnly", "networkAccess": False}
            assert Path(params["cwd"]) == review_root
            if mode == "no-start-reply":
                continue
            if mode == "oversize":
                process.stdout.write(b"x" * (MAX_FRAME + 1) + b"\n")
                process.stdout.flush()
                continue
            if mode in ("early", "profile-ok", "edit"):
                send({"method": "turn/started", "params": {"threadId": THREAD_ID, "turn": turn}})
                ended("failed", {**turn, "id": "turn-1" if turn["id"] == "turn-2" else "unrelated"})
                if mode == "edit":
                    assert params["outputSchema"]["required"] == ["old_text", "new_text", "summary"]
                    assert (review_root / "main.py").is_file()
                    answer = (root / "edit-answer.json").read_text(encoding="utf-8")
                else:
                    answer = "评审 " + turn["id"]
                item = {"type": "agentMessage", "id": "message", "phase": "final_answer", "text": answer}
                commentary = {"type": "agentMessage", "id": "progress", "phase": "commentary", "text": "progress"}
                send({"method": "item/completed", "params": {"threadId": THREAD_ID, "turnId": turn["id"], "item": item}})
                ended("completed", items=[item, commentary])
                ended("failed")
            send({"id": rid, "result": {"turn": turn}})
            if mode == "crash":
                sys.exit(9)
            if mode == "server-request":
                send({"id": "approval", "method": "item/commandExecution/requestApproval", "params": {}})
        elif method == "turn/interrupt":
            assert params == {"threadId": THREAD_ID, "turnId": turn["id"]}
            send({"id": rid, "result": {}})
            send({"id": rid, "result": {}})
            while mode == "cancel" and not (root / "release").exists():
                if process.stopped.wait(0.01):
                    return
            if mode == "cancel":
                ended("interrupted")
                ended("completed")
            elif mode == "complete-on-stop":
                ended("completed")
        elif rid == "approval":
            assert frame["error"]["code"] == -32601 and "result" not in frame
            ended("completed")
        else:
            raise AssertionError(frame)


class Pipe:
    def __init__(self):
        self.frames = Queue()
        self.closed = False

    def write(self, frame):
        if self.closed:
            raise BrokenPipeError
        self.frames.put(bytes(frame))
        return len(frame)

    def flush(self):
        pass

    def readline(self, limit=-1):
        frame = self.frames.get()
        return frame if limit < 0 else frame[:limit]

    def close(self):
        if not self.closed:
            self.closed = True
            self.frames.put(b"")


class FakeProcess:
    def __init__(self, mode, directory, home):
        self.stdin, self.stdout = Pipe(), Pipe()
        self.home = home
        self.permission_profile = PERMISSION_PROFILE if mode.startswith("profile-") else None
        self.stopped = Event()
        self.returncode = None
        self.error = None
        self.server = Thread(target=self.run, args=(mode, directory), daemon=True)
        self.server.start()

    def run(self, mode, directory):
        try:
            fake_server(mode, directory, self)
            self.returncode = 0
        except SystemExit as error:
            self.returncode = error.code
        except Exception as error:
            self.error = error
        finally:
            self.stdout.close()

    def kill(self):
        self.stopped.set()
        self.stdin.close()

    def wait(self, timeout):
        self.server.join(timeout)
        if self.server.is_alive():
            raise subprocess.TimeoutExpired("Codex fixture", timeout)
        if self.error:
            raise self.error

    def poll(self):
        return self.returncode


class FixtureIsolation:
    """Inject a fake server process. This class supplies zero Windows permission evidence."""

    def __init__(self, directory, mode):
        self.directory, self.mode = directory, mode
        self.revision = "fixture-v1"
        self.processes = []
        self.review_roots = []

    def fingerprint(self, scope, launch):
        return self.revision

    def spawn(self, scope, fingerprint, launch, executable_digest, review_root):
        assert fingerprint == self.revision
        assert executable_digest == sha256(b"fixture").hexdigest()
        assert launch["args"] == (launch["executable"], "app-server", "--listen", "stdio://")
        assert launch["shell"] is False
        assert set(launch["env"]) <= {"CODEX_HOME", "SystemRoot", "WINDIR", "SystemDrive"}
        assert review_root.is_dir() and not review_root.is_relative_to(Path(scope.root))
        self.review_roots.append(review_root)
        process = self.start(launch["env"]["CODEX_HOME"])
        self.processes.append(process)
        return process

    def start(self, home):
        return FakeProcess(self.mode, self.directory, home)


class SubprocessIsolation(FixtureIsolation):
    def start(self, home):
        return subprocess.Popen(
            [sys.executable, "-I", "-B", str(SCRIPT), "stdio-fixture", self.mode, str(self.directory), home],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0), close_fds=True,
        )


def fixture_manager(root, mode="early", *, isolation=FixtureIsolation, **timeouts):
    binary = root / "codex.exe"
    boundary = isolation(root, mode)
    def snapshot(scope, check):
        check()
        return ReviewSnapshot(TemporaryDirectory(prefix="review-", dir=root))

    client = LocalCodex(binary, sha256(b"fixture").hexdigest(), root / "codex-home", boundary, snapshot)
    scope = lambda: ProjectScope.capture("project", "v1", root / "project")
    return TaskManager(root / "codex.sqlite3", scope, client, **timeouts), boundary


def prepare(root):
    (root / "project").mkdir(exist_ok=True)
    (root / "codex-home").mkdir(exist_ok=True)
    (root / "codex.exe").write_bytes(b"fixture")


def wait_for(check, timeout=8):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if value := check():
            return value
        time.sleep(0.01)
    raise AssertionError("Fixture condition timed out.")


class CodexChecks(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        prepare(self.root)

    def manager(self, mode="early", **timeouts):
        manager, isolation = fixture_manager(self.root, mode, **timeouts)
        self.addCleanup(manager.close)
        return manager, isolation

    def submit(self, manager, request="request-1"):
        return manager.submit("owner", request, "Inspect project", "Read project sources")["job_id"]

    def approve(self, manager, job, number=1):
        review = manager.review(job, number)
        self.assertEqual(review["status"], "pending_approval")
        self.assertFalse(review["tool_network"])
        manager.decide(review["approval_id"], True)
        return review["approval_id"]

    def wire(self):
        return [json.loads(line) for line in (self.root / "wire.jsonl").read_text(encoding="utf-8").splitlines()]

    def test_named_profile_reapplied_to_fresh_copy_on_resume(self):
        manager, boundary = self.manager("profile-ok")
        job = self.submit(manager)
        self.approve(manager, job)
        self.assertEqual(manager.run_approved(job, 1)["status"], "completed")
        manager.followup("owner", job, "request-2", 1, "Review again")
        self.approve(manager, job, 2)
        self.assertEqual(manager.run_approved(job, 2)["status"], "completed")
        calls = self.wire()
        self.assertEqual(sum(call["method"] == "permissionProfile/list" for call in calls), 2)
        self.assertEqual(len(set(boundary.review_roots)), 2)
        self.assertTrue(all(not path.exists() for path in boundary.review_roots))

    def test_denied_or_mismatched_profile_prevents_turn_delivery(self):
        for mode in ("profile-denied", "profile-mismatch", "profile-thread-rejected"):
            with self.subTest(mode=mode), TemporaryDirectory() as temporary:
                root = Path(temporary).resolve()
                prepare(root)
                manager, _ = fixture_manager(root, mode)
                with manager:
                    job = self.submit(manager)
                    self.approve(manager, job)
                    self.assertEqual(manager.run_approved(job, 1)["status"], "local_unavailable")
                    self.assertNotIn("turn/start", (root / "wire.jsonl").read_text(encoding="utf-8"))

    def test_idempotent_submit_approval_and_claim(self):
        manager, isolation = self.manager()
        with ThreadPoolExecutor(max_workers=8) as workers:
            jobs = list(workers.map(lambda _: self.submit(manager), range(16)))
            job = jobs[0]
            self.assertEqual(set(jobs), {job})
            self.assertEqual(manager.run_approved(job, 1)["status"], "pending_approval")
            self.assertFalse(isolation.processes)
            with self.assertRaises(RequestConflict):
                manager.submit("owner", "request-1", "Changed", "Read project sources")
            approval_id = manager.review(job, 1)["approval_id"]
            decisions = list(workers.map(lambda _: manager.decide(approval_id, True), range(8)))
            self.assertTrue(all(result["status"] == "queued" for result in decisions))
            results = list(workers.map(lambda _: manager.run_approved(job, 1), range(8)))
        self.assertTrue(all(result["status"] == "completed" for result in results), manager.local_status(job))
        self.assertEqual(len(isolation.processes), 1)
        self.assertIsNotNone(isolation.processes[0].poll())
        self.assertEqual([entry.get("method") for entry in self.wire()],
                         ["initialize", "initialized", "thread/start", "turn/start"])
        status = manager.status("owner", job)
        self.assertEqual(status["result"], "评审 turn-1")
        self.assertEqual([e["state"] for e in status["events"]],
                         ["pending_approval", "queued", "starting", "running", "completed"])
        with self.assertRaises(UnknownTask):
            manager.status("other-owner", job)

    def test_resume_after_reopen_ignores_old_terminal_and_pages_events(self):
        manager, _ = self.manager()
        job = self.submit(manager)
        self.approve(manager, job)
        manager.run_approved(job, 1)
        manager.close()
        reopened, _ = self.manager()
        result = reopened.status("owner", job)
        self.assertEqual((result["status"], result["result"]), ("completed", "评审 turn-1"))
        self.assertEqual(self.submit(reopened), job)
        receipt = reopened.followup("owner", job, "request-2", 1, "Continue")
        self.assertEqual(receipt, reopened.followup("owner", job, "request-2", 1, "Continue"))
        self.approve(reopened, job, 2)
        self.assertEqual(reopened.run_approved(job, 2)["status"], "completed")
        self.assertEqual(reopened.status("owner", job)["result"], "评审 turn-2")
        self.assertEqual(reopened.local_status(job, round_number=1)["result"], "评审 turn-1")
        [resume] = [f for f in self.wire() if f.get("method") == "thread/resume"]
        self.assertEqual(resume["params"]["threadId"], THREAD_ID)
        with self.assertRaises(RequestConflict):
            reopened.followup("owner", job, "request-3", 2, "Continue again")
        page = reopened.status("owner", job, limit=3)
        self.assertTrue(page["has_more"])
        rest = reopened.status("owner", job, after_seq=page["next_seq"])
        self.assertEqual([e["seq"] for e in page["events"] + rest["events"]], list(range(1, 11)))

    def test_interrupt_ack_keeps_stopping_until_real_terminal(self):
        manager, _ = self.manager("cancel")
        job = self.submit(manager)
        self.approve(manager, job)
        with ThreadPoolExecutor(max_workers=1) as workers:
            running = workers.submit(manager.run_approved, job, 1)
            wait_for(lambda: manager.status("owner", job)["status"] == "running")
            self.assertEqual(manager.cancel("owner", job, 1)["status"], "stopping")

            def acknowledged():
                status = manager.status("owner", job)
                return any(event["kind"] == "interrupt_ack" for event in status["events"])

            wait_for(acknowledged)
            self.assertEqual(manager.status("owner", job)["status"], "stopping")
            self.assertEqual(manager.cancel("owner", job, 1)["status"], "stopping")
            (self.root / "release").touch()
            self.assertEqual(running.result(timeout=8)["status"], "interrupted")
        self.assertEqual(manager.cancel("owner", job, 1)["status"], "interrupted")
        self.assertEqual(sum(f.get("method") == "turn/interrupt" for f in self.wire()), 1)

    def test_completion_can_win_after_cancel(self):
        manager, _ = self.manager("complete-on-stop")
        job = self.submit(manager)
        self.approve(manager, job)
        with ThreadPoolExecutor(max_workers=1) as workers:
            running = workers.submit(manager.run_approved, job, 1)
            wait_for(lambda: manager.status("owner", job)["status"] == "running")
            manager.cancel("owner", job, 1)
            self.assertEqual(running.result(timeout=8)["status"], "completed")

    def test_cancel_before_turn_prevents_prompt_delivery(self):
        manager, _ = self.manager("hold-thread")
        job = self.submit(manager)
        self.approve(manager, job)
        with ThreadPoolExecutor(max_workers=1) as workers:
            running = workers.submit(manager.run_approved, job, 1)
            wait_for((self.root / "thread-request").exists)
            self.assertEqual(manager.status("owner", job)["status"], "starting")
            manager.cancel("owner", job, 1)
            self.assertEqual(running.result(timeout=8)["status"], "canceled")
        self.assertFalse(any(f.get("method") == "turn/start" for f in self.wire()))

    def test_fail_closed_without_evidence_or_after_boundary_change(self):
        scope = lambda: ProjectScope.capture("project", "v1", self.root / "project")
        with TaskManager(self.root / "no-boundary.sqlite3", scope) as manager:
            result = manager.submit("owner", "request-1", "Inspect", "Read source")
            self.assertEqual(result["status"], "local_unavailable")
            self.assertIn("unverified", manager.local_status(result["job_id"])["reason"])
        manager, isolation = self.manager()
        job = self.submit(manager)
        self.approve(manager, job)
        isolation.revision = "changed-account-or-policy"
        self.assertEqual(manager.run_approved(job, 1)["status"], "local_unavailable")
        self.assertFalse(isolation.processes)

    def test_replaced_executable_is_not_launched(self):
        manager, isolation = self.manager()
        job = self.submit(manager)
        self.approve(manager, job)
        (self.root / "codex.exe").write_bytes(b"replacement")
        self.assertEqual(manager.run_approved(job, 1)["status"], "local_unavailable")
        self.assertIn("digest", manager.local_status(job)["reason"])
        self.assertFalse(isolation.processes)

    def test_approval_expires_before_turn_is_sent(self):
        manager, _ = self.manager("hold-thread", approval_seconds=1)
        job = self.submit(manager)
        review = manager.review(job, 1)
        manager.decide(review["approval_id"], True)
        with ThreadPoolExecutor(max_workers=1) as workers:
            running = workers.submit(manager.run_approved, job, 1)
            wait_for((self.root / "thread-request").exists)
            wait_for(lambda: time.time() >= review["approval_expires"])
            (self.root / "release").touch()
            self.assertEqual(running.result(timeout=8)["status"], "expired")
        self.assertFalse(any(f.get("method") == "turn/start" for f in self.wire()))

    def test_project_replacement_during_thread_start_blocks_turn(self):
        manager, _ = self.manager("hold-thread")
        job = self.submit(manager)
        self.approve(manager, job)
        with ThreadPoolExecutor(max_workers=1) as workers:
            running = workers.submit(manager.run_approved, job, 1)
            wait_for((self.root / "thread-request").exists)
            (self.root / "project").rename(self.root / "old-project")
            (self.root / "project").mkdir()
            (self.root / "release").touch()
            self.assertEqual(running.result(timeout=8)["status"], "denied")
        with self.assertRaises(UnknownTask):
            manager.status("owner", job)
        self.assertFalse(any(f.get("method") == "turn/start" for f in self.wire()))

    def test_unexpected_server_requests_are_rejected(self):
        manager, _ = self.manager("server-request")
        job = self.submit(manager)
        self.approve(manager, job)
        self.assertEqual(manager.run_approved(job, 1)["status"], "completed")
        self.assertEqual(self.wire()[-1]["id"], "approval")

    def test_confirmed_turn_waits_for_cleanup_and_preserves_result_on_retry(self):
        class SlowExit(FixtureIsolation):
            def start(self, home):
                proc = super().start(home)
                wait = proc.wait

                def checked_wait(timeout):
                    if not can_reap.is_set():
                        attempted.set()
                        fail_first_wait.wait(timeout)
                        raise subprocess.TimeoutExpired("Codex fixture tree", timeout)
                    return wait(timeout)

                proc.wait = checked_wait
                return proc

        attempted, fail_first_wait, can_reap = Event(), Event(), Event()
        manager, isolation = fixture_manager(self.root, isolation=SlowExit)
        try:
            job = self.submit(manager)
            self.approve(manager, job)
            with ThreadPoolExecutor(max_workers=1) as workers:
                running = workers.submit(manager.run_approved, job, 1)
                try:
                    self.assertTrue(attempted.wait(5))
                    status = manager.local_status(job)
                    self.assertEqual((status["status"], status["result"]), ("running", None))
                    self.assertTrue(isolation.review_roots[0].exists())
                finally:
                    fail_first_wait.set()
                self.assertEqual(running.result(timeout=8)["status"], "stopping")
            self.assertTrue(manager.cleanup_pending)
            self.assertEqual(manager.local_status(job)["reason"], "process_exit_unconfirmed")
            can_reap.set()
            manager.retry_cleanup()
            status = manager.local_status(job)
            self.assertEqual((status["status"], status["result"]), ("completed", "评审 turn-1"))
            self.assertFalse(manager.cleanup_pending)
            self.assertFalse(isolation.review_roots[0].exists())
        finally:
            can_reap.set()
            manager.close()

    def test_process_and_protocol_failure_modes(self):
        for mode, state, reason in (
            ("crash", "lost", "codex_connection_or_protocol_error"),
            ("oversize", "lost", "codex_connection_or_protocol_error"),
            ("no-start-reply", "lost", "turn_start_timeout"),
            ("hold-thread", "failed", "thread/start_timeout"),
            ("unsafe-settings", "local_unavailable", "Codex did not confirm the requested thread settings."),
            ("runtime-timeout", "lost", "runtime_timeout"),
        ):
            with self.subTest(mode=mode):
                runtime = 0.12 if mode == "runtime-timeout" else 8
                with fixture_manager(self.root, mode, rpc_seconds=0.8, runtime_seconds=runtime, stop_seconds=0.4)[0] as manager:
                    job = self.submit(manager, mode)
                    self.approve(manager, job)
                    self.assertEqual(manager.run_approved(job, 1)["status"], state)
                    status = manager.status("owner", job)
                    self.assertEqual(status["reason"], reason)
                    if mode == "runtime-timeout":
                        self.assertIn("interrupt_ack", [e["kind"] for e in status["events"]])
                    self.assertEqual(manager.run_approved(job, 1)["status"], state)

    def test_restart_expires_approval_and_refuses_concurrent_manager(self):
        manager, _ = self.manager()
        pending = self.submit(manager)
        queued = self.submit(manager, "old-approval")
        self.approve(manager, queued)
        with self.assertRaisesRegex(RuntimeError, "live manager"):
            fixture_manager(self.root)
        manager.close()
        reopened, _ = self.manager()
        self.assertEqual(reopened.local_status(pending)["status"], "expired")
        self.assertEqual(reopened.run_approved(queued, 1)["status"], "expired")

    def test_real_stdio_child_crash_oversized_frame_and_timeout(self):
        for mode in ("crash", "oversize", "no-start-reply"):
            with self.subTest(mode=mode):
                root = self.root / mode
                root.mkdir()
                prepare(root)
                manager, boundary = fixture_manager(root, mode, isolation=SubprocessIsolation, rpc_seconds=2)
                with manager:
                    job = self.submit(manager)
                    self.approve(manager, job)
                    self.assertEqual(manager.run_approved(job, 1)["status"], "lost")
                    self.assertEqual(len(boundary.processes), 1)
                    self.assertIsNotNone(boundary.processes[0].poll())


if __name__ == "__main__":
    if len(sys.argv) > 1 and sys.argv[1] == "stdio-fixture":
        mode, root, home = sys.argv[2:]
        fake_server(mode, Path(root), SimpleNamespace(
            stdin=sys.stdin.buffer, stdout=sys.stdout.buffer, home=home, stopped=Event()))
    elif len(sys.argv) > 1 and sys.argv[1] == "complete-manager":
        root = Path(sys.argv[2]).resolve()
        prepare(root)
        with fixture_manager(root)[0] as manager:
            job = manager.submit("owner", "complete", "Complete", "Inspect")["job_id"]
            manager.decide(manager.review(job, 1)["approval_id"], True)
            assert manager.run_approved(job, 1)["status"] == "completed"
            (root / "result-id").write_text(job, encoding="utf-8")
    elif len(sys.argv) > 1 and sys.argv[1] == "query-manager":
        root = Path(sys.argv[2]).resolve()
        with fixture_manager(root)[0] as reader:
            status = reader.status("owner", (root / "result-id").read_text(encoding="utf-8"))
            assert (status["status"], status["result"]) == ("completed", "评审 turn-1")
            print("PASS completed result is readable in a separate Python process")
    elif len(sys.argv) > 1 and sys.argv[1] == "crash-manager":
        root = Path(sys.argv[2]).resolve()
        manager, _ = fixture_manager(root, "keep-running")
        job = manager.submit("owner", "active", "Active", "Inspect")["job_id"]
        pending = manager.submit("owner", "pending", "Pending", "Inspect")["job_id"]
        manager.decide(manager.review(job, 1)["approval_id"], True)
        Thread(target=manager.run_approved, args=(job, 1), daemon=True).start()
        wait_for(lambda: manager.status("owner", job)["status"] == "running")
        (root / "recovery-ids.json").write_text(json.dumps([job, pending]), encoding="utf-8")
        os._exit(0)
    elif len(sys.argv) > 1 and sys.argv[1] == "recover-manager":
        root = Path(sys.argv[2]).resolve()
        active, pending = json.loads((root / "recovery-ids.json").read_text(encoding="utf-8"))
        with fixture_manager(root)[0] as manager:
            assert manager.status("owner", active)["status"] == "lost"
            assert manager.status("owner", pending)["status"] == "expired"
            assert manager.run_approved(active, 1)["status"] == "lost"
            frames = (root / "wire.jsonl").read_text(encoding="utf-8").splitlines()
            assert sum(json.loads(frame).get("method") == "turn/start" for frame in frames) == 2
            print("PASS crash recovery expires approval and never replays a potentially delivered turn")
    else:
        unittest.main()
