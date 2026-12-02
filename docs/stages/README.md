# P05–P11 阶段交接

P04 源码基线保存在 .build/stages/P04-baseline.zip。P05–P11 在同一工作区顺序集成。该工作区没有 Git 元数据。各阶段的交接说明与相关最终源码可在 .build/stages/Pxx-files.zip 中查阅，全部最终源码位于 .build/stages/P11-source.zip。不同阶段涉及的同一文件以最终集成内容为准。

| 阶段 | 交接 |
| --- | --- |
| P05 | [Gemini 工程工具与审批协议](P05.md) |
| P06 | [统一工具与 MCP](P06.md) |
| P07 | [Agent Loop](P07.md) |
| P08 | [审批、审计与回滚](P08.md) |
| P09 | [上下文、Skill 与 Hook](P09.md) |
| P10 | [轨迹与评测](P10.md) |
| P11 | [并发、Markdown、历史与 CI](P11.md) |

本地验收日志位于 .build/stages，评测报告位于 .build/eval。真实模型跑分、Gemini 网页端 Task、外部 MCP HTTP 服务和 GitHub Actions 运行需各自独立验证。
