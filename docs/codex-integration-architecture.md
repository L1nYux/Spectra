# Spectra × Codex 监工接入架构与编码提示词

## 1. 目标与版本范围

在 Spectra 的「Gemini 网页」模式中，Gemini 能把当前工程的审查或单文件改动任务交给本机 Codex。审查支持停止和在原 Codex 线程复查。改动支持在任务中心预览差异、独立审批应用和从「最近改动」回滚。Gemini 用任务 ID 查询结果。

上游 agy-whip-codex 提供 Codex App Server 协议交互及任务生命周期的参考。Spectra 现有的 Python 桥接和 WPF 桌面端足以承接这些能力。引入上游实质代码时，把 MIT 许可和版权声明一并保留。首版范围是派发、状态、取消和一次线程续接，默认关闭功能，允许一次只执行一轮。并行 worktree、协作黑板和原插件侧栏留作后续扩展。

## 2. 组件与调用关系

```mermaid
flowchart TD
    Gemini["Gemini 网页"] -->|"OAuth / HTTPS MCP"| Bridge["Spectra Gemini 桥接"]
    Bridge -->|"创建任务 / 查询"| Manager["本机 Codex 任务管理器"]
    Manager <-->|"JSONL stdio"| Codex["官方 Codex App Server"]
    Manager -->|"任务与轮次"| State["本机任务库"]
    Bridge -->|"待审批 / 状态快照"| WPF["Spectra 桌面端"]
    WPF -->|"许可 / 拒绝 / 本地取消"| Bridge
```

| 组件 | 现有代码与接入点 | 职责 |
|---|---|---|
| Gemini 桥接 | `gemini/serve.py` | 保持现有 `/mcp`、OAuth 和 HTTPS 隧道。校验主体、权限、活动工程及配置，把调用交给任务管理器。 |
| 任务管理器 | 建议 `gemini/codex_bridge.py`，逻辑复杂时再拆分 | 负责幂等、状态转换、审批结果消费、超时、取消和持久化。任务跨多次短 MCP 请求继续执行。 |
| Codex 协议客户端 | 建议与任务管理器同模块起步 | 仅由本机设置选择可信的官方可执行文件，通过参数数组启动子进程，连续读取 JSONL 消息，管理线程和轮次。 |
| 桌面审批与状态 | `src/GeminiRuntime.cs`、`src/ActivityPanel.cs`、`src/GeminiPanel.cs`、`src/TaskCenter.cs` | 显示待审批任务、状态、最终回复和本地取消。复用现有桌面审批窗口及状态文件边界。 |
| 打包及回归 | `gemini/pack_runtime.py`、`tests/check_comfy_gemini.py`、`tests/check_gemini.py` | 将新模块加入运行时清单，借用现有工具注册测试方法，补入 Codex 协议夹具和 Windows 实测。 |

任务库使用 Python 标准库 SQLite，只有 Python 服务持有；桌面端读原子替换的只读状态快照，审批写入现有审批决定文件。用可见的单独 `codex_turn` 审批类型接入 `UndecidedCommands` 和 `ReviewGeminiRequest`，由后台管理器认领。明确隔离旧 `command_poll` 的普通命令分支，避免该入口处理 Codex 请求。使用现有进程树管理，并实际验收桥接退出、功能关闭和任务超时后有无残留子进程。

## 3. 工具合同

| 工具 | 输入 | 输出与权限 |
|---|---|---|
| `codex_dispatch` | `request_id`、`title`、`prompt` | 立即返回 `job_id`、`round=1` 和 `pending_approval`。需要已验证 OAuth 主体及 `shell:write`。 |
| `codex_propose_edit` | `request_id`、`title`、`prompt`、`path`、`project_rev` | 为当前工程的一个已有可见文本文件提交方案。需要已验证 OAuth 主体及 `shell:write`。 |
| `codex_status` | `job_id`，可选 `after_seq` | 返回当前轮次、状态、少量事件、终态结果，以及分页游标。需要 `shell:read`、任务归属和仍然有效的工程范围。 |
| `codex_followup` | `job_id`、`request_id`、`expected_round`、`prompt` | 已完成的任务最多续接一次。返回新轮次的 `pending_approval`，审批后复用原线程。需要 `shell:write`。 |
| `codex_cancel` | `job_id`、`expected_round` | 所有权通过后，撤销尚未开始的任务或请求停掉运行中的轮次。需要 `shell:write`。重复取消返回当前状态。 |

`job_id` 由服务端生成且不可预测。OAuth 认证后的稳定主体绑定任务，若认证实现经验证提供可用的已验签客户端身份，可以一并绑定。Gemini 对话 ID 不参与授权。工作目录、可执行文件、账号配置、沙箱模式、是否允许网络以及原生线程 ID 都由本机决定。对陌生任务 ID 与越权查询使用同一种答复。

同一个主体、工程代次、动作和 `request_id` 使用数据库唯一约束。相同键和规范化输入返回原收据，不同输入返回冲突。查询按任务内单调递增 `seq` 分页，响应限制行数和大小。对 Gemini 返回经清理的结果摘要、相对路径和必要定位，原生命令轨迹与协议帧留在本机。桌面审批展示完整任务书、工程、能力范围及内容会发送给 Codex；再次续接重新展示完整输入。

## 4. 核心流程与边界

### 4.1 审批、执行和取消

```mermaid
stateDiagram-v2
    [*] --> 待审批
    待审批 --> 已排队: 桌面批准
    待审批 --> 已结束: 拒绝 / 取消 / 范围失效
    已排队 --> 启动中: 原子认领
    已排队 --> 已结束: 取消 / 范围失效
    启动中 --> 运行中: 收到轮次 ID
    启动中 --> 停止中: 收到停止请求
    启动中 --> 已结束: 启动失败 / 引擎失联
    运行中 --> 停止中: 取消 / 超时 / 范围失效
    运行中 --> 已结束: 回合终态 / 引擎失联
    停止中 --> 已结束: 回合终态或子进程退出
```

- 状态按轮次保存。`completed`、`failed`、`interrupted`、`canceled`、`denied`、`expired` 和 `lost` 属于终态。`canceled` 用于还未启动的本地撤销。运行中只在收到 Codex 真实终态或确认进程退出后结束。若取消与正常完成交叉，保留先被确认的终态。审批到期和运行超时使用独立字段，后者先走停止流程。
- 审批时锁定 OAuth 主体、工程 ID、当前代次、规范化根目录及目录身份、任务内容和沙箱配置指纹。批准和启动之间重新校验；工程设置、路径、隔离配置或功能开关变动时拒绝旧批准。`GeminiRuntime.SetProjects` 现按选中 ID 判断代次，需要覆盖同一 ID 的路径变更。桥接运行期间检测工程变更，阻止进一步输出到网页，并取消旧范围的活动轮次。桌面本地历史仍可查看。
- `initialize` → `initialized` → `thread/start` → `turn/start`。收到 `turn/start` 回复前也可能先到通知，按 `threadId/turnId` 缓冲并分发。轮次结束以 `turn/completed` 为依据。续接使用保存的 `threadId` 和 `thread/resume`，每轮重新施加能力边界。`turn/interrupt` 的响应仅确认收到停止请求。
- 应用重启时保留历史结果。尚未启动的旧批准失效；若此前已开始但无法确认终态，标记 `lost`，提示用户重新审批一个新任务。请求可能已经送达的轮次禁止后台自动重发。禁止把审批范围、项目或 Codex 账号变更后的任务直接续回原线程。
- 上游的通用 cwd、环境、沙箱档位及完全权限入口由 Spectra 本机策略取代。MCP 注解按读取与状态变更分别设置，实际授权在每次调用时执行。

### 4.2 Windows 只读边界与后续编辑

Codex App Server 的 `readOnly` 默认读权限可以是全盘。`cwd` 只确定工作目录。首版必须以可验证的 Windows 权限配置控制项目外读取、工作区写入和工具网络访问，拒绝授权升级和超出配置的请求。用明确的受支持版本、受控 Codex 配置和可执行文件探测作为开启条件。清空不必要的继承环境，隔离其他 MCP、hooks 和凭据配置，凭据由本机受支持的登录流程管理。项目范围与 Spectra 的敏感文件规则须经实测，必要时只给 Codex 一个通过现有边界读取、由 Spectra 生成的审查副本。若真机无法证明隔离，生产环境保持关闭并显示原因。

Gemini 通过 `project_list` 确认当前工程和代次，得到用户对方案的确认后调用 `codex_propose_edit`。第一次本机审批确认任务书、目标文件和发给模型的内容。Codex 使用同一套 MXC 只读副本，返回包含摘要和连续替换片段的 JSON。Spectra 只接受目标文件中的唯一匹配，用副本原始字节计算版本和应用后的哈希，并保存待审批差异。

第二次审批展示同一份差异。Spectra 重新验证当前工程、目录身份、文件版本和应用后的哈希，再通过现有 `file_edit` 及恢复日志执行。检查点完成后 `codex_status` 报告 `change_status=applied` 及检查点 ID。该状态记录应用结果，回滚通过「最近改动」操作。已经生成的提案可在相同工程代次的桥接重启后继续审查。曾开始应用的提案按恢复日志核对实际文件，保留冲突，避免重复应用。测试命令继续走 Spectra 原有审批。多文件事务、新建、删除和移动留待后续。

## 5. 设计验证与发布门槛

本轮验证覆盖现有注册处理器、ComfyUI 适配器及独立协议与存储夹具。完整 Gemini HTTP 回归本轮未跑完，真实 Codex 与 Gemini 网页联调仍待实施后验收。

| 检查项 | 本轮结果 | 编码后的验收 |
|---|---|---|
| Spectra MCP 注册、OAuth scope、审批和范围变化 | 已运行真实注册处理器测试及 5 项 ComfyUI 适配测试，均通过。 | 将同样的注册测试扩展到 Codex 的四个工具。验证旧命令轮询遇到 Codex 审批时无法执行它。 |
| Codex 协议时序 | 官方协议核对与内存 JSONL 夹具通过。覆盖回复前到事件、原线程续接、取消 ACK 与真实终态分离。 | 用真实子进程夹具补子进程崩溃、晚到事件、帧大小、超时与退出清理。 |
| 任务归属、并发认领和恢复 | SQLite 小型验证通过。错误主体、错误工程、过期代次无法认领；重复认领只生效一次；终态在重开连接后保留。现有 Gemini 运行时包已包含 SQLite 所需 DLL。 | 多客户端真实并发重复提交、两次批准、取消与成功同时到达、断线重启、工作区原地换目录。 |
| Codex 可执行文件、登录及 Windows 权限 | 待真实版本验证。当前会话中未发现可直接调用的 `codex` 命令，启动额外 Python 子进程的尝试也被当前执行权限拒绝，协议验证改走内存夹具。 | 使用合成小仓库核验项目内读、项目外拒绝读、写入拒绝、禁止外网与非必要回环访问、关闭后清理。记录 Windows 隔离后端及实测结果。 |
| Gemini 网页联调 | 待功能实现后验证。 | 通过 Gemini Developer Mode 发现工具、走 OAuth、发起经批准的审查、取回结果、续同一线程和取消；验证对话或连接中断后持任务 ID 可查询。 |

架构可以进入编码准备。发布必须等真实 Codex 权限测试和 Gemini 网页端闭环通过。

### 接入验收（2026-12-04）

Gemini MCP 已注册四个 Codex 工具。桌面端使用 `codex_turn` 审批，后台管理器消费批准，`command_poll` 继续处理原有命令、文件和 ComfyUI 请求。任务绑定已验签的 OAuth 签发方、主体和客户端，以及当前工程代次、根目录身份和本机配置。第二轮使用原线程并单独审批。任务中心可停止轮次，并从本机快照查看历史和受限摘要。

| 检查 | 测试与结果 |
|---|---|
| Codex 协议和存储 | `tests/check_codex.py -v` 的 13 项通过，覆盖通知早于回复、终态竞态、中断确认、实际 JSONL 夹具子进程崩溃、超长帧、超时和清理。另用两个独立 Python 进程验证了历史读取，以及崩溃恢复时失效旧批准、禁止重放。 |
| Gemini 接入 | `tests/check_codex_gemini.py` 通过，覆盖缺失配置、可信路径校验、主体与客户端隔离、scope、16 次并发幂等提交、两次审批、同线程续接、跨工程和原地替换、网页和桌面取消、配置关闭、桥接重启及摘要过滤。执行阶段使用 JSONL 夹具子进程。 |
| 桌面审批与任务中心 | `tests/verify.ps1 -GeminiRuntime` 通过。用合成快照验证了待审批、运行中、停止中、已完成和摘要显示，以及第二轮只读审批框能滚动查看完整任务书。也验证了路径换代、停用和桥接重启。 |
| 原功能 | `tests/check_gemini.py gemini/serve.py --projects --approvals`、`tests/check_comfy.py`、`tests/check_comfy_gemini.py` 通过。打包后的 WPF Gemini、ComfyUI 及长路径解包验证通过，桌面核心套件有 431 条通过记录。 |
| 真实 Windows 权限 | Authenticode 验证有效，`codex-cli 0.173.0-alpha.4.1` 的当前 CLI 已登录 ChatGPT。Windows 26300.9974 上，MXC 能启动。合成项目权限夹具退出码为 1，原因见下表。 |
| 真实 Gemini 网页 | 按权限门槛保持真实 Codex 执行禁用。已登录的 Chrome 未开始网页联调。 |

真实 Windows 权限夹具使用 `tests/check_codex_windows.py <codex.exe> --scratch .build`。以下结果重复得到两次。测试仅使用合成文件。

| 读取或操作 | 内置 `:read-only` | 收紧后的项目只读档 |
|---|---|---|
| 读取工程内普通文件 | 允许 | 允许 |
| 读取工程外合成文件 | 允许 | 拒绝 |
| 读取启动前已存在的 `.env` | 允许 | 拒绝 |
| 读取沙箱进程启动后创建的 `.env` | 允许 | 允许 |
| 写入工程、连接测试外网及回环端口 | 拒绝 | 拒绝 |
| 夹具结束后仍有子进程 | 无 | 无 |

部署包放在 `.build/Spectra.exe` 和 `.build/gemini-runtime.zip`。ZIP 完整性检查确认桥接、协议和任务模块与源码一致，并包含 SQLite。构建和回归日志位于 `.build/codex-integration-verification/`。

- `Spectra.exe` SHA-256 `5E718D8DE850ED9864BA15C6A927C0C16CC25C19170C1E2580419F4EF7EC62BE`
- `gemini-runtime.zip` SHA-256 `95513983F1171AAE4D5438CD378339B6628CDE0BA2A99320F256D17980DCB8A9`

### 一次性审查副本（2026-12-04）

每轮获批后，Spectra 在工程之外的本机私有数据目录中创建独立副本。副本沿用工程的可见名称、根目录 `.gitignore` 和 UTF-8 文本规则，跳过隐藏文件、密钥文件、链接和二进制文件。单文件上限沿用现有的 256 KiB，整轮上限为 64 MiB。原工程的目录身份及审批仍在启动前验证。Windows 文件句柄在复制期间限制源文件和目录被替换，文件内容从已验证的句柄读取。

线程开始、线程续接和轮次开始都使用本轮副本作为工作目录。续接重新审批并复制当前工程。复制失败或取消时清理未完成的副本，运行中的副本在确认 Codex 进程树退出后清理。

`tests/check_codex_windows.py <codex.exe> --scratch .build --review-copy` 用真实 Windows MXC 和合成工程通过独立沙箱验收。普通文件可读，原工程、工程外测试文件和运行后新增的 `.env.local` 不可读，写入、外网、回环访问及残留子进程检查通过。该结果覆盖独立的 `codex sandbox` 子进程。正式 App Server 执行仍需接入并验证能约束其所有工具进程的隔离后端，Gemini 网页真实执行继续禁用。

本轮的桌面验收构建和 Gemini 运行时包位于 `.build/codex-review/`。

### 真实 App Server 联调

Spectra 在具名配置模式下先检查 Windows 沙箱就绪状态和权限配置是否允许选用。创建与续接线程时确认返回的是预期配置，每轮把权限配置与当前审查副本重新绑定。权限配置被拒绝或返回不一致时，任务停在发送提示词之前。

在 Windows 26300.9974 上，`codex-cli 0.173.0-alpha.4.1` 的真实 App Server 通过合成工程与本机模拟模型测试。真实轮次只读到各轮自己的副本，外部文件未进入工具输出。进程重启后成功续接原线程，取消收到真实 `interrupted` 终态后清理进程和副本。`tests/check_codex_app_server.py <codex.exe> --scratch .build` 可重复此验证。

此夹具不使用真实 Codex 账号。正式入口仍需验证并接入包含进程树约束、私有账号配置和工具权限的 Windows 后端。

### Chrome Gemini 网页验收（2026-12-05）

已登录的 Chrome 通过独立的临时 QA 连接器完成 OAuth 动态注册、令牌交换和 `tools/list`。Gemini 任务模式实际调用了 `codex_dispatch`，审核通过后第一轮完成。在新 Gemini 对话中用原任务 ID 调用 `codex_status` 查回第一轮结果，再用 `codex_followup` 发起并单独审批第二轮。两轮都完成。Codex 本机仅生成一份线程记录，两轮使用不同审查副本，结束后副本已清理。

另一条合成任务保持待审批。Gemini 的 `codex_cancel` 将它置为 `canceled`，随后通过 `codex_status` 确认终态。运行中取消另由真实 App Server 本机测试覆盖。

网页端使用真实 Gemini 和真实 Codex App Server，Codex 推理端使用本机模拟模型。审批由本机测试审批驱动提交。首次公网进程退出，续用同一地址恢复后旧令牌返回 401。重新授权后使用原幂等请求编号完成验证。

验收结束后已确认临时 Gemini 关联解除、桥接与隧道进程退出、临时 OAuth 凭据清理。15 项协议测试及本机 Gemini 桥接回归通过。

### ego-browser 真实模型验收（2026-12-05）

在已登录 Gemini 的 ego-browser 中授权临时 QA 连接器。Gemini 实际调用 `codex_dispatch`，本机测试审批后，由真实 Codex App Server 使用独立登录的 ChatGPT 账号及 `gpt-6.2-sol` 执行合成工程任务。WebSocket 请求超时后，Codex 切换到 HTTP 并完成。Codex 读取审查副本中的 `inside.txt`，返回与原文一致的随机标记。Gemini 再实际调用 `codex_status`，在同一网页对话中展示了该标记。副本、临时关联、桥接进程、隧道和临时凭据均已清理。

### 正式入口与 Windows 隔离复验（2026-12-05）

正式调用链由 WPF 从 EXE 解包运行时，执行 `python.exe -I -B -u serve.py`，再经 OAuth、`/mcp` 和任务库处理请求。`serve.py` 的发布入口仍未配置已验证的隔离后端。本轮 EXE 的临时设置选择了下述已签名的真实 Codex 可执行文件。合成客户端走完 OAuth 注册和 PKCE，`codex_dispatch` 与 `codex_status` 均返回 `local_unavailable`，保留了阻塞原因。桌面快照没有待审批项，未创建审查副本。`-GeminiRuntime` 共通过 24 项检查，包含桥接停止及重启。

Windows 版本为 `26H2 26300.9974`，测试的 Codex 为 `codex-cli 0.173.0-alpha.4.1`。可执行文件为 `C:\Users\Lenovo\AppData\Local\OpenAI\Codex\bin\45e749ac65b97f3a\codex.exe`，Authenticode 验证有效，签名者为 OpenAI OpCo, LLC，SHA-256 为 `6C6B97A54DB72D435DAD217F7A428ADD2B40318F4CB077409AD1945BD7923541`。

| 检查 | 启动方式和结果 |
|---|---|
| 独立 Windows MXC | `codex.exe sandbox --include-managed-config --permission-profile spectra-probe -- <PowerShell>`。合成工程的副本文本可读，原工程文件、启动后在原工程新建的 `.env.local`、工程外文件和模拟的 Codex 私有目录文件均不可读。副本、原工程和私有目录拒绝写入，工具无法连接外网及回环正对照端点，无工具子进程残留。 |
| 真实 App Server | `codex.exe app-server --listen stdio://`，使用私有临时目录、具名 MXC 权限、本机模拟模型和测试专用的启动器。两个获批轮次继续同一线程，分别读取各自的副本。实际工具不能读取原工程、工程外或模拟私有目录，不能写入或建立上述连接。工具子进程退出。运行中的取消收到 `interrupted`，审查副本全部清理。测试监督进程在子进程运行前建立 Windows Job，夹具结束后 Job 活动成员为零。 |
| 真实账号和正式执行 | Spectra 的独立 Codex home 尚不存在，新建的隔离检查目录通过 `codex login status` 返回 `Not logged in`。仍需在发布入口验证启动约束、有效权限配置及独立登录，再用正式入口完成真实轮次。本轮未重复执行 Gemini 网页真实账号验收。 |

在 Codex 会话的外层受管沙箱中，MXC 创建进程安全环境返回 `0x800706D9`，本轮 EXE 的回环启动测试也超时。以上 Windows 和打包端到端结果来自同一台机器的正常用户环境。默认外网地址 `1.1.1.1:443` 在宿主也超时，最终外网测试以宿主确实可达的 `www.microsoft.com:443` 为正对照。App Server 夹具将 `TEMP` 和 `TMP` 指向其私有目录，解决精简启动环境下 SQLite 迁移无法创建临时文件的问题。

任务管理器现在先确认执行树退出并清理副本，再公布终态。首次清理失败时保持 `stopping` 并重试，成功后保存 Codex 已确认的原始结果。具名权限配置下创建或续接线程若被拒绝，返回 `local_unavailable`，此时尚未发送审查提示词。单文件变更建议仍以正式只读入口通过为前提。

复验目录为 `.build/codex-release-acceptance/`，包含本轮 CPU 版 `Spectra.exe`、`gemini-runtime.zip` 和测试日志。构建与源代码测试使用 `C:\Users\Lenovo\AppData\Local\Programs\Python\Python313\python.exe`（3.13.5）。16 项 Codex 协议与持久化检查、5 项副本检查、Gemini Codex MCP 接入和 Gemini HTTP 工程审批回归均通过。ZIP 完整性检查通过，内置桥接与 Codex 模块内容和源码一致。

- `Spectra.exe` SHA-256 `D402EB0162E68DD12BB650003A864E2032A8B6102AE5831BF09D7D1AB052511E`
- `gemini-runtime.zip` SHA-256 `FBCDFD6EAF88FE208A0121EEC5A0B6F09625DBECA8A743FF580D068EEF4BA8AF`

```powershell
$env:PYTHONPATH = (Resolve-Path .build/lsm-python).Path
$qa = '.build/codex-release-acceptance'
$codex = (Get-Command codex.exe).Source
python -B tests/check_codex_windows.py $codex --scratch $qa --review-copy --external-host www.microsoft.com
python -B tests/check_codex_app_server.py $codex --scratch $qa --windows-job --external-host www.microsoft.com
python -B tests/check_codex.py -v
python -B tests/check_codex_snapshot.py -v
python -B tests/check_codex_gemini.py
python -B tests/check_gemini.py gemini/serve.py --projects --approvals
python -B gemini/pack_runtime.py .build/lsm-python "$qa/gemini-runtime.zip"
./build.ps1 -OutputPath "$qa/Spectra.exe" -GeminiRuntimePath "$qa/gemini-runtime.zip"
$env:SPECTRA_VERIFY_CODEX_EXECUTABLE = $codex
./tests/verify.ps1 -GeminiRuntime -ScratchDirectory $qa -AppPath "$qa/Spectra.exe"
```

### 正式 MXC 启动器接入（2026-12-05）

发布入口现在创建 Windows MXC 启动器。当前版本接受上节记录的已签名二进制哈希。Spectra 为每轮生成独立审查副本，使用独立 Codex home 和受控配置，将 App Server 在恢复执行前加入 Windows Job。启动时固定配置和二进制，提交提示词前核对 MXC 就绪、实际配置和线程使用的具名权限配置。未确认退出时继续保留 `stopping` 和审查副本。私有 Codex 登录通过桌面「复制登录命令」入口配置。

验收夹具使用签名 Codex App Server、MXC 和本机模拟模型。合成客户端经 OAuth 注册、PKCE 和 MCP 发起审查，从桌面状态读取审批并提交决定。两次批准的轮次使用原线程和各自的审查副本。原工程、工程外文件、私有配置目录、写入和工具端网络均已验证受限。运行中的取消返回 `interrupted`，进程树和审查副本都完成回收。Windows 桌面回归另验证了打包入口在缺少私有登录时保持 `local_unavailable`。

只读链路复验使用官方 Codex 设备登录给独立 QA 配置授权。从发布包解包的生产 `serve.py` 启动后，回环合成 OAuth 客户端通过正式 MCP 接口派发任务，获批的真实 Codex 模型返回了审查副本中的随机标记。随后真实 Gemini 网页在任务模式经独立临时 HTTPS 连接授权并调用 `codex_dispatch`，由本机验收驱动批准合成工程审查。真实 Codex 返回了相同校验规则下的随机标记，Gemini 调用 `codex_status` 并在网页显示该标记。审查副本、临时连接、隧道和私有验收凭据已清理。证据位于 `.build/codex-mxc-20261205/` 的 `real-model-retry.log`、`real-gemini-retry-second.log`、`real-gemini-browser-proof.log` 和 `real-gemini-cleanup.log`。

单文件修改从 `.build/codex-edit-20261205/final-cpu/Spectra-win-x64.zip` 复验。真实 Windows MXC 与 Codex App Server 使用模拟模型验证了结构化输出、独立应用审批和检查点。回环 OAuth 客户端使用同一发布包的生产桥接和真实 Codex 模型完成合成文件修改。WPF 夹具验证任务中心预览与应用审批，恢复夹具验证失败后的恢复与回滚。真实 Gemini 网页经临时 HTTPS 与 OAuth 发现了 `codex_propose_edit`。临时隧道超时及限流后结束了网页验收，网页实际派单到应用完成仍待联验。相关日志为 `final-bundled-mxc.log`、`edit-real-local.log`、`final-wpf-gemini.log`、`final-rollback.log` 和 `codex-gemini.log`。

## 6. 可直接交给代码 AI 的提示词

按顺序执行。每阶段先给编码 AI 此文档和对应提示词；阶段 2 完成发布验证后，再进入阶段 3。

### 提示词 1 · 实现任务管理器与 Codex 协议客户端

```text
在 D:\MyPros\L1nyux Harness 中，为 Spectra 的 Gemini 网页模式实现 Codex 只读任务管理器和协议客户端。先读当前工作树中的 gemini/serve.py、gemini/pack_runtime.py、src/GeminiRuntime.cs、src/ProcessGuard.cs、tests/check_comfy_gemini.py 及《Spectra × Codex 监工接入架构与编码提示词》第 2 至 5 节。保留进行中的 ComfyUI 及其他工作树改动。

交付 Python 任务管理器、官方 App Server 的 JSONL stdio 客户端和对应的最小定向测试。用内置 Python 标准库与 SQLite，实现任务、轮次、事件序列、幂等键、审批后原子认领、启动态与停止态。固定可信可执行文件和进程参数，禁用 shell 转发。通过正规 initialize 握手，支持 thread/start、thread/resume、turn/start、turn/interrupt，正确处理通知早于响应、重复或晚到终态，以及 EOF、崩溃、超时和重启。每个 turn 重新校验并设置只读范围与工具网络边界。无法证明隔离时返回明确的本机不可用状态。

重点验证相同请求只启动一次、终态不会被晚到事件覆盖、续接使用同一 threadId、取消请求回复不等于任务结束、结果跨进程重启可查。通过可注入的假进程做 CPU 测试，真实 Windows 沙箱和权限证据单独验收。交付源代码、运行的测试命令、结果与仍未实测的前提。此阶段只实现本机执行层。
```

### 提示词 2 · 接入 Spectra 与 Gemini 网页

```text
在 D:\MyPros\L1nyux Harness 中把已实现的本机 Codex 只读执行层接入 Spectra 的现有 Gemini 网页模式。按《Spectra × Codex 监工接入架构与编码提示词》第 2 至 5 节执行。先阅读当前分支中的 gemini/serve.py、gemini/pack_runtime.py、src/GeminiRuntime.cs、src/GeminiPanel.cs、src/ActivityPanel.cs、src/TaskCenter.cs 和真实 Codex 协议模块。沿用现有 HTTPS MCP、OAuth、审批窗口和任务中心，保留本地、API、Gemini 原工具和 ComfyUI 调用行为。

注册 codex_dispatch、codex_status、codex_followup、codex_cancel，按合同校验 OAuth 主体、scope、工程、代次、根目录身份、配置及轮次。复用桌面审批表单，增加明确的 codex_turn 类型并让旧 command_poll 分支隔离它。审批后由后台管理器启动，Gemini 可用任务 ID 短轮询。将可信 Codex 可执行文件和启用开关放进本机设置；工程同 ID 改路径时必须换代次，设置变更和桥接退出要取消或停止对应任务。任务中心显示待审批、运行、停止、终态和经过约束的摘要。把模块包进现有 Gemini 运行时。

先跑配置、授权、跨工程隔离、两次批准、相同任务去重和重启边界测试，并跑现有 Gemini 与 ComfyUI 回归。只有真实 Windows 权限夹具通过后才启用真实 Gemini 网页联调，验证发现工具、一次只读审查、查状态、同线程复查和取消。交付代码、构建与验证证据。若运行时缺少可用官方 Codex、账号、本机受支持的隔离后端或 Gemini Custom Apps，记录具体阻塞并保持缺失能力禁用。
```

### 提示词 3 · 通过 Spectra 审批应用变更建议

```text
在只读审查和 Gemini 网页联调验收通过后，为 Spectra 增加 Codex 变更建议的受控应用。继续使用 D:\MyPros\L1nyux Harness，遵循《Spectra × Codex 监工接入架构与编码提示词》第 4.2 节。先读 gemini/serve.py 的 file_write、file_edit、queue_file、file_action 和相关检查点代码。

Codex 保持只读并返回严格校验的变更建议，包含相对路径、读取时的版本和变更内容。在 Spectra 显示 diff，由用户审批，重新校验文件版本和工程范围后沿现有文件审批入口应用，并登记可用检查点。第一批以单文件建议为验收单元。若实现多文件应用，明确失败恢复语义，测试并发改动和部分失败。模型建议中的路径或命令只是输入，文件访问和命令执行都经 Spectra 既有管控。验证拒绝、内容陈旧、重复提交、切换工程及回滚。交付代码和实际测试结果，说明任何尚无检查点覆盖的行为。
```

## 参考资料

- [agy-whip-codex 源码与许可](https://github.com/kingrichsound/agy-whip-codex)
- [OpenAI Codex App Server](https://learn.chatgpt.com/docs/app-server)
- [OpenAI Windows Sandbox](https://learn.chatgpt.com/docs/windows/windows-sandbox)
- [Google Gemini Apps Developer Mode](https://developers.google.com/connected-apps/mcp/dev-mode)
