# 底层扩展能力改造计划

当前进度：阶段一进行中，阶段二至八待开始。判断依据限于本项目源码与本次需求。

开始每阶段前说明职责迁移、兼容方式及验收点。按实际迁移引入项目，新路径验收后再移除旧路径。完成一项验收后勾选对应项，并在该阶段追加运行命令、观察结果、已交付能力与剩余限制。阶段完成以全部验收项通过且应用可运行为准。

## 一 · Core 执行契约

收敛模型与工具循环、上下文预算、取消及检查点，保留 CompleteAsync。外部策略决定审批，Core 表达挂起与恢复。明确模型结果、工具结果、循环状态和终止原因，区分模型消息、内部检查点和公开事件。

- [x] 将恢复决定限定到检查点已有的待处理调用。实现位于 src/Sdk/Core/AgentLoop.cs。
- [x] 整体 Release 编译。已运行 dotnet build MinGo.Agents.slnx -c Release --no-restore，0 警告、0 错误。
- [x] 离线模型与工具验证多轮调用、取消、上下文及工具预算终止原因。
- [x] 验证挂起前无副作用、恢复后仅执行一次、新调用重新经过策略。
- [ ] 比对 Web 与 Embedded 的结果与公开事件，检查内部上下文未泄露。

剩余限制：离线回归命令 dotnet run --project tests/CoreContracts -c Release 已通过，覆盖终止原因、旧审批隔离、持久化恢复和事件签名过滤。Web 与 Embedded 端到端比对仍待执行。Debug 输出曾被运行中的 Server 占用。

## 二 · Harness 契约与执行存储

提取 Harness.Abstractions，定义计划快照、Run 状态、审批决定、恢复输入与执行存储。明确长期 Session、单次 Run、模型调用和工具操作的标识与生命周期。将兼容旧格式的 JSON 实现和内存实现接入同一契约。

- [x] 两种存储运行同组契约测试，覆盖修订冲突和原子提交。
- [x] 重启后恢复审批，重复决定幂等。
- [x] 分别验证等待审批、执行中断和结果未知，未知操作不会自动重试。

Session ID 跨多轮保持稳定，Run ID 标识单轮执行并贯穿恢复。每次模型请求生成 ModelCall ID；工具执行通过 Run ID、SourceModelCallId 与模型返回的 ToolCall ID 关联，恢复沿用原标识。会话修订号用于整份快照提交，Run 修订号用于校验审批和继续请求。审批决定随恢复提交保存，已有记录用于识别重复提交。JSON 旧会话缺少会话修订号时按 0 读取。

- `dotnet run --project tests/CoreContracts -c Release` 通过。内存与 JSON 共用原子提交、并发冲突、取消、审批恢复和未知结果测试，另验证旧 JSON 升级。
- `dotnet build MinGo.Agents.slnx -c Release --no-restore` 通过，0 警告、0 错误。Release Server 使用临时目录启动，`GET /api/sessions` 返回 HTTP 200。
- JSON 用同目录临时文件替换并在进程内协调写入，支持单宿主进程。内存测试重建运行时并复用存储实例，JSON 测试重建运行时与存储实例。真实端到端及断电恢复未验证。

## 三 · 可组合 Harness

Builder 注册模型、工具、指令与策略，Module 封装可复用能力。将 HarnessDefinition 编译为不可变计划，会话保存计划快照或可恢复版本。四类预设迁入新入口，旧入口通过适配调用。

- [x] 验证 Run、Model、Tool 中间件顺序、异常传播、取消与资源释放。
- [x] 验证计划版本、必需工具、阶段输入、白名单以及配置变更后的历史恢复。
- [x] 通过注册新增业务预设与策略，回归 Research Brief 阶段输入和 Coding 审批。

- `dotnet run --project tests/CoreContracts -c Release` 通过。覆盖四个预设和自定义预设注册、快照集合隔离、必需工具缺失、Research Brief 阶段输入与白名单、Run/Model/Tool 中间件顺序、异常清理、取消及提前关闭事件流。Coding 待审批运行在预设升级后继续使用 JSON 内的原版本，并仅执行一次已批准工具。
- `dotnet build MinGo.Agents.slnx -c Release --no-restore` 通过，0 警告、0 错误。Release Server 使用临时目录启动，`GET /api/harnesses` 返回 HTTP 200。
- 保留旧构造入口与会话 JSON 结构。恢复绑定历史计划定义，模型路由、工具实现、审批策略和中间件由当前宿主注册提供。真实模型及浏览器端到端未执行。

## 四 · Providers 与 Tools

通过注册组合连接、认证、模型发现和协议。保留凭据解析与会话路由版本绑定。Tools 管理目录、编辑版本和命令约束，Harness 管理可见性、审批及拦截。MCP 复用工具注册入口。

- [x] 注册自定义供应商、协议和工具，验证扩展可独立于 Core。
- [x] 回归四类协议、凭据解析与路由绑定。
- [x] 验证工作区、命令、编辑和 MCP 权限边界，以及宿主传入与 SDK 创建资源的释放行为。

- Server 通过宿主注册组合供应商和协议。旧静态入口继续提供内置实现。供应商负责连接、认证和发现，协议负责请求编码与流解析。注册表按标识拒绝重复，正在恢复的会话继续校验已保存的路由版本。
- Harness Builder 接收按需读取的通用工具源，托管 MCP 接入该入口并沿用 General 可见性和审批。工作区工具继续按会话绑定，编辑沿用修订校验，Git 命令沿用允许列表。MCP 每次发现或执行释放 SDK 创建的客户端会话，HTTP 客户端由创建者释放。
- `dotnet run --project tests/CoreContracts -c Release --no-restore` 通过。模拟请求覆盖自定义供应商及模型发现、四类内置协议与自定义协议、凭据作用域、路由版本变化、工作区路径越界、命令约束、过期编辑、MCP 审批和移除后的恢复拒绝，以及 HTTP 客户端与 MCP 会话的释放。
- `dotnet build MinGo.Agents.slnx -c Release --no-restore` 通过，0 警告、0 错误。Release Server 从临时目录启动，预设目录和供应商类型接口返回 HTTP 200。真实供应商和 MCP 服务的端到端调用未执行。

## 五 · Hosting 与独立 Run

迁移应用会话目录、模型与预设目录、并发准入、后台执行、状态查询、取消及公开事件至 Hosting。Harness 管理执行语义，Server 装配 HTTP，Web 与 Embedded 共用执行路径。

- [x] 验证 Run 独立提交、查询、订阅、取消和恢复。
- [x] 断流后继续运行，刷新或切换会话不重复提交，重连先查状态再订阅同一 Run。
- [x] 验证事件游标、保留窗口、过期处理、终态查询与并发上限。

- `dotnet run --project tests/CoreContracts -c Release` 通过。离线模型验证断流后按游标重订阅、同标识去重、游标淘汰、终态查询、取消释放准入名额、会话互斥、供应商及全局并发上限，以及审批恢复沿用原 Harness Run ID。
- `dotnet build MinGo.Agents.slnx -c Release --no-restore` 通过，0 警告、0 错误。Web 的 `npm run build` 通过。Release Server 使用临时目录完成 HTTP 冒烟，覆盖预设目录、提交、SSE、终态查询和越界游标 HTTP 410。
- Web 保存已受理的执行标识，刷新后先查状态，再按当前保留窗口订阅。默认保留每次执行最近 2048 条事件，终态执行记录保留 10 分钟。后台执行和事件窗口保存在单宿主进程内，进程重启后的恢复依赖 Harness 持久化状态。会话并发由 Hosting 协调，供应商和全局限额继续在 Harness 获得模型路由后检查。浏览器与真实模型端到端未执行。

## 六 · SQLite 与应用查询

添加 SQLite 执行存储，Hosting 独立管理会话目录与查询数据。界定历史、工具结果、检查点和终态的事务边界，保留用量调用标识及计价语义。提供显式 JSON 迁移入口。

- [x] SQLite 通过既有存储契约测试，包括修订校验与原子更新。
- [x] 中断迁移后恢复并重跑，核对记录无遗漏、无重复。
- [x] 异常退出后核对历史、工具结果与终态，回归审批恢复及用量分析。
- [x] 记录并验证支持的实例部署范围。

Server 默认沿用 JSON。停掉写入 JSON 的宿主后，从仓库根目录执行：

```powershell
dotnet run --project src/Application/Server -c Release -- migrate-json "<JSON 会话目录>" "<SQLite 文件绝对路径>"
$env:Agent__SessionDatabase = "<SQLite 文件绝对路径>"
dotnet run --project src/Application/Server -c Release
```

- 每次执行提交在单个 SQLite 事务中校验修订号，并写入历史、工具结果、检查点及 Run 状态。Hosting 提供会话目录、Run 详情和用量聚合。全局用量仍扫描会话快照，按会话查询直接按 ID 读取。
- 迁移每个会话独立提交，快照和导入标记同事务落盘。源文件保留，迁移失败后可修复源文件并重跑。导入保留会话修订、调用标识、币种与计价版本。目标已有同 ID 且无导入标记时报告冲突，已导入后删除的会话不会被重跑恢复。
- `dotnet run --project tests/CoreContracts -c Release --no-restore` 通过。同组契约验证 SQLite 修订冲突、取消、审批恢复及未知工具结果。迁移遇损坏 JSON 中断后，重新打开数据库并修复重跑，核对无遗漏、无重复。强制结束持有未提交写事务的子进程后，重开数据库核对已提交历史、工具结果和终态。计价覆盖生效时间、缓存费率和已存金额汇总。
- `dotnet build MinGo.Agents.slnx -c Release --no-restore` 通过，0 告警、0 错误。单个 Release Server 使用临时本地 SQLite 文件启动，会话目录与用量接口均返回 HTTP 200。支持单宿主与本地磁盘，应用的准入、取消及事件流状态仍在进程内。多副本、网络文件系统、断电与真实模型端到端未纳入验收。


## 七 · 完整 Agent 调用

Invocation 统一提交、查询、取消和恢复，提供本地 Harness 与远端 HTTP 适配。持久关联调用标识与后端 Run 标识，声明各后端的拦截和幂等能力。

- [x] 本地、远端运行同组调用契约测试，覆盖取消和恢复。
- [x] 模拟服务端受理后响应超时，进入待确认并按稳定标识查询。
- [x] 重复请求与无幂等保证的后端均验证副作用执行次数。

- `IAgentInvocation` 提供提交、查询、取消和恢复。本地通过 RunHost 进入 Harness，使用会话快照保存 Invocation 与 Run 的关联。HTTP 路径为 `sessions/{sessionId}/invocations/{invocationId}`，提交与查询分别使用 POST 和 GET，恢复和取消分别 POST 到 `/resume` 和 `/cancel`。响应为 `InvocationStatus`，远端能力由接入方声明。
- 每个后端使用独立日志目录。客户端先落盘占用调用 ID，再发送请求。提交超时或查询暂时无记录时返回 `pending_confirmation`，同 ID 重复调用只查询。进程在落盘后、发出请求前退出时，调用也可能保留在待确认状态，需由调用方核实服务端状态。
- `dotnet run --project tests/CoreContracts -c Release --no-restore` 通过。共用契约覆盖本地重开、取消、恢复和重复调用。模拟 HTTP 在接受后丢弃响应，首次查询返回 404，后续查询按原 ID 取回 Run。两种远端幂等能力配置均只发出一次提交，三组契约的计数工具均执行一次。
- `dotnet build MinGo.Agents.slnx -c Release --no-restore` 通过，0 告警、0 错误。真实远端服务和模型端到端未执行。

## 八 · 跨 Agent 编排与应用接入

Orchestration 仅依赖 Invocation。先实现确定性依赖、输入输出映射、步骤快照及恢复，再加入委派、计划执行和主管路由。保留 Harness 单 Agent 阶段，最后按需接入应用界面。

- [x] 执行前拒绝环依赖，验证依赖顺序与输入输出映射。
- [x] 恢复时查询已提交调用、跳过完成步骤，核对副作用次数。
- [x] 验证委派、计划执行与主管路由。
- [ ] 核对模块配置、运行详情、恢复入口及工作流状态，回归聊天、预设、工作区、审批和用量页面。

- 设置页的「工作流」入口使用现有会话作为执行目标，支持输入 JSON 计划、按 ID 查看详情、推进及继续暂停步骤。审批仍在目标会话处理。配置项 `Agent:WorkflowDirectory` 默认指向 `data/workflows`，用于存放工作流快照和 Invocation 记录，按单 Server 进程部署。
- 步骤按确定性依赖顺序推进。主管输出去除首尾空白后与分支值精确比较，未选分支标记为跳过。推进会查询原 Invocation，已完成步骤直接复用已保存输出。无法确认是否提交的调用保留原标识，后续推进继续查询。

## 单阶段启动提示词

在本仓库的对话中发送下表任意一条，即执行对应章节。每次只实施指定阶段，先核对工作树、已有实现与所需前置契约，再说明职责迁移、兼容方式及验收点。依据仅限本项目源码和本计划，禁止读取、引用或复制 AgentResearch 源码。

测试采用离线契约和进程内集成验证。可使用临时 JSON、SQLite、假模型、可计数工具和模拟 HTTP 处理器。Web 与 Embedded 可通过进程内入口比较可观察结果。真实端到端测试排除在本轮验收之外，记录为未执行，不作为后续阶段的前置条件。交付时运行适用回归和 Release 构建，回填命令、结果与限制，并提交本阶段改动。遇到已完成的事项先复核，避免重复实施。

| 阶段 | 可直接发送的提示词 |
| --- | --- |
| 一 | 按 docs/extension-roadmap.md 单独执行阶段一，复核 Core 离线契约，补齐宿主行为与公开事件的进程内比对。 |
| 二 | 按 docs/extension-roadmap.md 单独执行阶段二，提取 Harness 契约，以同组测试验证内存与 JSON 的原子提交、审批恢复、修订冲突及未知结果。 |
| 三 | 按 docs/extension-roadmap.md 单独执行阶段三，通过 Builder、Module 和中间件组合不可变计划，验证旧预设及历史恢复。 |
| 四 | 按 docs/extension-roadmap.md 单独执行阶段四，整理供应商、协议、工具与 MCP 注册，回归认证、路由、权限和资源所有权。 |
| 五 | 按 docs/extension-roadmap.md 单独执行阶段五，提取 Hosting 并统一 Run 入口，验证断开重订阅、游标过期、取消和并发准入。 |
| 六 | 按 docs/extension-roadmap.md 单独执行阶段六，接入 SQLite 并分离应用查询，验证事务一致性、JSON 迁移重跑、恢复和计价。 |
| 七 | 按 docs/extension-roadmap.md 单独执行阶段七，统一本地与 HTTP Invocation，通过模拟传输验证提交超时后按稳定标识查询以及副作用次数。 |
| 八 | 按 docs/extension-roadmap.md 单独执行阶段八，通过 Invocation 实现工作流、恢复与路由，再接入应用，验证环依赖拒绝和已提交步骤恢复。 |
