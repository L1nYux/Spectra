"""Windows checks for copying the approved Spectra text workspace."""

import os
from pathlib import Path
import site
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch


for directory in os.environ.get("PYTHONPATH", "").split(os.pathsep):
    if directory and Path(directory).is_dir():
        site.addsitedir(directory)

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "gemini"))
from codex_app_server import LocalUnavailable
from codex_bridge import ProjectScope, StoppedBeforeTurn
from codex_snapshot import create_review_snapshot, pin_windows_path
from serve import Workspace


@unittest.skipUnless(os.name == "nt", "Windows file handles and read-only attributes required")
class ReviewSnapshotChecks(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.project = self.root / "project"
        self.project.mkdir()
        self.store = self.root / "review"
        self.scope = ProjectScope.capture("one", "approved", self.project)
        self.workspace = Workspace(self.project)

    def write(self, name, data):
        target = self.project / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        return target

    def capture(self, check=lambda: None):
        return create_review_snapshot(self.workspace, self.scope, self.store, check)

    def test_workspace_filter_and_contents_frozen_after_preparation(self):
        source = self.write("src/说明.py", b"before\r\n")
        self.write("src/empty.txt", b"")
        self.write(".gitignore", b"ignored/\n")
        for name in ("ignored/config.txt", ".env", "credentials/private.txt", "key.pem"):
            self.write(name, b"private fixture")
        self.write("image.bin", b"a\x00b")
        self.write("legacy.txt", b"\xff")
        self.write("big.txt", b"x" * (256 * 1024 + 1))
        snapshot = self.capture()
        self.addCleanup(snapshot.close)
        self.assertEqual({path.relative_to(snapshot.root).as_posix() for path in snapshot.root.rglob("*") if path.is_file()},
                         {"src/说明.py", "src/empty.txt"})
        source.write_bytes(b"after")
        self.write("src/.env", b"late private fixture")
        self.write("new.py", b"late ordinary fixture")
        copy = snapshot.root / "src/说明.py"
        self.assertEqual(copy.read_bytes(), b"before\r\n")
        self.assertEqual((snapshot.root / "src/empty.txt").read_bytes(), b"")
        self.assertFalse((snapshot.root / "src/.env").exists())
        self.assertFalse((snapshot.root / "new.py").exists())
        with self.assertRaises(PermissionError):
            copy.write_bytes(b"write denied")
        snapshot.close()
        self.assertFalse(snapshot.root.exists())

    def test_hard_links_are_omitted(self):
        outside = self.root / "outside.txt"
        outside.write_text("outside fixture", encoding="utf-8")
        try:
            os.link(outside, self.project / "linked.txt")
        except PermissionError:
            self.skipTest("This Windows host does not allow the test to create a hard link")
        snapshot = self.capture()
        self.addCleanup(snapshot.close)
        self.assertFalse((snapshot.root / "linked.txt").exists())

    def test_pins_prevent_source_replacement(self):
        source = self.write("src/main.py", b"fixture")
        with pin_windows_path(source.parent, directory=True), pin_windows_path(source, directory=False):
            with self.assertRaises(PermissionError):
                source.write_bytes(b"changed")
            with self.assertRaises(PermissionError):
                source.parent.rename(self.project / "replaced")

    def test_incomplete_copy_is_removed_on_cancellation_or_size_limit(self):
        self.write("a.py", b"first")
        self.write("b.py", b"second")

        def cancel_after_first_copy():
            if any(self.store.glob("round-*/a.py")):
                raise StoppedBeforeTurn

        with self.assertRaises(StoppedBeforeTurn):
            self.capture(cancel_after_first_copy)
        self.assertEqual(list(self.store.iterdir()), [])
        with patch("codex_snapshot.MAX_REVIEW_BYTES", 8), self.assertRaisesRegex(LocalUnavailable, "exceeded"):
            self.capture()
        self.assertEqual(list(self.store.iterdir()), [])

    def test_replaced_project_cannot_reuse_approval(self):
        self.project.rename(self.root / "prior-project")
        self.project.mkdir()
        self.write("main.py", b"new root")
        with self.assertRaises(LocalUnavailable):
            self.capture()
        self.assertEqual(list(self.store.iterdir()), [])


if __name__ == "__main__":
    unittest.main()
