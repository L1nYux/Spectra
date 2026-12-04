"""Build a bounded review copy of the text files Spectra already exposes."""

from contextlib import ExitStack, contextmanager
import os
from pathlib import Path
import stat
from tempfile import TemporaryDirectory
import time

from codex_app_server import LocalUnavailable, check_path, ordinary_path, overlaps


MAX_REVIEW_BYTES = 64 * 1024 * 1024
COPY_SECONDS = 30


@contextmanager
def pin_windows_path(path, directory):
    """Hold the object in place while inspecting its path or reading its bytes."""
    from pywintypes import error
    from win32file import (
        CreateFile, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
        FILE_SHARE_WRITE, GENERIC_READ, GetFileInformationByHandle, OPEN_EXISTING,
    )

    share = FILE_SHARE_READ | FILE_SHARE_WRITE if directory else FILE_SHARE_READ
    flags = FILE_FLAG_OPEN_REPARSE_POINT | (FILE_FLAG_BACKUP_SEMANTICS if directory else 0)
    try:
        handle = CreateFile(str(path), GENERIC_READ, share, None, OPEN_EXISTING, flags, None)
    except error as exc:
        raise OSError("Could not hold a review source path in place.") from exc
    try:
        try:
            attributes, _, _, _, _, _, _, links, _, _ = GetFileInformationByHandle(handle)
        except error as exc:
            raise OSError("Could not identify a review source path.") from exc
        if attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError("Redirected paths are unavailable in a review copy.")
        if directory != bool(attributes & stat.FILE_ATTRIBUTE_DIRECTORY) or (not directory and links != 1):
            raise ValueError("Use an ordinary directory or a file with one link.")
        yield handle
    finally:
        handle.Close()


def read_pinned_text(workspace, handle):
    from msvcrt import open_osfhandle

    descriptor = open_osfhandle(int(handle), os.O_RDONLY | os.O_BINARY)
    handle.Detach()  # The descriptor now owns the file handle.
    with os.fdopen(descriptor, "rb") as stream:
        return workspace.read_text_stream(stream)


def copy_review_file(workspace, root, name):
    parts = name.split("/")
    with ExitStack() as entry:
        path = root
        for part in parts[:-1]:
            path /= part
            entry.enter_context(pin_windows_path(path, directory=True))
        handle = entry.enter_context(pin_windows_path(path / parts[-1], directory=False))
        workspace.path(name)
        try:
            return read_pinned_text(workspace, handle)
        except ValueError:
            return None  # Binary, non-UTF-8 and oversized files are outside the text API.


class ReviewSnapshot:
    def __init__(self, directory):
        self.directory = directory
        self.root = Path(directory.name)

    def close(self):
        self.directory.cleanup()


def create_review_snapshot(workspace, scope, store, check):
    """Copy approved input once. The execution backend must enforce access to this copy."""
    deadline = time.monotonic() + COPY_SECONDS

    def checkpoint():
        check()
        if time.monotonic() >= deadline:
            raise LocalUnavailable("The Codex review copy exceeded its preparation time limit.")

    def read_ignore(path):
        with pin_windows_path(path, directory=False) as handle:
            return read_pinned_text(workspace, handle)

    try:
        root = Path(scope.root)
        parent, _ = ordinary_path(Path(store).parent, stat.S_ISDIR)
        store = parent / Path(store).name
        if root != workspace.root or overlaps(store, root):
            raise ValueError("Review storage must be outside the project.")
        store.mkdir(mode=0o700, exist_ok=True)
        ordinary_path(store, stat.S_ISDIR)
        temporary = TemporaryDirectory(prefix="round-", dir=store)
        snapshot = ReviewSnapshot(temporary)
        try:
            size = 0
            with ExitStack() as source:
                for directory in reversed(root.parents):
                    source.enter_context(pin_windows_path(directory, directory=True))
                source.enter_context(pin_windows_path(root, directory=True))
                identity = check_path(root, stat.S_ISDIR)
                if (identity.st_dev, identity.st_ino) != (scope.device, scope.inode):
                    raise ValueError("The approved project directory changed.")
                checkpoint()
                for name in workspace.walk(check=checkpoint, read_ignore=read_ignore):
                    data = copy_review_file(workspace, root, name)
                    if data is None:
                        continue
                    size += len(data)
                    if size > MAX_REVIEW_BYTES:
                        raise LocalUnavailable("The Codex review copy exceeded 64 MiB. Select a smaller project.")
                    output = snapshot.root.joinpath(*name.split("/"))
                    output.parent.mkdir(exist_ok=True, parents=True)
                    with output.open("xb") as stream:
                        stream.write(data)
                    output.chmod(stat.S_IREAD)
                checkpoint()
            return snapshot
        except BaseException:
            snapshot.close()
            raise
    except (OSError, ValueError, ImportError) as exc:
        raise LocalUnavailable("Spectra could not safely prepare the approved Codex review copy.") from exc
