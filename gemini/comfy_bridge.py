"""Shared, stdlib-only ComfyUI adapter for all three Spectra modes.

The desktop worker receives trusted, pre-resolved file paths over stdin. Gemini
uses workspace callbacks instead. No arbitrary HTTP routes or shell commands.
"""
import copy
import json
import mimetypes
import os
import re
import sys
import stat
from hashlib import sha256
from pathlib import Path
from tempfile import NamedTemporaryFile
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener
from uuid import uuid4

MAX_JSON = 16 * 1024 * 1024
MAX_WORKFLOW = 1024 * 1024
MAX_UPLOAD = 16 * 1024 * 1024
MAX_DOWNLOAD = 128 * 1024 * 1024
TOOLS = json.loads(Path(__file__).with_name("comfy_tools.json").read_text(encoding="utf-8"))


def save_new_file(target, data):
    """Publish a complete download without overwriting an existing file."""
    target = Path(target)
    temporary = None
    try:
        with NamedTemporaryFile(dir=target.parent, prefix=".spectra-comfy-", delete=False) as stream:
            temporary = Path(stream.name)
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        if os.name == "nt":
            os.rename(temporary, target)  # Windows rename never replaces a target.
        else:
            os.link(temporary, target)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def endpoint(value):
    value = str(value).strip().rstrip("/")
    parsed = urlsplit(value)
    if (parsed.scheme != "http" or parsed.hostname not in {"127.0.0.1", "localhost"}
            or parsed.username is not None or parsed.password is not None
            or parsed.query or parsed.fragment or parsed.path or not parsed.port):
        raise ValueError("ComfyUI 地址须为 http://127.0.0.1:端口（或 localhost）。")
    return f"http://127.0.0.1:{parsed.port}"


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ValueError("ComfyUI 重定向已拒绝，请填写本机服务的直接地址。")


class Client:
    def __init__(self, url):
        self.url = endpoint(url)
        self.http = build_opener(ProxyHandler({}), NoRedirect())

    def request(self, route, data=None, raw=False, content_type="application/json", maximum=MAX_JSON):
        body = data if isinstance(data, bytes) else None if data is None else json.dumps(data).encode("utf-8")
        request = Request(self.url + route, data=body, headers={"Content-Type": content_type})
        try:
            with self.http.open(request, timeout=25) as response:
                payload = response.read(maximum + 1)
        except HTTPError as error:
            detail = error.read(8192).decode("utf-8", errors="replace")
            raise ValueError(f"ComfyUI HTTP {error.code}: {detail}") from None
        except (URLError, TimeoutError, OSError):
            raise ValueError("无法连接 ComfyUI，或请求超时。请启动服务并检查地址。若刚提交任务，请先查询队列/历史，避免重复生成。") from None
        if len(payload) > maximum:
            raise ValueError("ComfyUI 响应过大，请缩小查询范围或输出文件。")
        if raw:
            return payload
        return json.loads(payload) if payload else {}

    def execute(self, tool, args, read_file=None, save_file=None):
        spec = next((s for s in TOOLS if s["name"] == tool), None)
        if not spec or not isinstance(args, dict) or set(args) - set(spec["parameters"]["properties"]):
            raise ValueError("未知 ComfyUI 工具或参数。")
        action = args.get("action")
        if action not in spec["parameters"]["properties"]["action"]["enum"]:
            raise ValueError("未知 ComfyUI 操作。")
        if tool == "comfyui_query":
            limit = args.get("limit", 20)
            if type(limit) is not int or not 1 <= limit <= 100:
                raise ValueError("limit 须为 1..100。")
            name = args.get("name", "")
            prompt_id = args.get("prompt_id", "")
            if not isinstance(name, str) or not isinstance(prompt_id, str):
                raise ValueError("name 和 prompt_id 须为字符串。")
            if action == "status":
                return {"url": self.url, "system": self.request("/system_stats"), "queue": self.queue()}
            if action == "queue":
                return self.queue()
            if action == "models":
                items = self.request("/models" + ("/" + quote(name, safe="") if name else ""))
                return {"items": items[:limit], "total": len(items), "truncated": len(items) > limit}
            if action == "nodes":
                if name:
                    info = self.request("/object_info/" + quote(name, safe=""))
                    if name in info:
                        return {"nodes": info}
                info = self.request("/object_info")
                matches = [{"class_type": key, "display_name": val.get("display_name", key),
                            "category": val.get("category", "")}
                           for key, val in sorted(info.items())
                           if name.casefold() in (key + " " + val.get("display_name", "")).casefold()]
                return {"nodes": matches[:limit], "total": len(matches), "truncated": len(matches) > limit}
            route = "/history/" + quote(prompt_id, safe="") if prompt_id else "/history?max_items=" + str(limit)
            jobs = self.request(route)
            result = {key: self.history(item) for key, item in list(jobs.items())[-limit:]}
            if prompt_id and not result:
                queue = self.queue()
                status = "running" if any(i["prompt_id"] == prompt_id for i in queue["running"]) else "pending" if any(i["prompt_id"] == prompt_id for i in queue["pending"]) else "unknown"
                return {"prompt_id": prompt_id, "status": status}
            return {"jobs": result}
        if action == "run":
            workflow = args.get("workflow")
            path = args.get("path", "")
            if bool(workflow) == bool(path):
                raise ValueError("run 须提供 workflow 或项目 JSON path，二选一。")
            if path:
                if read_file is None:
                    raise ValueError("请先选择项目以读取工作流。")
                workflow = json.loads(read_file(path, MAX_WORKFLOW).decode("utf-8-sig"))
            if isinstance(workflow, dict) and "prompt" in workflow:
                workflow = workflow["prompt"]
            workflow = copy.deepcopy(workflow)
            if (not isinstance(workflow, dict) or not workflow or "nodes" in workflow
                    or not all(isinstance(node, dict) and isinstance(node.get("class_type"), str)
                               and isinstance(node.get("inputs"), dict) for node in workflow.values())):
                raise ValueError("需要 API 格式工作流（节点 ID → class_type/inputs），请从 ComfyUI 导出 API 格式；画布 JSON 不可执行。")
            overrides = args.get("overrides", {})
            if not isinstance(overrides, dict):
                raise ValueError("overrides 须为 节点ID → 输入名/值 对象。")
            for node_id, changes in overrides.items():
                if node_id not in workflow or not isinstance(changes, dict) or set(changes) - set(workflow[node_id]["inputs"]):
                    raise ValueError("覆盖参数须指向工作流中已有节点与输入。")
                workflow[node_id]["inputs"].update(changes)
            if len(json.dumps(workflow).encode("utf-8")) > MAX_WORKFLOW:
                raise ValueError("工作流最多 1 MiB。")
            # No automatic retries: an HTTP timeout may happen after acceptance.
            result = self.request("/prompt", {"prompt": workflow, "client_id": "spectra-" + uuid4().hex})
            return {"status": "submitted", **result} if result.get("prompt_id") else {"status": "error", **result}
        if action == "cancel":
            prompt_id = args.get("prompt_id", "")
            if not isinstance(prompt_id, str) or not prompt_id:
                raise ValueError("cancel 需要 prompt_id。")
            if not any(item["prompt_id"] == prompt_id for item in self.queue()["pending"]):
                raise ValueError("任务已不在待执行队列。若正在运行，请明确要求 interrupt。")
            self.request("/queue", {"delete": [prompt_id]})
            return {"status": "cancel_requested", "prompt_id": prompt_id}
        if action == "interrupt":
            self.request("/interrupt", {})
            return {"status": "interrupt_requested", "message": "停止当前全局执行任务。"}
        if action == "free":
            self.request("/free", {"unload_models": True, "free_memory": True})
            return {"status": "free_requested"}
        if action == "upload":
            path = args.get("path", "")
            if read_file is None or not path:
                raise ValueError("upload 需要已选项目及图片 path。")
            filename = Path(path).name
            if Path(filename).suffix.lower() not in {".png", ".jpg", ".jpeg", ".webp", ".gif"}:
                raise ValueError("仅支持 PNG/JPEG/WebP/GIF 图片上传。")
            data = read_file(path, MAX_UPLOAD)
            # An unpredictable name avoids ComfyUI's silent auto-renaming races.
            filename = "spectra_" + uuid4().hex + Path(filename).suffix.lower()
            boundary = "spectra" + uuid4().hex
            mime = mimetypes.guess_type(filename)[0] or "application/octet-stream"
            body = (f'--{boundary}\r\nContent-Disposition: form-data; name="image"; filename="{filename}"\r\nContent-Type: {mime}\r\n\r\n'.encode()
                    + data + f'\r\n--{boundary}\r\nContent-Disposition: form-data; name="type"\r\n\r\ninput\r\n--{boundary}\r\nContent-Disposition: form-data; name="overwrite"\r\n\r\nfalse\r\n--{boundary}--\r\n'.encode())
            return self.request("/upload/image", body, content_type="multipart/form-data; boundary=" + boundary)
        filename, subfolder = args.get("filename", ""), args.get("subfolder", "")
        self.output_path(filename, subfolder)
        destination = args.get("destination", "")
        if save_file is None or not destination:
            raise ValueError("download 需要已选项目及新文件 destination。")
        data = self.request("/view?" + urlencode({"filename": filename, "subfolder": subfolder, "type": "output"}), raw=True, maximum=MAX_DOWNLOAD)
        save_file(destination, data)
        return {"status": "saved", "path": destination, "bytes": len(data)}

    @staticmethod
    def output_path(filename, subfolder):
        if not isinstance(filename, str) or not isinstance(subfolder, str) or not filename:
            raise ValueError("需要历史记录中的 filename/subfolder。")
        parts = [filename, *subfolder.replace("\\", "/").split("/")] if subfolder else [filename]
        if any(not part or part in {".", ".."} or re.search(r'[<>:"/\\|?*\x00-\x1f]', part) for part in parts):
            raise ValueError("输出路径无效。")

    def queue(self):
        value = self.request("/queue")
        return {name: [{"number": row[0], "prompt_id": row[1]} for row in value.get(key, [])]
                for name, key in (("running", "queue_running"), ("pending", "queue_pending"))}

    def history(self, item):
        outputs = []
        for node_id, node in item.get("outputs", {}).items():
            for kind, files in node.items():
                if not isinstance(files, list):
                    continue
                for file in files:
                    if isinstance(file, dict) and "filename" in file:
                        descriptor = {"node_id": node_id, "kind": kind, **file}
                        descriptor["url"] = self.url + "/view?" + urlencode({key: file.get(key, "output" if key == "type" else "") for key in ("filename", "subfolder", "type")})
                        outputs.append(descriptor)
        return {"status": item.get("status", {}), "outputs": outputs}


def worker():
    sys.stdin.reconfigure(encoding="utf-8")
    sys.stdout.reconfigure(encoding="utf-8")
    try:
        request = json.loads(sys.stdin.read(MAX_WORKFLOW * 2 + 1))

        def read_file(_relative, maximum):
            target = checked_path(request["read_path"])
            with target.open("rb") as stream:
                data = stream.read(maximum + 1)
            if len(data) > maximum or not data:
                raise ValueError("文件为空或超过大小限制。")
            if request.get("source_hash") and sha256(data).hexdigest() != request["source_hash"]:
                raise ValueError("上传文件在审批后已改变，请重新申请。")
            return data

        def checked_path(value, create=False):
            root, target = Path(request["project_root"]), Path(value)
            parts = target.relative_to(root).parts
            if not parts:
                raise ValueError("需要项目内的文件路径。")
            current = root
            for index, part in enumerate((None, *parts)):
                if part is not None:
                    current /= part
                if create and index == len(parts) and not current.exists():
                    continue
                info = current.lstat()
                if (current.is_symlink() or getattr(info, "st_file_attributes", 0) & (0x400 | 0x2 | 0x4)
                        or stat.S_ISREG(info.st_mode) and info.st_nlink != 1):
                    raise ValueError("链接、隐藏、系统文件不可用。")
            return target

        def save_file(_relative, data):
            target = checked_path(request["save_path"], create=True)
            try:
                save_new_file(target, data)
            except FileExistsError:
                raise ValueError("下载目标已存在，禁止覆盖。") from None

        result = Client(request["url"]).execute(request["tool"], request["arguments"], read_file, save_file)
        print(json.dumps({"result": result}, ensure_ascii=False))
    except Exception as error:
        print(json.dumps({"error": str(error)}, ensure_ascii=False))


if __name__ == "__main__":
    worker()
