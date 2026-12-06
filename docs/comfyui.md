# Spectra 与 ComfyUI

本地模型、API 模型和 Gemini 网页模式共用一套 ComfyUI 适配器。无需另外安装 Python、MCP 插件或修改 ComfyUI。Spectra 复用内置 Python 运行时，适配器只用标准库访问 ComfyUI 原生 HTTP API。

## 配置

1. 启动自己的 ComfyUI，确认浏览器能打开其页面。
2. 在 Spectra 的扩展管理页找到「ComfyUI 连接」。Gemini 控制台也有同一设置面板。
3. 填写实际地址，默认 `http://127.0.0.1:8188`，点击「测试连接」，保存。
4. 分别勾选需要启用的模式。配置全局共用，后续调用生效；进行中的本地/API 对话使用开始请求时的连接快照。
5. 本地/API 模型需要支持工具调用，并在对话中启用工具。Gemini 使用原有共享/MCP 连接；更新 Spectra 后需停止并重新启动共享，必要时刷新 Gemini Custom App 的工具列表。

仅接受 `http://127.0.0.1:端口` 或 `http://localhost:端口`。不会通过系统代理访问，不跟随重定向。ComfyUI 端口不需要通过公网隧道暴露；Gemini 沿用 Spectra 的 OAuth 通道，在电脑本机转发调用。

## 可用工具

| 工具 | action | 行为 |
| --- | --- | --- |
| `comfyui_query` | `status` | 系统信息、显存与队列概况 |
| `comfyui_query` | `nodes` | 按类名查询输入结构，或按名称搜索节点 |
| `comfyui_query` | `models` | 列出模型目录及其中的模型文件 |
| `comfyui_query` | `queue` | 查看运行中和等待中的任务 ID |
| `comfyui_query` | `history` | 查询历史任务状态、错误和输出文件 |
| `comfyui_control` | `run` | 提交 API 格式工作流，支持覆盖指定节点的输入 |
| `comfyui_control` | `cancel` | 按 prompt_id 取消一个等待任务 |
| `comfyui_control` | `interrupt` | 停止 ComfyUI 当前全局任务 |
| `comfyui_control` | `free` | 请求卸载模型、释放缓存与显存 |
| `comfyui_control` | `upload` | 将所选工程中的 PNG/JPEG/WebP/GIF 上传到 input |
| `comfyui_control` | `download` | 从 output 目录取回文件，另存到所选工程中的新文件 |

查询无需写操作审批。生成、上传、下载、取消、中断和释放内存都需要现有写操作权限与审批；「允许项目文件编辑」不会自动批准这些操作。「只读」会阻止控制操作。Gemini 控制操作返回 pending，用户批准后，模型调用 `command_poll(id)` 执行并获得结果；重复轮询不会重复生成。

文件操作仅能使用当前工程内的可见相对路径。下载不能覆盖已有文件，父目录须事先存在。上传最多 16 MiB，下载最多 128 MiB，工作流最多 1 MiB（Gemini 审批请求整体也限制为 1 MiB）。工作流文件在审批前展开并冻结；上传审批绑定文件内容哈希。Gemini 在执行前还会检查连接地址、启用状态和工程版本。文件下载会先写临时文件，再发布完整的新文件。

工作流可使用已安装节点；缺失的节点、模型、输入错误由 ComfyUI 返回。此接入不安装节点/模型、不管理 ComfyUI 进程，也不额外配置付费节点凭据。工作流中需要联网或付费的节点仍取决于 ComfyUI 自身配置，提交前应核对具体服务。

## 对话示例

> 检查 ComfyUI 连接，列出 checkpoints 模型和可用的图像生成节点。

> 读取当前工程的 workflows/portrait_api.json，把节点 6 的 text 改为“暖色天空下的海岸公路”，运行后查询任务状态，把结果下载为 portrait.png。

直接调用的参数示例：

```json
{
  "action": "run",
  "path": "workflows/portrait_api.json",
  "overrides": {
    "6": {"text": "暖色天空下的海岸公路"},
    "3": {"seed": 20261204, "steps": 24}
  }
}
```

这里的节点 ID 和输入名必须对应实际文件。ComfyUI 的画布 JSON（包含 nodes/links）不可直接执行，需要启用开发选项后导出 API 格式。也可直接传入 `workflow` 对象，和 `path` 二选一。

`run` 返回 submitted 表示 ComfyUI 已接收提交。也可用 `comfyui_query(action="history", prompt_id="…")` 查询状态和输出描述，再把 filename、subfolder 传给 download。

Gemini 网页无法直接打开 `127.0.0.1` 输出链接。先下载到项目，再调用 `file_read_media` 查看；大视频也可使用原有网页文件快传。

## 任务中心

打开「任务中心 → ComfyUI」，可检查来自本地、API 和 Gemini 的提交。记录包含原连接、来源和提交时的项目。同一连接上的相同任务 ID 只显示一行，切换连接设置和重启 Spectra 后仍按原地址查询。面板打开并选中时分批轮询，已完成或失败的记录保留最后结果。ComfyUI 可达但队列和历史都没有记录时显示「状态未知」。

打开「详情与输出」可读失败节点与错误、预览支持的图片，并按现有审批保存到提交时的项目。任务中心会在审批前及写入前核对项目目录标识。旧任务需要先选择项目，再在审批中确认完整路径。目标须为已有项目目录中的新文件。图片预览读取至多 8 MiB，使用本机支持的解码格式。

提交超时时会保留「提交结果待确认」。点「查队列和历史」可查看原连接当前队列和最近历史。只有服务器返回唯一匹配的提交标记时，才会自动关联任务 ID。适配器不会自动重试提交。

「取消排队」请求从指定连接的等待队列移除任务。模型工具和任务中心共用取消回执。队列和历史暂时查不到任务时，面板保留「已请求取消」并低频查询。如果服务随后报告「运行中」，面板会恢复常规轮询。选择「全局中断」时，审批会列出连接和作用范围。它会中断该连接上当前执行的任务，范围包括其他客户端提交的任务。

## 开发与验证

共享协议与实现位于 `gemini/comfy_tools.json`、`gemini/comfy_bridge.py`；桌面适配和配置 UI 位于 `src/ComfyUI.cs`；Gemini 工具在 `gemini/serve.py` 注册。

更改 Python 文件后，用 Windows Python 3.13 重新打包运行时，再构建：

```powershell
python gemini/pack_runtime.py .build/lsm-python .build/gemini-runtime.zip
./build.ps1
python tests/check_comfy.py
$env:PYTHONPATH = "$PWD/.build/lsm-python"
python tests/check_comfy_gemini.py
./tests/verify.ps1 -ComfyUI
# 以下验收需要本机回环网络和本次构建的 EXE：
./tests/verify-comfy-tasks.ps1 -AppPath .build/Spectra.exe
./tests/verify-comfy-tasks.ps1 -AppPath .build/Spectra.exe -LiveUrl http://127.0.0.1:8188
# 允许本机网络的环境中，还应运行完整 OAuth/HTTP 测试：
python tests/check_gemini.py gemini/serve.py --projects --approvals
```

`check_comfy.py` 使用 HTTP 拦截验证请求，`check_comfy_gemini.py` 直接测试实际注册的 Gemini 工具处理函数及审批语义。桌面任务验收默认启动两个临时回环夹具。指定 `-LiveUrl` 后会查询该连接的真实队列，仅在队列空闲时提交一张 16×16 的本机纯色图片。

原生接口参考：[ComfyUI Server Routes](https://docs.comfy.org/development/comfyui-server/comms_routes)。
