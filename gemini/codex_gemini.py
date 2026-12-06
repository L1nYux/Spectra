"""Gemini MCP and desktop integration for the local Codex task manager."""

from contextlib import asynccontextmanager
from hashlib import sha256
import json
import logging
from pathlib import Path
import re
import sqlite3
import stat
from threading import Event, Thread
import unicodedata

from codex_app_server import LocalCodex, LocalUnavailable, ordinary_path
from codex_bridge import ProjectScope, ScopeChanged, TaskManager, UnknownTask, RequestConflict, encoded, opaque_id
from codex_snapshot import create_review_snapshot


LOG = logging.getLogger("spectra.codex")
NO_BACKEND = "This build has no verified Windows project and tool-network isolation backend."
ABSOLUTE_PATH = re.compile(r"""(?:https?://|file:/+|[A-Za-z]:[\\/]|(?<![\w./\\])(?:/|\\\\))[^\s<>`"'|]+""", re.I)
PRIVATE_VALUE = re.compile(
    r"(?im)\b(?:bearer\s+\S+|(?:api[_ -]?key|token|password|secret)\s*[:=]\s*[^\r\n]+|sk-[a-z0-9_-]{12,})"
)


def bounded_summary(value, limit):
    if not value:
        return None
    value = re.sub(r"(?s)-----BEGIN [^-\n]*PRIVATE KEY-----.*?(?:-----END [^-\n]*PRIVATE KEY-----|$)", "[redacted]", value)
    value = "".join(ch for ch in value if ch in "\n\t" or not unicodedata.category(ch).startswith("C"))
    value = PRIVATE_VALUE.sub("[redacted]", ABSOLUTE_PATH.sub("[path]", value))
    return value.encode("utf-8")[:limit].decode("utf-8", "ignore").strip()


class ConfiguredCodex:
    def __init__(self, directory, isolation, create_snapshot):
        self.settings = directory / "settings.json"
        self.home = directory / "home"
        self.isolation = isolation
        self.create_snapshot = create_snapshot

    def _config(self):
        try:
            settings = json.loads(self.settings.read_text(encoding="utf-8-sig"))
        except FileNotFoundError:
            raise LocalUnavailable("Codex execution is disabled in Spectra settings.") from None
        except (OSError, ValueError):
            raise LocalUnavailable("The local Codex settings could not be read.") from None
        if not isinstance(settings, dict) or settings.get("Enabled") is not True:
            raise LocalUnavailable("Codex execution is disabled in Spectra settings.")
        try:
            path, info = ordinary_path(settings["Executable"], stat.S_ISREG)
            digest = settings["Sha256"].lower()
            revision = opaque_id(settings["Revision"], 64)
            if path.name.casefold() != "codex.exe" or info.st_nlink != 1 or not re.fullmatch(r"[a-f0-9]{64}", digest):
                raise ValueError
        except (OSError, ValueError, KeyError, AttributeError, TypeError):
            raise LocalUnavailable("Select and save a trusted local codex.exe in Spectra settings.") from None
        if self.isolation is None:
            raise LocalUnavailable(NO_BACKEND)
        prepare_home = getattr(self.isolation, "prepare_home", None)
        if prepare_home is not None:
            try:
                prepare_home(self.home)
            except (OSError, ValueError) as error:
                raise LocalUnavailable("Spectra could not prepare its private Codex home.") from error
        identity = [revision, info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns]
        return LocalCodex(path, digest, self.home, self.isolation, self.create_snapshot), identity

    def _boundary(self, scope):
        client, identity = self._config()
        fingerprint = client.fingerprint(scope)
        return client, fingerprint, sha256(encoded([identity, fingerprint]).encode()).hexdigest()

    def fingerprint(self, scope):
        return self._boundary(scope)[2]

    def open(self, scope, fingerprint, check):
        client, boundary, current = self._boundary(scope)
        if current != fingerprint:
            raise LocalUnavailable("The approved local Codex configuration changed.")
        return client.open(scope, boundary, check)


def oauth_owner(principal):
    # The pinned LSM issuer signs all three claims. Other LSM principal types
    # (loopback CLI, human UI, or connector) cannot act as Gemini OAuth clients.
    if principal is None or "auth" in principal.claims:
        raise ValueError("An OAuth bearer principal is required for Codex.")
    try:
        subject = opaque_id(principal.subject, 128)
        issuer = opaque_id(principal.claims.get("iss"), 256)
        client = opaque_id(principal.claims.get("client_id"), 128)
        if principal.claims.get("sub") != subject or not principal.claims.get("aud"):
            raise ValueError
        return opaque_id(encoded([issuer, subject, client]), 512)
    except ValueError:
        raise ValueError("An OAuth bearer principal with a signed subject and client is required for Codex.") from None


class GeminiCodex:
    def __init__(self, directory, state, instance, current, write_json, isolation=None, on_stop=None,
                 *, build_proposal=None, apply_proposal=None):
        self.directory = directory
        self.state = state
        self.instance = instance
        self.current = current
        self.write_json = write_json
        self.on_stop = on_stop
        self.build_proposal = build_proposal
        self.apply_proposal = apply_proposal
        self.codex = ConfiguredCodex(directory, isolation, self._review_snapshot)
        self.control = state / ("codex-control-" + instance)
        self.stop = Event()
        self.monitor = None
        self.worker = None
        self.manager = None
        self.last_snapshot = None

    def scope(self):
        try:
            workspace, project, revision = self.current()
            return ProjectScope.capture(project, revision, workspace.root)
        except (OSError, ValueError, AttributeError, KeyError, TypeError):
            raise ScopeChanged("The active Codex project scope is unavailable.") from None

    def _review_snapshot(self, scope, check):
        try:
            workspace, project, revision = self.current()
            if ProjectScope.capture(project, revision, workspace.root) != scope:
                raise ValueError
        except (OSError, ValueError, AttributeError, KeyError, TypeError):
            raise ScopeChanged("The active Codex project scope is unavailable.") from None
        return create_review_snapshot(workspace, scope, self.directory / "review", check)

    @asynccontextmanager
    async def lifespan(self):
        try:
            self.manager = TaskManager(self.directory / "tasks.sqlite3", self.scope, self.codex,
                                       build_proposal=self.build_proposal)
        except (OSError, sqlite3.Error, RuntimeError):
            LOG.exception("Could not open the local Codex task database.")
        try:
            if self.manager is not None:
                self._publish()
            self.monitor = Thread(target=self._monitor, name="spectra-codex-monitor", daemon=True)
            self.monitor.start()
            yield
        finally:
            self.stop.set()
            if self.monitor is not None:
                self.monitor.join()
            if self.manager is not None:
                self.manager.begin_shutdown()
                if self.worker is not None:
                    self.worker.join()
                try:
                    self._publish()
                finally:
                    self.manager.close()

    def call(self, operation, owner, *arguments):
        if self.manager is None or self.stop.is_set():
            return {"status": "local_unavailable", "reason": "The local Codex task manager is unavailable."}
        submitting = operation in ("submit", "propose_edit")
        if not submitting and not re.fullmatch(r"[a-f0-9]{32}", arguments[0]):
            raise ValueError("Unknown task.")
        try:
            if operation == "status":
                result = self.manager.status(owner, *arguments, limit=12, verify_boundary=True)
                return {**result, "title": bounded_summary(result["title"], 256),
                        "reason": bounded_summary(result["reason"], 384), "result": bounded_summary(result["result"], 4096),
                        "events": [{**event, "reason": bounded_summary(event["reason"], 384)} for event in result["events"]]}
            result = getattr(self.manager, operation)(owner, *arguments)
            if "reason" in result:
                result["reason"] = bounded_summary(result["reason"], 384)
            return result
        except (UnknownTask, ScopeChanged) as error:
            if not submitting:
                raise ValueError("Unknown task.") from None
            if operation == "propose_edit":
                return {"status": "project_changed", "reason": bounded_summary(str(error), 384)}
            return {"status": "local_unavailable", "reason": "Select a project with a verifiable local directory."}
        except LocalUnavailable as error:
            return {"status": "local_unavailable", "reason": bounded_summary(str(error), 384)}
        except (OSError, sqlite3.Error, RuntimeError):
            LOG.exception("Local Codex task request failed.")
            return {"status": "local_unavailable", "reason": "The local Codex task database is unavailable."}

    def _availability(self):
        try:
            self.codex.fingerprint(self.scope())
        except LocalUnavailable as error:
            return str(error)
        except (OSError, ValueError):
            return "Select a project with a verifiable local directory."
        return None

    def _publish(self, proposals=()):
        reviews, queued, tasks = self.manager.desktop_state()
        approvals = []
        for review in reviews:
            issuer, subject, client = json.loads(review["owner"])
            scope = review["scope"]
            approvals.append({
                "id": review["approval_id"], "kind": "codex_turn",
                "summary": "Codex · " + (bounded_summary(review["title"], 256) or review["job_id"]),
                "detail": {"title": review["title"], "prompt": review["prompt"], "subject": subject,
                           "issuer": issuer, "client_id": client, "project": scope["project"], "root": scope["root"],
                           "generation": scope["generation"], "round": review["round"], "change_path": review["change_path"]},
            })
        for item in proposals:
            scope = item["scope"]
            approvals.append({"id": item["approval_id"], "kind": "codex_apply",
                              "summary": "Codex · " + item["path"],
                              "detail": {"project": scope["project"], "root": scope["root"], "path": item["path"],
                                         "title": bounded_summary(item["title"], 256), "diff": item["payload"]["diff"],
                                         "escaped": item["payload"]["escaped"]}})
        for task in tasks:
            task["title"] = bounded_summary(task["title"], 256)
            task["result"] = bounded_summary(task["result"], 4096)
            task["reason"] = bounded_summary(task["reason"], 384)
        snapshot = {"instance": self.instance, "approvals": approvals, "tasks": tasks, "unavailable": self._availability()}
        if snapshot != self.last_snapshot:
            try:
                self.write_json(self.directory / "desktop.json", snapshot)
                self.last_snapshot = snapshot
            except OSError:
                LOG.warning("Could not publish the local Codex desktop snapshot.")
        return approvals, queued

    def _decisions(self):
        try:
            decisions = json.loads((self.state / "approval-decisions.json").read_text(encoding="utf-8-sig"))
        except FileNotFoundError:
            return {}
        result = {}
        for decision in decisions:
            if type(decision.get("approved")) is bool:
                result.setdefault(decision["id"], decision["approved"])
        return result

    def _process_proposals(self, decisions):
        pending = []
        for item in self.manager.edit_proposals():
            result = self.apply_proposal(item, decisions.get(item["approval_id"]))
            if result is None:
                pending.append(item)
            else:
                self.manager.settle_proposal(item, result)
        return pending

    def _cancellations(self):
        for path in self.control.glob("cancel-*.json"):
            match = re.fullmatch(r"cancel-([a-f0-9]{32})-([12])\.json", path.name)
            if match:
                try:
                    self.manager.cancel_local(match[1], int(match[2]))
                except (UnknownTask, RequestConflict):
                    pass
                path.unlink(missing_ok=True)

    def _execute(self, queued):
        try:
            if self.manager.cleanup_pending:
                self.manager.retry_cleanup()
            elif queued:
                self.manager.run_approved(*queued[0])
        except Exception:
            LOG.exception("Local Codex worker failed.")

    def _monitor(self):
        while not self.stop.is_set():
            try:
                if self.on_stop is not None and (self.control / "stop.json").is_file():
                    self.stop.set()
                    try:
                        if self.manager is not None:
                            self.manager.begin_shutdown()
                    finally:
                        self.on_stop()
                    return
                if self.manager is not None:
                    self._cancellations()
                    decisions = self._decisions()
                    approvals, queued = self._publish(self._process_proposals(decisions))
                    for item in approvals:
                        if item["kind"] == "codex_turn" and item["id"] in decisions:
                            self.manager.decide(item["id"], decisions[item["id"]])
                    if (queued or self.manager.cleanup_pending) and (self.worker is None or not self.worker.is_alive()):
                        self.worker = Thread(target=self._execute, args=(queued,), name="spectra-codex-turn", daemon=True)
                        self.worker.start()
            except (OSError, sqlite3.Error, ValueError, TypeError, AttributeError):
                LOG.warning("Could not refresh the local Codex desktop state.")
            self.stop.wait(0.2)
