"""In-process ComfyUI HTTP fixture; no GPU, network or credits required."""
import io
import json
from base64 import b64decode
from pathlib import Path
from urllib.error import URLError
from urllib.parse import parse_qs, unquote, urlsplit
from urllib.request import Request
from unittest.mock import patch


class FakeComfy:
    def __init__(self):
        self.calls = []
        self.prompts = []
        self.pending = []
        self.running = []
        self.jobs = {}
        self.rows = {}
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
                result = {"queue_running": [self.rows[p] for p in self.running], "queue_pending": [self.rows[p] for p in self.pending]}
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
            elif route == "/fixture-start":
                id = parse_qs(url.query)["id"][0]
                assert id in self.rows and id not in self.pending and id not in self.jobs and id not in self.running
                self.running.append(id)
                result = {}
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
                self.rows[id] = [len(self.prompts), id, data["prompt"], data.get("extra_data", {}), []]
                self.pending.append(id)
                mode = next(iter(data["prompt"].values()))["inputs"].get("text")
                if mode == "fixture-timeout":
                    raise URLError("accepted before the response was lost")
                if mode == "fixture-failure":
                    self.finish(id, failed=True)
                if mode == "fixture-complete":
                    self.finish(id)
                if mode == "fixture-running":
                    self.pending.remove(id)
                    self.running.append(id)
                result = {"prompt_id": id, "number": len(self.prompts), "node_errors": {}}
            elif route == "/queue":
                for id in set(data["delete"]).intersection(self.pending):
                    graph = self.rows[id][2]
                    if next(iter(graph.values()))["inputs"].get("text") == "fixture-cancel-history":
                        self.jobs[id] = {"prompt": self.rows[id], "status": {
                            "completed": False, "status_str": "error", "messages": [["execution_interrupted", {}]],
                        }}
                self.pending = [id for id in self.pending if id not in data["delete"]]
                result = {}
            elif route in {"/interrupt", "/free"}:
                result = {}
            else:
                raise AssertionError((method, route))
        return io.BytesIO(json.dumps(result).encode())

    def finish(self, id, failed=False):
        self.pending.remove(id)
        self.jobs[id] = {"prompt": self.rows[id], "status": {"completed": True, "status_str": "success", "messages": []},
                         "outputs": {"1": {"images": [{"filename": "result.png", "subfolder": "", "type": "output"}]}}}
        if failed:
            self.jobs[id]["status"] = {"completed": False, "status_str": "error", "messages": [
                ["execution_error", {"node_id": "1", "exception_message": "fixture node failed"}]]}


if __name__ == "__main__":
    import sys
    from http.server import HTTPServer, BaseHTTPRequestHandler

    fixture = FakeComfy()
    fixture.media = b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jT6sAAAAASUVORK5CYII=")

    class Handler(BaseHTTPRequestHandler):
        def serve(self):
            if self.path == "/fixture-calls":
                payload = json.dumps([(method, route, body.decode() if body else None) for method, route, body in fixture.calls]).encode()
            else:
                data = self.rfile.read(int(self.headers["Content-Length"])) if "Content-Length" in self.headers else None
                try:
                    payload = fixture.open(Request("http://127.0.0.1" + self.path, data=data, headers=dict(self.headers))).read()
                except URLError:
                    self.close_connection = True
                    return
            self.send_response(200)
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

        do_GET = do_POST = serve

        def log_message(self, *_):
            pass

    with HTTPServer(("127.0.0.1", 0), Handler) as http:
        Path(sys.argv[1]).write_text(str(http.server_port), encoding="ascii")
        http.serve_forever()
