"""Windows MXC launcher for the release review path."""

from contextlib import ExitStack, contextmanager
from hashlib import file_digest, sha256
import json
import os
from pathlib import Path
import stat
import subprocess
import sys
import time
from uuid import uuid4

from codex_app_server import LocalUnavailable, ordinary_path

try:
    from pywintypes import error as WindowsError
except ImportError:
    WindowsError = OSError


SUPPORTED_SHA256 = "6c6b97a54db72d435dad217f7a428add2b40318f4cb077409ad1945bd7923541"
PROFILE = "spectra-review"
CONFIG = b'''default_permissions = "spectra-review"
approval_policy = "never"
allow_login_shell = false
web_search = "disabled"
cli_auth_credentials_store = "file"

[windows]
sandbox = "mxc"

[features]
computer_use = false
hooks = false
plugins = false
remote_plugin = false
skill_mcp_dependency_install = false
request_permissions_tool = false

[permissions.spectra-review.filesystem]
":root" = "deny"
":minimal" = "read"

[permissions.spectra-review.filesystem.":workspace_roots"]
"." = "read"

[permissions.spectra-review.network]
enabled = false
'''


def read_small(path):
    path, info = ordinary_path(path, stat.S_ISREG)
    if info.st_nlink != 1 or info.st_size > 65536:
        raise ValueError("Invalid private Codex file.")
    with path.open("rb") as stream:
        data = stream.read(65537)
    if len(data) > 65536:
        raise ValueError("Invalid private Codex file.")
    return data


@contextmanager
def pinned_file(path):
    """Hold a read handle that excludes concurrent writers and replacement."""
    import msvcrt
    from win32file import CreateFile, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT
    from win32con import GENERIC_READ, FILE_SHARE_READ

    fd = None
    handle = CreateFile(str(path), GENERIC_READ, FILE_SHARE_READ, None, OPEN_EXISTING,
                        FILE_FLAG_OPEN_REPARSE_POINT, None)
    try:
        fd = msvcrt.open_osfhandle(int(handle), os.O_RDONLY | os.O_BINARY)
        handle.Detach()
        with os.fdopen(fd, "rb") as stream:
            fd = None
            yield stream
    finally:
        if fd is not None:
            os.close(fd)
        handle.Close()


class JobProcess:
    """Launch with only the three stdio handles and join a job before executing."""

    def __init__(self, args, cwd, env, *, stderr=None):
        import _winapi
        import msvcrt
        import win32job
        import win32process

        self.permission_profile = PROFILE
        self.job = win32job.CreateJobObject(None, "Spectra-Codex-" + uuid4().hex)
        self.process = None
        self.returncode = None
        self.policy = None
        try:
            limits = win32job.QueryInformationJobObject(self.job, win32job.JobObjectExtendedLimitInformation)
            limits["BasicLimitInformation"]["LimitFlags"] = win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            win32job.SetInformationJobObject(self.job, win32job.JobObjectExtendedLimitInformation, limits)
            with ExitStack() as pipes:
                child_in, local_in = os.pipe()
                local_out, child_out = os.pipe()
                child_in = pipes.enter_context(os.fdopen(child_in, "rb"))
                stdin = pipes.enter_context(os.fdopen(local_in, "wb"))
                stdout = pipes.enter_context(os.fdopen(local_out, "rb"))
                child_out = pipes.enter_context(os.fdopen(child_out, "wb"))
                error = pipes.enter_context(open(stderr or os.devnull, "wb"))
                handles = [msvcrt.get_osfhandle(stream.fileno()) for stream in (child_in, child_out, error)]
                startup = subprocess.STARTUPINFO(dwFlags=subprocess.STARTF_USESTDHANDLES,
                    hStdInput=handles[0], hStdOutput=handles[1], hStdError=handles[2],
                    lpAttributeList={"handle_list": handles})
                for handle in handles:
                    os.set_handle_inheritable(handle, True)
                self.process, thread, self.pid, _ = _winapi.CreateProcess(
                    str(args[0]), subprocess.list2cmdline(args), None, None, True,
                    subprocess.CREATE_NO_WINDOW | 0x00000004, env, str(cwd), startup)  # CREATE_SUSPENDED
                try:
                    win32job.AssignProcessToJobObject(self.job, self.process)
                    if win32process.ResumeThread(thread) != 1:
                        raise OSError("Unexpected Codex startup thread state.")
                finally:
                    _winapi.CloseHandle(thread)
                # Keep only the parent's two pipe ends.
                self.stdin = os.fdopen(os.dup(stdin.fileno()), "wb")
                self.stdout = os.fdopen(os.dup(stdout.fileno()), "rb")
        except BaseException:
            try:
                if self.process is not None:
                    if _winapi.WaitForSingleObject(self.process, 0) != 0:
                        _winapi.TerminateProcess(self.process, 1)
                    _winapi.CloseHandle(self.process)
            finally:
                self.job.Close()
            raise

    def kill(self):
        import win32job
        if self.returncode is None:
            try:
                win32job.TerminateJobObject(self.job, 1)
            except WindowsError as error:
                raise OSError("Could not terminate the Codex Windows job.") from error

    def wait(self, timeout):
        import _winapi
        import win32job
        deadline = time.monotonic() + timeout
        while self.returncode is None:
            try:
                accounting = win32job.QueryInformationJobObject(self.job, win32job.JobObjectBasicAccountingInformation)
            except WindowsError as error:
                raise OSError("Could not confirm the Codex Windows job exited.") from error
            if accounting["ActiveProcesses"] == 0 and _winapi.WaitForSingleObject(self.process, 0) == 0:
                self.returncode = _winapi.GetExitCodeProcess(self.process)
                _winapi.CloseHandle(self.process)
                self.job.Close()
                if self.policy is not None:
                    self.policy.close()
                break
            if time.monotonic() >= deadline:
                raise subprocess.TimeoutExpired("Codex Windows job", timeout)
            time.sleep(0.025)
        return self.returncode


class WindowsMxcIsolation:
    config = CONFIG
    require_account = True
    model_provider = "openai"

    def prepare_home(self, home):
        home.parent.mkdir(parents=True, exist_ok=True)
        ordinary_path(home.parent, stat.S_ISDIR)
        home.mkdir(exist_ok=True)
        ordinary_path(home, stat.S_ISDIR)
        config = home / "config.toml"
        try:
            with config.open("xb") as stream:
                stream.write(self.config)
                stream.flush()
                os.fsync(stream.fileno())
        except FileExistsError:
            pass
        return config

    def account(self, home):
        if not self.require_account:
            return "fixture"
        try:
            credentials = json.loads(read_small(home / "auth.json"))
            tokens = credentials["tokens"]
            account_id = tokens["account_id"]
            if (credentials.get("auth_mode", "chatgpt") != "chatgpt" or not isinstance(account_id, str)
                    or not account_id or not tokens.get("access_token")):
                raise ValueError
            return account_id
        except (OSError, KeyError, TypeError, ValueError) as error:
            raise LocalUnavailable("Sign in to Codex using Spectra's private Codex home.") from error

    def fingerprint(self, scope, launch):
        if os.name != "nt" or sys.getwindowsversion().build < 26100:
            raise LocalUnavailable("Spectra's Codex review requires Windows 11 with MXC.")
        if launch.get("sha256") != SUPPORTED_SHA256:
            raise LocalUnavailable("This Codex binary has not passed Spectra's Windows MXC acceptance.")
        try:
            import win32api
            import win32job
            if not win32job.IsProcessInJob(win32api.GetCurrentProcess(), None):
                raise LocalUnavailable("Start the Codex bridge from the Spectra desktop app.")
            home = Path(launch["cwd"])
            if read_small(self.prepare_home(home)) != self.config:
                raise LocalUnavailable("Spectra's private Codex policy has changed.")
            return sha256(self.config + self.account(home).encode("utf-8")).hexdigest()
        except (ImportError, OSError, ValueError, WindowsError) as error:
            raise LocalUnavailable("Spectra could not verify its private Windows Codex policy.") from error

    def spawn(self, scope, fingerprint, launch, digest, review_root):
        return self._spawn(scope, fingerprint, launch, digest)

    def _spawn(self, scope, fingerprint, launch, digest, *, stderr=None):
        try:
            home = Path(launch["cwd"])
            binary = Path(launch["executable"])
            with ExitStack() as policy, pinned_file(binary) as executable:
                config = policy.enter_context(pinned_file(home / "config.toml"))
                if (self.fingerprint(scope, {**launch, "sha256": digest}) != fingerprint or digest != SUPPORTED_SHA256
                        or config.read(65537) != self.config or file_digest(executable, "sha256").hexdigest() != digest):
                    raise LocalUnavailable("The pinned Codex binary, account or permission policy changed.")
                scratch = home / "tmp"
                scratch.mkdir(exist_ok=True)
                ordinary_path(scratch, stat.S_ISDIR)
                env = {**launch["env"], **{key: os.environ[key] for key in ("USERPROFILE", "LOCALAPPDATA") if key in os.environ},
                       "TEMP": str(scratch), "TMP": str(scratch)}
                args = (*launch["args"], "--strict-config")
                process = JobProcess(args, home, env, stderr=stderr)
                process.policy = policy.pop_all()
                process.model_provider = self.model_provider
                process.require_account = self.require_account
                return process
        except (ImportError, OSError, ValueError, WindowsError) as error:
            raise LocalUnavailable("Spectra could not start Codex inside its Windows job.") from error
