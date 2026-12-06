# Spectra · 光谱工作台

> **把本地大模型、 API 与网页版 Gemini 放进同一束光里——打开就能用的 Windows AI 工作台**

过去用 AI 写代码、理文档，往往要在好几个地方来回切换：本地跑模型要折腾命令行和服务端口，调云端 API 要自己找套壳客户端，想让网页版 Gemini 看看本地工程里的文件还得手动复制粘贴……

**Spectra（光谱工作台）** 把这三种能力收拢到一个干净、轻快的单文件桌面程序里：**一个工作台，三道光谱**——翡翠绿代表完全离线的本地推理，钴蓝色代表高速联网的云端模型，琥珀金代表把网页版 Gemini 安全接进你电脑工程目录的实时桥接。

无需安装运行环境，无需配置复杂服务，**双击 `Spectra.exe` 即可开工**。

### 立即下载（Windows 10 / 11 64 位便携版）

* **[点击直接下载最新版：`Spectra-win-x64.zip`](https://github.com/L1nYux/Spectra/releases/latest/download/Spectra-win-x64.zip)**
* [前往 Releases 页面查看全部版本与 SHA-256 校验值](https://github.com/L1nYux/Spectra/releases)

## v1.1.1 更新

本次更新提供 Windows x64 CPU 便携包，可从上方链接下载。完整解压后运行 `Spectra.exe`，无需安装 Ollama。

- **ComfyUI 任务面板**。本地、API 和 Gemini 提交的任务都可在「任务中心 → ComfyUI」查看。重启或切换设置后仍按任务原连接查询，支持查看失败详情、预览和审批后保存输出。排队取消共用回执，服务确认任务已开始运行时会继续轮询。
- **连接诊断**。从主窗口「诊断」检查本地引擎、API、Gemini 桥接与 ComfyUI。可取消、重试并复制脱敏结果。API 默认查询模型列表，流式生成探测需要主动开启。
- **本地推理与 Ollama**。内置 llama.cpp 直接运行 GGUF。已用 CPU 便携包验证 Ollama 进程和命令均不可用时仍可完成对话，也验证了普通模型不受 Ollama 缓存缺失或损坏影响。
- **联网回复恢复**。OpenAI 兼容和 Anthropic 接口分别处理等待响应头、首个有效事件和后续流空闲的超时。中断时可在「待重试」查看已收内容，并核对这轮工具可能产生的改动。
- **Gemini 审批与恢复**。命令及涉及工程文件的 ComfyUI 操作校验原工程目录。文件变更先保留备份和恢复记录。遇到恢复冲突，可查看只读差异并导出经校验的备份。
- **Codex 实验功能**。支持只读审查、一次同线程复查与单文件修改建议。生成建议和应用改动分别审批。启用需要经过验收的官方 Codex 版本、支持 MXC 的 Windows 和独立登录。 [Codex 接入与验收记录](docs/codex-integration-architecture.md)

---

## 核心功能亮点

### 1. 自动发现并直连本地大模型，无需命令行
* **开机即找模型，不用命令行**：Spectra 会扫描程序旁的 `models\`、系统「文档\Models」及你选择的扫描目录。已有 Ollama 磁盘缓存时，也会尝试从 `OLLAMA_MODELS` 与 `%USERPROFILE%\.ollama\models` 读取 manifest 和配套的 GGUF blob。缓存缺失或条目无法读取时，普通 GGUF 仍可选择。
* **构建、启动和本地推理均无需 Ollama**：Spectra 使用内置的 llama.cpp 引擎直接读取 GGUF，通过本机匿名管道传递推理请求与输出。缓存发现只读取文件，无需安装 Ollama、启动它的服务或调用它的 HTTP API。
* **断点复用与精细调控**：连续对话自动复用前文 KV 缓存，出字更快；需要微调时，展开高级参数就能直接控制输出上限、采样温度、线程数、GPU 卸载层数（支持 CPU / Vulkan / CUDA 构建）以及思考模式。

### 2. 联网多模型工作台，支持接入API
* **主流接口一套通吃**：同时支持 **OpenAI 兼容接口** 与 **Anthropic Messages** 原生协议。你可以保存多套服务商预设（DeepSeek、Claude、OpenAI、中转站等），在输入框下方随时一键切换；还能直接点击「拉取模型列表」和「测试连接」。
* **不只是文字——图片、视频、音频、PDF 直接丢进来**：支持拖入文件或直接 `Ctrl+V` 粘贴剪贴板截图，让模型读图、看视频、听音频或审阅 PDF。系统还会提前检查所选模型是否支持对应媒体类型，避免白跑一轮请求。
* **双模型并排对比（Battle Mode）**：对某一条回答拿不准？右键「对比模型」，挑两个不同的模型（甚至让本地小模型和云端旗舰同台 PK）用完全相同的输入并排作答，首字速度、总耗时、Token 消耗一目了然，满意哪份就采纳哪份。
* **在绑定的工程中使用文件工具**：搜索文件、查看 Git 差异、读取资料或编辑代码。Spectra 内置文件编辑提供差异预览与回滚检查点，外部命令单独审批。

### 3. 把网页版 Gemini 接进你的本地工作区（Beta）
* **使用网页版 Gemini 的能力，直接读写本地工程**：用不上antigravity，但想让 Gemini 或 Gemini Task 直接分析、修改你硬盘里的代码库？切换到琥珀色的「Gemini 网页」模式即可。
* **一键生成临时 HTTPS 隧道，免域名免服务器**：程序内置安全隧道与本地 MCP 服务，点一下「保存并启动」就能自动拉起公网加密通道和一次性授权 PIN 码（也支持绑定自己的域名或命名隧道）。在 Gemini 网页版的 Custom Apps 里填入地址并输入 PIN，就能立刻把你的本机文件夹变成 Gemini 的原生工作区。
* **工程文件工具**：只访问选中的工程，并拦截系统敏感目录、隐藏文件和私钥证书。桌面审批后，文件改动会保留回滚检查点。外部命令的权限和回滚范围见下文。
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
   * **想免费离线玩本地模型**：把 `.gguf` 模型文件放进程序旁的 `models\` 文件夹，打开「本地模式 → 模型设置」选择模型。列表也会显示从现有 Ollama 磁盘缓存发现的兼容 GGUF。
   * **想连 DeepSeek / Claude / OpenAI 等云端模型**：点右上角「联网模式 → 模型设置」，填好 API 地址、模型名称与 Key，点击「测试连接」通过即可使用。
   * **想让网页版 Gemini 读写本地项目**：点右上角「Gemini 网页」，添加一个工程文件夹，勾选「生成临时 HTTPS 地址」后点击「保存并启动」，按页面上的三步提示把 MCP URL 和 PIN 填入 Gemini 网页版即可。
4. **常用快捷键**：
   * `Ctrl + K`：打开全局命令面板（搜对话、切模型、改外观、开审计）
   * `Ctrl + N`：新建对话
   * `Ctrl + Shift + T`：快速切换同明暗下的光学配色预设
   * `Alt + ↑ / ↓`：在长对话中快速跳转到上一条 / 下一条消息

---

## 文件回滚与外部命令审批

Gemini 的「最近改动」在桥接停止时也可查看。获批的内置文件新建、覆盖、编辑、删除和移动，在操作前保存备份、审批 ID、工程身份及预期文件版本，操作成功后记录执行结果。桥接重启时，已记录成功且文件版本一致的操作可补发检查点。文件已变化但缺少成功记录时，桥接会标记恢复冲突并保留备份供检查。回滚会重新核对登记的工程及文件版本，旧版检查点沿用其已有的工程 ID 和文件哈希。回滚覆盖相关文件，写入时创建的父目录会保留。

出现「恢复冲突」时，可打开「查看差异」核对当前文件，或用「导出备份…」将变更前的文件另存到新路径。ComfyUI 请求超时或命令运行期间切换工程后，可先从原连接的队列、历史或桌面审计核对执行情况，再决定是否重试。

Gemini、本地和 API 模式的外部命令都要单次审批。启动的程序和子进程继承 Spectra 进程的 Windows 用户权限，包括 Spectra 启动时已有的提升权限。工程路径只指定初始工作目录。命令能访问该账户有权访问的其他文件、网络和系统资源。外部命令及其子进程的副作用没有文件检查点，无法通过 Spectra 回滚。

## 连接诊断

主窗口右上角的「诊断」和命令面板里的「连接诊断」打开同一个窗口。选择本地引擎、API、Gemini 或 ComfyUI，分别运行、取消或重试。失败或未验证的阶段会显示检查入口。「复制脱敏结果」只包含阶段、状态及必要的计数或 HTTP 状态码。

本地诊断读取 GGUF 元数据，并启动独立进程做协议握手。API 默认查询当前预设的模型列表；流式测试需要手动勾选，可能产生少量用量。Gemini 分别检查本机桥接、当前 HTTPS 转发和 OAuth/MCP 发现与挑战，网页授权与实际调用由 Gemini 网页端确认。ComfyUI 诊断读取已保存的连接，最多查询 8 条登记任务；任务中心可继续按各任务原地址查询。

## ComfyUI 使用

1. 启动本机 ComfyUI，确认其页面可访问。
2. 在 Spectra 的「扩展与工具 → ComfyUI 连接」中填写地址，默认 `http://127.0.0.1:8188`，测试连接并保存，勾选需要使用的模式。
3. 在支持工具调用的模型对话中启用工具，或在 Gemini 中选择 Spectra 连接器，要求查询模型、提交 API 格式工作流或获取生成结果。
4. 在桌面端核对并批准工作流提交、上传、下载等变更操作。工作流需要的节点和模型由你已有的 ComfyUI 提供。
5. 通过「任务中心 → ComfyUI」跟踪进度。打开「详情与输出」可预览支持的文件并保存到提交时绑定的工程。旧任务需要明确选择保存工程，再在审批框确认完整路径。

完整工具列表、工作流示例与中断语义见 [ComfyUI 配置与使用说明](docs/comfyui.md)。

## Codex 审查与单文件改动实验

「Gemini 网页工程」页提供 Codex 任务设置。任务中心支持显示审批、运行状态、停止和结果摘要。每轮工程副本沿用可见文件、密钥排除与根目录 `.gitignore` 规则，单个 UTF-8 文本文件上限 256 KiB，整轮上限 64 MiB。复查需要新的审批并生成新副本。

在支持 MXC 的 Windows 11 上，打开「Gemini 网页工程 → Codex 审查与改动」，选择经本构建验收的官方 `codex.exe`，勾选并保存。当前验收版本为 `0.173.0-alpha.4.1`，二进制 SHA-256 见架构文档。点击「复制登录命令」并在 PowerShell 运行，按浏览器提示登录 Spectra 专用配置。随后启动 Gemini 共享，选好工程，并在已连接的 Gemini 中请求 Codex 审查。需要明确批准后，Codex 才会审查过滤后的工程文本。结果可在任务中心查看，也可由 Gemini 按任务 ID 查询。仍在运行时可以停止，也可在完成后单独批准一次复查。

审核内容会提交给 Codex 使用的模型。MXC 将工具限制在审查副本和必要的系统读取范围，工具网络关闭。版本、私有登录或隔离检查失败时，任务返回 `local_unavailable`。合成验收和真实账号验收的覆盖见 [架构文档](docs/codex-integration-architecture.md)。

在 Gemini 聊天里敲定方案后，可以要求它将一项已有文本文件的修改派给 Codex。先在 Spectra 批准任务书，再到「任务中心 → 查看改动」核对差异并选择「应用改动」。Spectra 会重新核对工程和文件版本，应用成功后可在「最近改动」回滚。Gemini 按任务 ID 查询 `change_status`。首版支持在一个已有文件中替换一段连续文本，生成补丁和应用补丁各需一次审批。运行测试命令仍走独立的命令审批。

## 背后的技术底座

Spectra 追求“外在轻盈好看、内里扎实可靠”。它没有使用臃肿的浏览器套壳框架，而是基于以下核心技术打造：

* **原生桌面界面**：C# + Windows Presentation Foundation (WPF / .NET Framework 4.8)，单进程低内存占用，原生 ClearType 字体渲染与平滑硬件加速动效；视觉与光效理念效仿开源项目 [Obsidian Prism](https://github.com/RMvdesi/obsidian-prism)。
* **内置本地推理**：内嵌编译自 **llama.cpp (v1.1.0)** 的独立本地推理引擎，通过匿名管道二进制帧流式通信，支持 KV 前缀缓存复用与原生工具调用。
* **安全网页桥接**：内置精简 Python 运行时、`local-shell-mcp` OAuth 服务端与 **Cloudflare Tunnel** 临时加密通道，让网页端通过标准 MCP 协议安全触达受控的本地目录。
* **本机隐私与安全**：凭据采用 Windows DPAPI CurrentUser 加密存储。内置工程文件工具拦截符号链接、硬链接、隐藏文件与系统敏感目录，并记录文件变更审计和回滚检查点。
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

### Windows 发布包验收

构建便携 ZIP，再从新目录解包并验证本次生成的 EXE。桌面启动使用独立的空白工作区，Gemini 检查验证内嵌运行时的长路径解包和复用，本地推理使用固定版本和 SHA-256 的小 GGUF。模型权重缓存在 `.build/release-models`，也可以用 `-ModelPath` 指定经过同一哈希校验的本地副本。

```powershell
./package.ps1 -Backend cpu -OutputDirectory .build/release-cpu
./tests/verify-release.ps1 -PackagePath .build/release-cpu/Spectra-win-x64.zip `
  -OutputDirectory .build/check-cpu -ExpectedCommit (git rev-parse HEAD)
```

在没有运行 Ollama 的 Windows 会话中，从测试进程的 `PATH` 移除 Ollama 目录，然后在 CPU 发布包验收命令后追加 `-OllamaIsolation`。该选项将 Spectra 的缓存扫描限定到新建的测试目录，覆盖缓存缺失、合成 manifest/blob 可读及缓存条目损坏。Spectra 也支持在启动进程前将 `SPECTRA_OLLAMA_MODELS` 设为本机绝对路径，单独指定 Ollama 缓存的扫描根目录。指向空目录即可隔离现有缓存，普通 GGUF 扫描路径照常使用。

`SHA256SUMS.txt` 记录 ZIP 和解包后 EXE 的字节指纹，`build-manifest.json` 关联 Git HEAD、工作区状态和构建后端。工作区有改动时，产物来自当前工作区，清单中的提交是基线。`verification.json` 记录本机对解包 EXE 的 Authenticode 检查。哈希用于和已知的可信校验值比较，Authenticode 另行验证签名和证书信任链。需要已受信任的签名时加 `-RequireValidSignature`。正式签名需要发布方证书及签名工具，应在创建 ZIP 前签署暂存 EXE，再生成并验收新的 ZIP 和校验值。

Vulkan 与 CUDA 可以分别打包。Vulkan 构建需要 Vulkan SDK（含 `glslc`）及 SPIRV-Headers。CUDA 构建需要 CUDA Toolkit、`nvcc` 及相匹配的 Windows 主机编译器。实机冒烟还需要相应的驱动、设备和运行时依赖。GPU 冒烟从对应 ZIP 独立运行，要求推理成功，并记录实际设备、正数卸载层和 GPU 计算缓冲区。常规包检查使用零卸载层，CI 上传的候选包覆盖 CPU。

```powershell
./package.ps1 -Backend vulkan -OutputDirectory .build/release-vulkan
./package.ps1 -Backend cuda -OutputDirectory .build/release-cuda
./tests/verify-release.ps1 -PackagePath .build/release-vulkan/Spectra-win-x64.zip -GpuSmoke
./tests/verify-release.ps1 -PackagePath .build/release-cuda/Spectra-win-x64.zip -GpuSmoke
```

### 基础回归

在构建后的程序上运行回归。

```powershell
./tests/verify.ps1
./tests/verify.ps1 -Streaming
./tests/verify.ps1 -GeminiRuntime
./tests/verify.ps1 -GeminiFileRecovery
./tests/verify.ps1 -ComfyUI
./tests/verify-comfy-tasks.ps1 -AppPath ./Spectra.exe
$env:PYTHONPATH = (Resolve-Path .build/lsm-python).Path
python tests/check_gemini.py gemini/serve.py --projects --approvals
python tests/check_comfy.py
python tests/check_comfy_gemini.py
python tests/check_codex.py -v
python tests/check_codex_snapshot.py -v
python tests/check_codex_gemini.py
```

运行 CPU 发布包验收后，可用其下载的小型 GGUF 验证连接诊断界面。

```powershell
./tests/verify-comfy-tasks.ps1 -AppPath ./Spectra.exe `
  -DiagnosticModelPath .build/release-models/SmolLM2-135M-Instruct.Q4_K_M.gguf
```

本次已在 Windows 上复跑 CPU 桌面构建、核心回归、流式恢复、Gemini 文件恢复、ComfyUI 任务面板和连接诊断。Gemini OAuth/MCP 和 Codex 桥接通过了本地夹具。本轮的集成回归使用合成服务，GPU 验收单独运行。 [Windows CI 配置](.github/workflows/ci.yml)

真实 Windows MXC 与 App Server 测试需额外安装受支持的官方 Codex。它们仅使用合成文件，本机 App Server 测试的模型响应由夹具提供。

```powershell
python tests/check_codex_windows.py (Get-Command codex.exe).Source --scratch .build --review-copy
python tests/check_codex_app_server.py (Get-Command codex.exe).Source --scratch .build
```
