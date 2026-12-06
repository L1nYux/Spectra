"""Shared adapter tests with HTTP interception, including ambiguous POST failures."""
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from urllib.error import HTTPError, URLError

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "gemini"))
from comfy_bridge import Client, NoRedirect, directory_identity, endpoint, save_new_file, worker
from comfy_fixture import FakeComfy


class ComfyTests(unittest.TestCase):
    def setUp(self):
        self.client = Client("http://localhost:8188")
        self.graph = {"1": {"class_type": "TestImage", "inputs": {"text": "原始提示词"}}}

    def test_discovery_submit_poll_cancel_and_outputs(self):
        with FakeComfy() as server:
            query = lambda **args: self.client.execute("comfyui_query", args)
            control = lambda **args: self.client.execute("comfyui_control", args)
            self.assertEqual(query(action="status")["system"]["system"]["comfyui_version"], "fixture")
            self.assertEqual(query(action="models", name="checkpoints", limit=1)["total"], 2)
            self.assertTrue(query(action="models", name="checkpoints", limit=1)["truncated"])
            self.assertIn("input", query(action="nodes", name="TestImage")["nodes"]["TestImage"])
            self.assertEqual(query(action="nodes", name="image")["total"], 1)
            result = control(action="run", workflow=self.graph, overrides={"1": {"text": "新的提示词"}})
            id = result["prompt_id"]
            self.assertEqual(result["status"], "submitted")
            self.assertEqual(server.prompts[0]["prompt"]["1"]["inputs"]["text"], "新的提示词")
            self.assertEqual(self.graph["1"]["inputs"]["text"], "原始提示词")
            self.assertEqual(query(action="history", prompt_id=id)["status"], "pending")
            server.finish(id)
            history = query(action="history", prompt_id=id)["jobs"][id]
            self.assertTrue(history["status"]["completed"])
            self.assertIn("/view?", history["outputs"][0]["url"])
            received = {}
            self.client.execute("comfyui_control", {"action": "download", "filename": "result.png", "destination": "output.png"},
                                save_file=lambda path, data: received.update({path: data}))
            self.assertEqual(received["output.png"], server.media)
            second = control(action="run", workflow=self.graph)["prompt_id"]
            control(action="cancel", prompt_id=second)
            self.assertEqual(query(action="queue")["pending"], [])
            with self.assertRaises(ValueError):
                control(action="cancel", prompt_id=id)
            control(action="interrupt")
            control(action="free")

    def test_files_and_upload(self):
        with FakeComfy() as server:
            self.client.execute("comfyui_control", {"action": "run", "path": "workflow.json"},
                                read_file=lambda path, maximum: json.dumps(self.graph).encode())
            uploaded = self.client.execute("comfyui_control", {"action": "upload", "path": "图像.png"},
                                           read_file=lambda path, maximum: server.media)
            self.assertEqual(uploaded["type"], "input")
            with self.assertRaises(ValueError):
                self.client.execute("comfyui_control", {"action": "upload", "path": "secret.txt"}, read_file=lambda *_: b"secret")

    def test_boundaries_and_invalid_workflows(self):
        for url in ("https://example.com:8188", "http://192.168.1.2:8188", "http://127.0.0.1:8188/path",
                    "http://user:secret@127.0.0.1:8188", "http://127.0.0.1:8188?x=y", "http://127.0.0.1:0"):
            with self.assertRaises(ValueError, msg=url):
                endpoint(url)
        self.assertEqual(endpoint("http://localhost:8188/"), "http://127.0.0.1:8188")
        for graph in ({"nodes": [], "links": []}, {}, {"1": {"class_type": "TestImage"}}):
            with self.assertRaises(ValueError):
                self.client.execute("comfyui_control", {"action": "run", "workflow": graph})
        with self.assertRaises(ValueError):
            self.client.execute("comfyui_control", {"action": "run", "workflow": self.graph, "overrides": {"99": {"text": "x"}}})
        for filename, folder in (("../secret", ""), ("output.png", "../private"), ("output.png", "C:/private")):
            with self.assertRaises(ValueError):
                self.client.execute("comfyui_control", {"action": "download", "filename": filename, "subfolder": folder, "destination": "x"})
        with self.assertRaises(ValueError):
            self.client.execute("comfyui_query", {"action": "status", "limit": True})
        with self.assertRaises(ValueError):
            self.client.execute("comfyui_query", {"action": "status", "url": "http://remote"})
        with self.assertRaises(ValueError):
            NoRedirect().redirect_request(None, None, 302, "redirect", {}, "http://remote")

    def test_http_errors_bounds_and_no_post_retry(self):
        with patch.object(self.client.http, "open", side_effect=URLError("ambiguous")) as call:
            with self.assertRaisesRegex(ValueError, "避免重复"):
                self.client.execute("comfyui_control", {"action": "run", "workflow": self.graph})
            self.assertEqual(call.call_count, 1)
        error = HTTPError("http://127.0.0.1:8188/prompt", 400, "invalid", {}, io.BytesIO(b'{"node_errors":{"1":"missing model"}}'))
        with patch.object(self.client.http, "open", side_effect=error):
            with self.assertRaisesRegex(ValueError, "node_errors"):
                self.client.request("/prompt", {})
        with patch.object(self.client.http, "open", return_value=io.BytesIO(b"12345")):
            with self.assertRaisesRegex(ValueError, "过大"):
                self.client.request("/view", raw=True, maximum=4)

    def test_atomic_new_file_download(self):
        with tempfile.TemporaryDirectory() as root:
            target = Path(root) / "result.png"
            save_new_file(target, b"complete bytes")
            with self.assertRaises(FileExistsError):
                save_new_file(target, b"must not replace")
            self.assertEqual(target.read_bytes(), b"complete bytes")
            self.assertEqual(list(Path(root).iterdir()), [target])

    def test_worker_rechecks_project_after_receiving_output(self):
        with tempfile.TemporaryDirectory() as root:
            project = Path(root) / "project"
            project.mkdir()
            original = Path(root) / "original-project"
            target = project / "output.png"
            body = {"url": self.client.url, "tool": "comfyui_control",
                    "arguments": {"action": "download", "filename": "result.png", "destination": target.name},
                    "project_root": str(project), "project_identity": directory_identity(project), "save_path": str(target)}

            def receive_output(*_):
                project.rename(original)
                project.mkdir()
                return b"output bytes"

            with io.TextIOWrapper(io.BytesIO(json.dumps(body).encode())) as stdin, io.TextIOWrapper(io.BytesIO()) as stdout:
                with patch.object(Client, "output_bytes", side_effect=receive_output) as fetch:
                    with patch.object(sys, "stdin", stdin), patch.object(sys, "stdout", stdout):
                        worker()
                    fetch.assert_called_once()
                stdout.seek(0)
                self.assertIn("项目目录已变更", json.load(stdout)["error"])
            self.assertFalse(target.exists())
            self.assertFalse((original / target.name).exists())

    def test_tracked_timeout_requires_a_unique_server_marker(self):
        with tempfile.TemporaryDirectory() as root, FakeComfy() as server:
            track = {"directory": root, "Source": "Local", "ProjectId": "fixture"}
            self.graph["1"]["inputs"]["text"] = "fixture-timeout"
            result = self.client.execute("comfyui_control", {"action": "run", "workflow": self.graph}, track=track)
            marker = result["submission_id"]
            self.assertEqual(result["status"], "confirmation")
            self.assertEqual(len(server.prompts), 1)
            self.assertEqual(json.loads((Path(root) / (marker + ".json")).read_text(encoding="utf-8"))["State"], "confirmation")
            self.assertEqual(self.client.task_snapshot([], [marker])["Matches"], {marker: "job-1"})
            server.rows["job-1"][3] = {}
            self.assertEqual(self.client.task_snapshot([], [marker], True)["Matches"], {})
            self.assertEqual(self.client.task_snapshot([], [marker], True)["Queue"][0]["PromptId"], "job-1")
            server.rows["job-1"][3]["spectra_submission_id"] = marker
            server.rows["job-2"] = [2, "job-2", self.graph, {"spectra_submission_id": marker}, []]
            server.pending.append("job-2")
            self.assertEqual(self.client.task_snapshot([], [marker])["Matches"], {})
            server.pending.remove("job-2")
            server.finish("job-1", failed=True)
            snapshot = self.client.task_snapshot([], [marker])
            self.assertEqual(snapshot["Matches"], {marker: "job-1"})
            self.assertIn("fixture node failed", snapshot["Jobs"]["job-1"]["Detail"])


if __name__ == "__main__":
    unittest.main()
