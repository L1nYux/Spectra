"""In-process ComfyUI HTTP fixture; no GPU, network or credits required."""
import io
import json
from urllib.parse import parse_qs, unquote, urlsplit
from unittest.mock import patch


class FakeComfy:
    def __init__(self):
        self.calls = []
        self.prompts = []
        self.pending = []
        self.jobs = {}
        self.media = b"\x89PNG\r\n\x1a\nfixture-output"
        self.schema = {"TestImage": {"display_name": "Test image", "category": "testing",
                                     "input": {"required": {"text": ["STRING"]}}}}

    def __enter__(self):
        self.patch = patch("urllib.request.OpenerDirector.open", lambda _opener, request, *a, **kw: self.open(request))
        self.patch.start()
        return self

    def __exit__(self, *_):
        self.patch.stop()

    def open(self, request):
        url = urlsplit(request.full_url)
        method, route = request.get_method(), unquote(url.path)
        assert url.hostname == "127.0.0.1"
        body = request.data
        self.calls.append((method, route, body))
        if method == "GET":
            if route == "/system_stats":
                result = {"system": {"comfyui_version": "fixture"}, "devices": []}
            elif route == "/queue":
                result = {"queue_running": [], "queue_pending": [[n, p, {}, {}, []] for n, p in enumerate(self.pending)]}
            elif route == "/models":
                result = ["checkpoints", "loras"]
            elif route == "/models/checkpoints":
                result = ["fixture.safetensors", "second.safetensors"]
            elif route == "/object_info":
                result = self.schema
            elif route.startswith("/object_info/"):
                name = route.removeprefix("/object_info/")
                result = {name: self.schema[name]} if name in self.schema else {}
            elif route == "/history":
                limit = int(parse_qs(url.query).get("max_items", [20])[0])
                result = dict(list(self.jobs.items())[-limit:])
            elif route.startswith("/history/"):
                id = route.removeprefix("/history/")
                result = {id: self.jobs[id]} if id in self.jobs else {}
            elif route == "/view":
                assert parse_qs(url.query)["type"] == ["output"]
                return io.BytesIO(self.media)
            else:
                raise AssertionError((method, route))
        elif route == "/upload/image":
            assert "multipart/form-data; boundary=" in request.get_header("Content-type")
            assert b'name="overwrite"\r\n\r\nfalse' in body
            result = {"name": "uploaded.png", "subfolder": "", "type": "input"}
        else:
            data = json.loads(body)
            if route == "/prompt":
                self.prompts.append(data)
                id = "job-" + str(len(self.prompts))
                self.pending.append(id)
                result = {"prompt_id": id, "number": len(self.prompts), "node_errors": {}}
            elif route == "/queue":
                self.pending = [id for id in self.pending if id not in data["delete"]]
                result = {}
            elif route in {"/interrupt", "/free"}:
                result = {}
            else:
                raise AssertionError((method, route))
        return io.BytesIO(json.dumps(result).encode())

    def finish(self, id):
        self.pending.remove(id)
        self.jobs[id] = {"status": {"completed": True, "status_str": "success", "messages": []},
                         "outputs": {"1": {"images": [{"filename": "result.png", "subfolder": "", "type": "output"}]}}}
