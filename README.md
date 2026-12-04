# Spectra · 光谱工作台

> **把本地大模型、 API 与网页版 Gemini 放进同一束光里——打开就能用的 Windows AI 工作台**

过去用 AI 写代码、理文档，往往要在好几个地方来回切换：本地跑模型要折腾命令行和服务端口，调云端 API 要自己找套壳客户端，想让网页版 Gemini 看看本地工程里的文件还得手动复制粘贴……

**Spectra（光谱工作台）** 把这三种能力收拢到一个干净、轻快的单文件桌面程序里：**一个工作台，三道光谱**——翡翠绿代表完全离线的本地推理，钴蓝色代表高速联网的云端模型，琥珀金代表把网页版 Gemini 安全接进你电脑工程目录的实时桥接。

无需安装运行环境，无需配置复杂服务，**双击 `Spectra.exe` 即可开工**。

### 立即下载（Windows 10 / 11 64 位便携版）

* **[点击直接下载最新版：`Spectra-win-x64.zip`](https://github.com/L1nYux/Spectra/releases/latest/download/Spectra-win-x64.zip)**
* [前往 Releases 页面查看全部版本与 SHA-256 校验值](https://github.com/L1nYux/Spectra/releases)

## v1.1.0 更新

* 新增 ComfyUI 连接，本地、API 和 Gemini 三种模式共用节点查询、工作流提交、任务管理及图片传输能力，生成和变更操作沿用桌面审批。
* 新增 Codex 只读审查的任务管理、独立审批、任务中心摘要、取消及一次原线程复查。每轮使用经过筛选的独立工程文本副本。
* 修复 Gemini MCP 的独立 SSE 连接兼容性，以及 Windows 重定向输入的 UTF-8 BOM 问题。

**Codex 当前处于实验接入阶段。** 已在 Gemini 网页与真实 Codex 模型上完成合成工程验收。正式启动入口尚待接入经过验证的 Windows 隔离后端，开启「启用 Codex 任务」后仍会报告不可用。请以控制台的就绪提示为准。详细进展见 [Codex 接入与验收记录](docs/codex-integration-architecture.md)。

---

## 核心功能亮点

### 1. 自动发现并直连本地大模型，无需命令行
* **开机即找模型，不用命令行**：打开本地模式，Spectra 会自动扫描程序旁的 `models\`、系统「文档\Models」以及你本机 **Ollama** 已经下载好的模型缓存，把能用的 GGUF 模型直接列出来，点一下就能聊。
* **引擎内置，不需要另外装 Ollama**：本地推理引擎直接打包在程序内部，首次推理自动就绪，消息、指令与上下文全部留在你自己的电脑内存与硬盘里，绝不走外网。
* **断点复用与精细调控**：连续对话自动复用前文 KV 缓存，出字更快；需要微调时，展开高级参数就能直接控制输出上限、采样温度、线程数、GPU 卸载层数（支持 CPU / Vulkan / CUDA 构建）以及思考模式。

### 2. 联网多模型工作台，支持接入API
* **主流接口一套通吃**：同时支持 **OpenAI 兼容接口** 与 **Anthropic Messages** 原生协议。你可以保存多套服务商预设（DeepSeek、Claude、OpenAI、中转站等），在输入框下方随时一键切换；还能直接点击「拉取模型列表」和「测试连接」。
* **不只是文字——图片、视频、音频、PDF 直接丢进来**：支持拖入文件或直接 `Ctrl+V` 粘贴剪贴板截图，让模型读图、看视频、听音频或审阅 PDF。系统还会提前检查所选模型是否支持对应媒体类型，避免白跑一轮请求。
* **双模型并排对比（Battle Mode）**：对某一条回答拿不准？右键「对比模型」，挑两个不同的模型（甚至让本地小模型和云端旗舰同台 PK）用完全相同的输入并排作答，首字速度、总耗时、Token 消耗一目了然，满意哪份就采纳哪份。
* **让 AI 安全帮你改项目代码**：给对话绑定一个本地工程目录，AI 就能自主搜索文件、查看 Git 差异、读取资料甚至修改代码。所有文件写入与命令执行都受你设定的权限控制（只读 / 写入前弹窗审批 / 允许项目编辑），每次改动自带差异预览（Diff）和**一键回滚检查点**。

### 3. 把网页版 Gemini 接进你的本地工作区（Beta）
* **使用网页版 Gemini 的能力，直接读写本地工程**：用不上antigravity，但想让 Gemini 或 Gemini Task 直接分析、修改你硬盘里的代码库？切换到琥珀色的「Gemini 网页」模式即可。
* **一键生成临时 HTTPS 隧道，免域名免服务器**：程序内置安全隧道与本地 MCP 服务，点一下「保存并启动」就能自动拉起公网加密通道和一次性授权 PIN 码（也支持绑定自己的域名或命名隧道）。在 Gemini 网页版的 Custom Apps 里填入地址并输入 PIN，就能立刻把你的本机文件夹变成 Gemini 的原生工作区。
* **安全护栏**：Gemini 只能访问你明确选中的工程目录，系统敏感目录、隐藏文件、私钥证书统统自动拦截；写操作和命令执行依然需要你在桌面端点头审批，改错了同样可以一键回滚。
* **网页对话文件快传**：临时只想往 Gemini 网页窗口传几张图或文档？选好文件后直接把「拖到 Gemini 对话」按钮拖进浏览器即可，省去翻文件夹的麻烦。

### 4. 光学桌面体验
（受 Obsidian Prism 启发）
* **四套深浅光学主题**：
  * ☀️ **白昼冷晶**（明快通透） · **暖白画册**（柔和护眼纸感）
  * 🌙 **深空黑曜**（高对比冷调深色） · **暖炭玄岩**（低蓝光夜间炭黑）
* **有呼吸感的光学反馈，静止时零耗电**：
  * **平滑切换工作模式**：在本地、联网与 Gemini 网页之间切换时，选中底板滑到目标标签，工作区内容轻移淡入，主题色同步渐变。「专注编码」使用简短过渡，「静默省电」以及关闭 Windows 动画效果时直接切换。
  * **近场棱镜边光**：鼠标滑过卡片与输入框时，边框会泛起随指针流动的微光；移开即恢复静默，不占后台性能。
  * **顶部地平线余晖与语义状态条**：模型生成时，工作区顶部会亮起柔和的流光；需要你审批操作时切换为琥珀金提醒，完成时轻闪翡翠绿，平日起居则保持 **0fps** 静态省电（还可在设置中切换「完整光效 / 专注编码 / 静默省电」三档）。
  * **看得见的上下文试管**：输入框下方的小巧玻璃试管实时显示当前上下文占用比例与颜色预警，点击即可打开「上下文检查器」，手动勾选或临时排除任意历史轮次、附件或指令。
  * **流畅的阅读与导航**：长代码块支持一键折叠/展开，`Alt + ↑ / ↓` 快速在对话消息间上下跳转，`Ctrl + K` 随时呼出全局命令面板。

### 5. 效率细节
* **ComfyUI 联动**：本地、API 和 Gemini 三种模式共用本机 ComfyUI 连接。可查询节点/模型、提交 API 格式工作流、修改输入参数、查询和取消任务、上传图片、下载生成结果。到「扩展与工具」中的「ComfyUI 连接」设置地址（默认 `http://127.0.0.1:8188`）；Gemini 控制台也有相同设置。生成和变更操作沿用桌面审批。[配置与使用说明](docs/comfyui.md)。
* **扩展、Skill 与模型系统指令**：支持导入 JSON 文本转换插件、Markdown 形式的 Skill（支持按需加载）以及外部 MCP 工具服务；内置主流模型系列的系统指令库（`jailbreak/` 目录），打开开关即可一键预览并启用。
* **分支试错与会话包分享**：从历史任意一轮「分叉为新对话」或「编辑后重发」，不影响原对话主线；还能把整段对话连同图片附件一起打包成 `.hchat` 文件发给朋友，对方导入就能接续查看。
* **断电崩不了、密钥不外泄**：800ms 自动保存草稿，写入采用原子日志防损坏，中断的生成任务重启后自动保留到「待重试」；所有 API Key 和授权凭据均使用 Windows 当前用户加密保护（DPAPI），离开你的电脑无人能解。

### 6. 妙妙工具
* **部分主流模型越狱**：在“模型设置”界面选择相应的md文件并打开后，开启另一种AI体验
---

## 快速上手

1. **解压即用**：下载 [**`Spectra-win-x64.zip`**](https://github.com/L1nYux/Spectra/releases/latest/download/Spectra-win-x64.zip) 后解压到任意英文或中文路径文件夹（保留同目录下的 `jailbreak\` 与 `models\` 文件夹）。
2. **启动程序**：双击 **`Spectra.exe`**（Windows 10/11 64 位，系统自带 .NET Framework 4.8，无需额外安装）。
3. **选择你最顺手的模式**：
   * **想免费离线玩本地模型**：把 `.gguf` 模型文件放进程序旁的 `models\` 文件夹（或如果你电脑本来就有 Ollama 模型），打开右上角「本地模式 → 模型设置」直接点选即可开聊。
   * **想连 DeepSeek / Claude / OpenAI 等云端模型**：点右上角「联网模式 → 模型设置」，填好 API 地址、模型名称与 Key，点击「测试连接」通过即可使用。
   * **想让网页版 Gemini 读写本地项目**：点右上角「Gemini 网页」，添加一个工程文件夹，勾选「生成临时 HTTPS 地址」后点击「保存并启动」，按页面上的三步提示把 MCP URL 和 PIN 填入 Gemini 网页版即可。
4. **常用快捷键**：
   * `Ctrl + K`：打开全局命令面板（搜对话、切模型、改外观、开审计）
   * `Ctrl + N`：新建对话
   * `Ctrl + Shift + T`：快速切换同明暗下的光学配色预设
   * `Alt + ↑ / ↓`：在长对话中快速跳转到上一条 / 下一条消息

---

## ComfyUI 使用

1. 启动本机 ComfyUI，确认其页面可访问。
2. 在 Spectra 的「扩展与工具 → ComfyUI 连接」中填写地址，默认 `http://127.0.0.1:8188`，测试连接并保存，勾选需要使用的模式。
3. 在支持工具调用的模型对话中启用工具，或在 Gemini 中选择 Spectra 连接器，要求查询模型、提交 API 格式工作流或获取生成结果。
4. 在桌面端核对并批准工作流提交、上传、下载等变更操作。工作流需要的节点和模型由你已有的 ComfyUI 提供。

完整工具列表、工作流示例与中断语义见 [ComfyUI 配置与使用说明](docs/comfyui.md)。

## Codex 只读审查实验

「Gemini 网页工程」页新增「Codex 只读审查」设置。任务中心支持显示审批、运行状态、停止和结果摘要。每轮审查副本沿用可见文件、密钥排除与根目录 `.gitignore` 规则，单个 UTF-8 文本文件上限 256 KiB，整轮上限 64 MiB。复查需要新的审批并生成新副本。

正式执行仍受本机隔离门槛限制。开发者可通过后文的合成工程测试验收协议、Windows MXC 与真实 App Server，具体结果见 [架构文档](docs/codex-integration-architecture.md)。

## 背后的技术底座

Spectra 追求“外在轻盈好看、内里扎实可靠”。它没有使用臃肿的浏览器套壳框架，而是基于以下核心技术打造：

* **原生桌面界面**：C# + Windows Presentation Foundation (WPF / .NET Framework 4.8)，单进程低内存占用，原生 ClearType 字体渲染与平滑硬件加速动效；视觉与光效理念效仿开源项目 [Obsidian Prism](https://github.com/RMvdesi/obsidian-prism)。
* **内置本地推理**：内嵌编译自 **llama.cpp (v1.1.0)** 的独立本地推理引擎，通过匿名管道二进制帧流式通信，支持 KV 前缀缓存复用与原生工具调用。
* **安全网页桥接**：内置精简 Python 运行时、`local-shell-mcp` OAuth 服务端与 **Cloudflare Tunnel** 临时加密通道，让网页端通过标准 MCP 协议安全触达受控的本地目录。
* **本机隐私与安全**：凭据采用 Windows DPAPI CurrentUser 加密存储；本地文件操作严格拦截符号链接、硬链接、隐藏文件与系统敏感目录，并全程记录可回溯的审计日志与回滚检查点。
* **模型越狱**：引用开源项目[jailbreaks](https://github.com/togg53192-cmd/jailbreaks)。使用时请遵守道德与法律法规

> **开发者说明**：如果你需要从源码自行构建 CPU / Vulkan / CUDA 版本，或查阅内部协议、Schema 与阶段交接文档，请参阅 [阶段交接与开发文档](docs/stages/README.md) 及构建脚本 [build.ps1](build.ps1)。

## 从源码构建与验证

在 Windows x64 上准备 Python 3.13、.NET Framework 4.8、CMake、Ninja 和支持 C++ 的编译器。CPU 构建需要 AVX2。将固定版本的 llama.cpp 放入 `.build/llama-sparse`。

```powershell
git clone --filter=blob:none --sparse --branch v1.1.0 https://github.com/ggml-org/llama.cpp.git .build/llama-sparse
git -C .build/llama-sparse sparse-checkout set cmake common ggml include licenses src vendor
git -C .build/llama-sparse checkout 171527522610996f5f0acf12334e185156ca8f44
python -m pip install --only-binary=:all: --target .build/lsm-python -r gemini/requirements-win-x64.txt
python gemini/pack_runtime.py .build/lsm-python .build/gemini-runtime.zip
./build.ps1
```

生成包含程序、说明和模型指令的便携 ZIP。

```powershell
./package.ps1
```

在构建后的程序上运行回归。

```powershell
./tests/verify.ps1
./tests/verify.ps1 -GeminiRuntime
./tests/verify.ps1 -ComfyUI
$env:PYTHONPATH = (Resolve-Path .build/lsm-python).Path
python tests/check_gemini.py gemini/serve.py --projects --approvals
python tests/check_comfy.py
python tests/check_comfy_gemini.py
python tests/check_codex.py -v
python tests/check_codex_snapshot.py -v
python tests/check_codex_gemini.py
```

真实 Windows MXC 与 App Server 测试需额外安装受支持的官方 Codex。它们仅使用合成文件，本机 App Server 测试的模型响应由夹具提供。

```powershell
python tests/check_codex_windows.py (Get-Command codex.exe).Source --scratch .build --review-copy
python tests/check_codex_app_server.py (Get-Command codex.exe).Source --scratch .build
```
