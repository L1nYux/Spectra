"""Shared, stdlib-only ComfyUI adapter for all three Spectra modes.

The desktop worker receives trusted, pre-resolved file paths over stdin. Gemini
uses workspace callbacks instead. No arbitrary HTTP routes or shell commands.
"""
import copy
import base64
import json
import mimetypes
import os
import re
import sys
import stat
from hashlib import sha256
from datetime import datetime, timezone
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
MAX_PREVIEW = 8 * 1024 * 1024
TOOLS = json.loads(Path(__file__).with_name("comfy_tools.json").read_text(encoding="utf-8"))


def directory_identity(path):
    info = path.lstat()
    if not stat.S_ISDIR(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x406:
        raise ValueError("The project root must be an ordinary directory.")
    if os.name != "nt":
        return f"{info.st_dev:x}:{info.st_ino:x}"
    import ctypes
    from ctypes import wintypes
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    create = kernel.CreateFileW
    create.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
                       wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE)
    create.restype = wintypes.HANDLE
    get_info = kernel.GetFileInformationByHandle
    get_info.argtypes = (wintypes.HANDLE, wintypes.LPVOID)
    close = kernel.CloseHandle
    close.argtypes = (wintypes.HANDLE,)
    # BY_HANDLE_FILE_INFORMATION, matching the desktop identity format.
    opened = (wintypes.DWORD * 13)()
    handle = create(str(path), 0, 7, None, 3, 0x02200000, None)
    if handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        if not get_info(handle, ctypes.byref(opened)):
            raise ctypes.WinError(ctypes.get_last_error())
        if opened[0] & 0x406 or not (opened[0] & 0x10) or not (opened[11] or opened[12]):
            raise ValueError("The project directory identity cannot be verified.")
        return f"{opened[7]:08x}:{opened[11]:08x}{opened[12]:08x}"
    finally:
        close(handle)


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
        raise RequestRejected(code, "ComfyUI 重定向已拒绝，请填写本机服务的直接地址。")


class ConnectionUnavailable(ValueError):
    def __init__(self, message, timed_out=False):
        super().__init__(message)
        self.timed_out = timed_out


class RequestRejected(ValueError):
    def __init__(self, code, detail):
        super().__init__(f"ComfyUI HTTP {code}: {detail}")
        self.code = code


def task_directory(path):
    for parent in (*reversed(path.parents), path):
        try:
            info = parent.lstat()
        except FileNotFoundError:
            continue
        flags = getattr(info, "st_file_attributes", 0)
        if not stat.S_ISDIR(info.st_mode) or flags & (0x406 if parent == path else 0x400):
            raise ValueError("ComfyUI 任务记录目录不可用。")
    path.mkdir(parents=True, exist_ok=True)
    return path


def write_task_record(path, record):
    temporary = None
    try:
        with NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, suffix=".tmp", delete=False) as stream:
            temporary = Path(stream.name)
            json.dump(record, stream, ensure_ascii=False)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


class Client:
    def __init__(self, url):
        self.url = endpoint(url)
        self.http = build_opener(ProxyHandler({}), NoRedirect())

    def request(self, route, data=None, raw=False, content_type="application/json", maximum=MAX_JSON, on_headers=None, timeout=25):
        body = data if isinstance(data, bytes) else None if data is None else json.dumps(data).encode("utf-8")
        request = Request(self.url + route, data=body, headers={"Content-Type": content_type})
        try:
            with self.http.open(request, timeout=timeout) as response:
                if on_headers:
                    on_headers(response.status)
                payload = response.read(maximum + 1)
        except HTTPError as error:
            if on_headers:
                on_headers(error.code)
                error.close()
                raise RequestRejected(error.code, "") from None
            detail = error.read(8192).decode("utf-8", errors="replace")
            raise RequestRejected(error.code, detail) from None
        except (URLError, OSError) as error:
            timeout_error = isinstance(getattr(error, "reason", error), TimeoutError)
            raise ConnectionUnavailable("无法连接 ComfyUI，或请求超时。请启动服务并检查地址。若刚提交任务，请先查询队列/历史，避免重复生成。", timeout_error) from None
        if len(payload) > maximum:
            raise ValueError("ComfyUI 响应过大，请缩小查询范围或输出文件。")
        if raw:
            return payload
        return json.loads(payload) if payload else {}

    def connection_probe(self):
        outcome = {"Status": 0, "Interface": False}

        def headers(code):
            outcome["Status"] = code

        try:
            stats = self.request("/system_stats", maximum=1024 * 1024, on_headers=headers, timeout=7)
            outcome["Interface"] = isinstance(stats, dict) and isinstance(stats.get("system"), dict) and isinstance(stats.get("devices"), list)
        except RequestRejected as error:
            return {**outcome, "Status": error.code}
        except ConnectionUnavailable as error:
            return {**outcome, "TimedOut": error.timed_out}
        except (ValueError, OSError):
            pass
        return outcome

    def execute(self, tool, args, read_file=None, save_file=None, track=None):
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
            return self.submit(workflow, track)
        if action == "cancel":
            prompt_id = args.get("prompt_id", "")
            if not self.prompt_key(prompt_id):
                raise ValueError("cancel 需要 prompt_id。")
            if not any(item["prompt_id"] == prompt_id for item in self.queue()["pending"]):
                raise ValueError("任务已不在待执行队列。若正在运行，请明确要求 interrupt。")
            if track:
                directory = task_directory(Path(track["directory"]).parent / "cancellations")
                key = sha256((self.url + "\n" + prompt_id).encode("utf-8")).hexdigest()
            self.request("/queue", {"delete": [prompt_id]})
            receipt = {"status": "cancel_requested", "prompt_id": prompt_id}
            if track:
                requested = datetime.now(timezone.utc).isoformat(timespec="milliseconds")
                try:
                    write_task_record(directory / (key + ".json"),
                                      {"Url": self.url, "PromptId": prompt_id, "RequestedUtc": requested})
                except OSError:
                    receipt["warning"] = "ComfyUI 已收到取消请求，但无法保存回执。请刷新队列和历史。"
            return receipt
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
        destination = args.get("destination", "")
        if save_file is None or not destination:
            raise ValueError("download 需要已选项目及新文件 destination。")
        data = self.output_bytes(filename, subfolder, MAX_DOWNLOAD)
        save_file(destination, data)
        return {"status": "saved", "path": destination, "bytes": len(data)}

    def submit(self, workflow, track):
        marker = uuid4().hex
        body = {"prompt": workflow, "client_id": "spectra-" + marker,
                "extra_data": {"spectra_submission_id": marker}}
        if not track:
            result = self.request("/prompt", body)
            return {**result, "status": "submitted" if result.get("prompt_id") else "error"}
        root = task_directory(Path(track["directory"]))
        journal = root / (marker + ".json")
        record = {key: track.get(key) for key in ("Source", "ProjectId", "ProjectName", "ProjectPath", "ProjectIdentity", "ChatId")}
        record.update(Id=marker, Url=self.url, CreatedUtc=datetime.now(timezone.utc).isoformat(), State="confirmation")
        write_task_record(journal, record)
        # A lost response can follow acceptance. Keep the marker and never retry POST.
        try:
            result = self.request("/prompt", body)
            prompt_id = result.get("prompt_id")
            if self.prompt_key(prompt_id):
                record.update(State="submitted", PromptId=prompt_id)
            else:
                record["Error"] = "ComfyUI 未返回可用的任务 ID。"
        except RequestRejected as error:
            record["Error"] = str(error)[:4000]
            if error.code in (400, 401, 403, 404, 405, 413, 415, 422):
                record["State"] = "failed"
        except (ValueError, OSError, AttributeError) as error:
            record["Error"] = str(error)[:4000]
        try:
            write_task_record(journal, record)
        except OSError:
            # The pre-submit record can still recover by marker after a write failure.
            record["Error"] = "无法更新任务记录，可在任务中心查询同一提交。"
        if record["State"] == "submitted":
            return {**result, "status": "submitted", "submission_id": marker}
        return {"status": record["State"], "submission_id": marker,
                "error": record.get("Error"), "message": "请在任务中心查询队列或历史，避免重复提交。"
                if record["State"] == "confirmation" else record.get("Error")}

    @staticmethod
    def prompt_key(value):
        return isinstance(value, str) and 0 < len(value) <= 128 and not any(ord(c) < 32 for c in value)

    @staticmethod
    def marker(row):
        return row[3].get("spectra_submission_id") if isinstance(row, (list, tuple)) and len(row) > 3 and isinstance(row[3], dict) else None

    def task_snapshot(self, ids, markers, browse=False):
        if (not isinstance(ids, list) or len(ids) > 8 or not all(self.prompt_key(i) for i in ids)
                or not isinstance(markers, list) or len(markers) > 8
                or not all(isinstance(m, str) and re.fullmatch(r"[0-9a-f]{32}", m) for m in markers)):
            raise ValueError("ComfyUI 任务查询范围无效。")
        queue = self.request("/queue")
        if not isinstance(queue, dict) or any(not isinstance(queue.get(key), list) for key in ("queue_running", "queue_pending")):
            raise ValueError("ComfyUI 队列响应格式无效。")
        queued, matches = {}, {marker: set() for marker in markers}
        for key, state in (("queue_running", "running"), ("queue_pending", "pending")):
            for row in queue.get(key, []):
                if not isinstance(row, (list, tuple)) or len(row) < 2 or not self.prompt_key(row[1]):
                    continue
                queued.setdefault(row[1], state)
                marker = self.marker(row)
                if isinstance(marker, str) and marker in matches:
                    matches[marker].add(row[1])
        recent = self.request("/history?max_items=40") if markers or browse else {}
        for prompt_id, item in recent.items():
            marker = self.marker(item.get("prompt"))
            if isinstance(marker, str) and marker in matches and self.prompt_key(prompt_id):
                matches[marker].add(prompt_id)
        found = {marker: next(iter(values)) for marker, values in matches.items() if len(values) == 1}
        jobs = {}
        for prompt_id in dict.fromkeys([*ids, *found.values()]):
            item = recent.get(prompt_id)
            if item is None and prompt_id not in queued:
                item = self.request("/history/" + quote(prompt_id, safe="")).get(prompt_id)
            jobs[prompt_id] = self.task_state(item) if item is not None else {"State": queued.get(prompt_id, "unknown")}
        return {"Jobs": jobs, "Matches": found,
                "Queue": [{"PromptId": key, "State": state} for key, state in list(queued.items())[:80]] if browse else [],
                "History": list(recent)[-40:][::-1] if browse else []}

    def task_state(self, item):
        status = item.get("status", {})
        for event in reversed(status.get("messages", [])):
            if isinstance(event, (list, tuple)) and len(event) == 2 and event[0] in {"execution_error", "execution_interrupted"}:
                info = event[1] if isinstance(event[1], dict) else {}
                detail = " · ".join(str(info[key]) for key in ("node_id", "node_type", "exception_type", "exception_message") if info.get(key))
                state = "canceled" if event[0] == "execution_interrupted" else "failed"
                return {"State": state, "Detail": (detail or event[0])[:4000]}
        if status.get("status_str") in ("canceled", "cancelled"):
            return {"State": "canceled"}
        if status.get("status_str") == "error":
            return {"State": "failed", "Detail": "ComfyUI 返回执行错误。"}
        if status.get("completed") is True:
            outputs = []
            for output in self.history(item)["outputs"]:
                filename, folder = output.get("filename"), output.get("subfolder", "")
                if output.get("type", "output") != "output":
                    continue
                try:
                    self.output_path(filename, folder)
                except ValueError:
                    continue
                outputs.append({"Filename": filename, "Subfolder": folder})
                if len(outputs) == 20:
                    break
            return {"State": "completed", "Outputs": outputs}
        return {"State": "unknown"}

    def output_bytes(self, filename, subfolder, maximum):
        self.output_path(filename, subfolder)
        return self.request("/view?" + urlencode({"filename": filename, "subfolder": subfolder, "type": "output"}), raw=True, maximum=maximum)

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
            identity = request.get("project_identity")
            if identity and directory_identity(Path(request["project_root"])) != identity:
                raise ValueError("保存目标的项目目录已变更。")
            try:
                save_new_file(target, data)
            except FileExistsError:
                raise ValueError("下载目标已存在，禁止覆盖。") from None

        client = Client(request["url"])
        args = request["arguments"]
        if request["tool"] == "connection_probe":
            result = client.connection_probe()
        elif request["tool"] == "task_snapshot":
            result = client.task_snapshot(args["ids"], args["markers"], args["browse"])
        elif request["tool"] == "task_preview":
            result = base64.b64encode(client.output_bytes(args["filename"], args["subfolder"], MAX_PREVIEW)).decode("ascii")
        else:
            result = client.execute(request["tool"], args, read_file, save_file, request.get("track"))
        print(json.dumps({"result": result}, ensure_ascii=False))
    except Exception as error:
        print(json.dumps({"error": str(error), "connection_unavailable": isinstance(error, ConnectionUnavailable)}, ensure_ascii=False))


if __name__ == "__main__":
    worker()
