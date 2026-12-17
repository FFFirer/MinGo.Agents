# Skills 的 Codex 执行计划

范围对应[实施计划](skills-implementation-plan.md)阶段 1–5。P0 实现、离线回归和交付审查已完成，真实模型抽查与外部试用待执行。A、B 见[下方交接记录](#ab-验收与交接)，后续结果见[批次 C](skills-c-verification.md)、[批次 D](skills-d-verification.md)、[批次 E](skills-e-verification.md)、[批次 F](skills-f-verification.md)及[批次 G](skills-g-verification.md)。

第三方目录与 Registry 的后续批次见[H–P 执行计划](skills-third-party.md#执行计划与模型选择)，由 Sol / medium 负责设计与问题排查，Terra / medium 负责实现与回归。H–P 单独估算，以下 A–G 的模型分配、强度调整与预算仅作历史记录。

## A–G 模型与预算

默认选择 gpt-6.2-sol，推理强度 medium，速度 Standard。把审批恢复、执行身份和跨层审查交给 gpt-6.3-astra，默认 medium，遇到难以复现的状态问题再用 high。按批次串行执行，切换时只交接相关差异、失败用例和未决问题。模型分工由任务发起时选择，本文不自动切换模型或限制消费。

按 [OpenAI 标准费率](https://help.openai.com/en/articles/12642688-chatgpt-rate-card-for-plus-pro-and-business)，每百万未缓存输入、缓存输入、输出分别计 Sol 50、2.5、250 Credits，Astra 200、10、1000 Credits。沿用前次假设的 30 万未缓存输入、200 万缓存输入、11 万输出。假设三类用量分配比例相同，且各方案总用量相同。

| 方案 | Astra 用量占比 | P0 算例（Credits） | 适用情况 |
| --- | ---: | ---: | --- |
| 全 Sol | 0% | 47.5 | 成本优先，已有熟悉恢复逻辑的维护者复核 |
| 推荐组合 | 20% | 76 | Sol 负责主体实现，Astra 专注关键路径 |
| 增加 Astra 介入 | 40% | 104.5 | 出现跨版本恢复或并发故障 |
| 全 Astra | 100% | 190 | 同用量对照 |

推荐组合中 Sol 约 38，Astra 约 38。预留 24 给上下文交接、失败重试和额外回归，合计 100 Credits 作为第一次预算检查线。用量翻倍时组合成本为 152。仅当实际消耗可见时才按读数记账，套餐百分比不直接折算成 Credits。真实模型验收产生的外部 API 费用另计。

## 执行批次

每批均包含对应测试。分配数字为目标，按实际用量调整。先记录原有失败，再改代码。每批结束保留修改文件、已跑命令、测试结果、用量及下一批需要处理的问题。避免重复粘贴源码和完整构建日志。

| 批次 | 模型 | 目标 Credits | 实施与通过条件 |
| --- | --- | ---: | --- |
| A 基线与契约 | Sol | 6 | 运行基线，确定 SkillSelection、内部快照和公开摘要，补内联会议纪要样本。旧调用可编译，无工作区不触发项目解析 |
| B 纯对话最小链路 | Sol | 8 | 在本地会话通过 API 选择内联技能，贯通 RunHost 与 Harness。捕获模型请求，验证只注入一份、下一轮清除、工具列表不变。暂不开放 UI |
| C 关键运行逻辑 | Astra | 26 | 复核 A/B 的权限及契约，完成真实运行时校验、预算、去重、快照恢复、CompositionHash 和公开视图过滤。用双存储验证暂停后换版、重启和策略变更 |
| D 来源与管理接口 | Sol | 9 | 接入应用库和项目目录，完成解析限制、启停、预览、移除与列表。HTTP 测试覆盖同名、跨项目、变更失效、禁用后提交和并发写入 |
| E 管理页与对话页 | Sol | 10 | 先完成设置页，再接选择器和运行记录。类型检查、构建、浏览器验证纯对话和项目路径，以及切换、失败、重连、窄屏和键盘操作 |
| F 回归准备 | Sol | 5 | [本地回归、跨版本、SDK 包还原、Server 发布和回退演练](skills-f-verification.md)已验证。真实模型抽查与外部试用待执行。 |
| G 交付审查 | Astra | 12 | [审查记录](skills-g-verification.md)覆盖来源与运行校验、审批副作用、公开视图及旧会话。三项阻断均已修复并通过回归。 |

批次 B、C 用内联来源先验证运行链路，D 接入目录后复测，G 核查完整路径。命令、浏览器场景及发布清单见[实施计划的阶段 5](skills-implementation-plan.md)。

## 预算校准与升级条件

1. A、B 的目标合计 14。首次校准时按模型分开记录用量，若 Sol 实耗 21，且后续 Sol 批次规模同比例增加，则剩余 Sol 目标从 24 调整到 36，Astra 暂按 38，合计预计 95，另留返工空间。C 后再用 Astra 实耗校准，避免用一个模型推算全部工作。
2. 环境安装、类型错误、样式和常规测试修复由 Sol 处理。同一可复现故障经两轮修复仍失败，提交最小复现、预期、实际和相关差异给 Astra。越权、重复副作用、审批错配或快照泄露直接交 Astra。修复后交回 Sol 跑回归。
3. 预测超出检查线时先定位重读、重复构建或真实缺陷，更新预算预测。保持隔离、兼容和恢复测试，暂停新增范围。若用量不可见，记录为未知并按通过的批次报告进度。
4. P1 独立排期。优先根据试用需求选择阶段 6 的包内资源或阶段 7 的纯正文自动选择。Sol 实现常规接口和页面，Astra 复核资源边界、自动加载授权与工具路由。用 P0 实测重估。P2 各项单独立项。

## 首批 Codex 指令

> 执行 docs/skills-codex-execution.md 的 A、B 批次，按 docs/skills-implementation-plan.md 的相应验收项编写测试。先记录基线，再用内联会议纪要技能打通无工作区、无工具的本地会话。保留旧客户端行为，暂不开放 Web 入口。提交交接摘要，包含变更文件、测试命令和结果、未解决风险及可见的实际消耗。不要推送或发布。

## A、B 验收与交接

修改前的 Release 解决方案构建和 CoreContracts 全套通过，日志保留在 `$env:TEMP/mingo-ab-base.log`。

- A 在 `src/Sdk/Harness.Abstractions` 增加选择、公开描述、可信快照及读取接口，通过 `HarnessOptions.Skills` 接入。`src/Sdk/Skills` 提供内联来源，正文更新保持 ID、改变摘要。解决方案、Server、CoreContracts 和 SDK 包说明已更新。内联来源无需工作区，契约测试中所有工作区工具、规则、可用性和身份回调调用即失败。
- B 通过 `src/Application/Server/SkillApi.cs`、`AgentApi.cs`、`AgentOptions.cs`、`Program.cs` 接入本地会话 API。以 `Agent:EnableMeetingNotesSkill=true` 启用会议纪要样例，默认关闭。GET 会话清单返回公开描述，POST turns 支持 `skill: { id, digest }`，沿用现有文本或附件约束。缺失技能或摘要冲突在受理前返回错误。选择经 `src/Sdk/Hosting/RunHost.cs` 传入 Harness，本轮各阶段收到一份用户参考正文，后续轮次继续沿用原来的历史与工具配置。Core 的上下文诊断保留用量信息并隐藏参考正文预览。
- 自动化入口是 `tests/CoreContracts/SkillContracts.cs` 和 `tests/ServerSmoke/skills_smoke.py`。离线 HTTP/SSE 使用 JSON、SQLite 两种存储，检查开关、零工具 Profile、只对当前轮生效、重复提交、旧请求及正文标记。正文标记出现在捕获到的模型请求中，公开会话、运行详情、模型调用账本、SSE 和 Server 日志中均未出现该标记。

| 检查命令 | 结果 |
| --- | --- |
| `dotnet build MinGo.Agents.slnx -c Release` | 通过，0 警告、0 错误 |
| `dotnet run --project tests/CoreContracts -c Release --no-build` | 全套通过，包含两阶段零工具 Profile、项目回调零调用、下一轮隔离与旧 SDK 重载 |
| `python tests/ServerSmoke/skills_smoke.py` | JSON、SQLite 均通过 |
| `python tests/ServerSmoke/smoke.py` | Server JSON、Server SQLite 和 Embedded 均通过 |
| `python tests/ServerSmoke/workspace_smoke.py --server $server` | JSON、SQLite 均通过 |
| `python tests/ServerSmoke/profiles_smoke.py --server $server` | Profile 离线 HTTP/SSE 通过 |
| `dotnet pack src/Sdk/Skills/MinGo.Agents.Skills.csproj -c Release --no-build -o $pack` | 在临时目录生成 SDK 包，确认包含 DLL、README、LICENSE 和 Harness.Abstractions 依赖 |
| `git diff --check` | 通过 |

表中的 `$server` 指向 `src/Application/Server/bin/Release/net10.0/MinGo.Agents.Server.dll`，`$pack` 指向本地临时目录。工作保留在当前工作区。

交接给 C 的重点是运行时权限及 Profile 复核、明确的技能预算与错误、审批和暂停恢复的快照及去重、执行身份与旧版兼容、公开视图及遥测全链路复核。当前 HTTP 快速预检依赖内联清单，运行时独立解析匹配选择的内联快照。去重沿用 RunHost 的进程内执行记录。应用库、项目源、管理预览、路径限制与 Web 入口留待后续批次。A、B 的实际 Credits 不可见，分批实耗均记为未知。
