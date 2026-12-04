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
from comfy_bridge import Client, NoRedirect, endpoint, save_new_file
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


if __name__ == "__main__":
    unittest.main()
