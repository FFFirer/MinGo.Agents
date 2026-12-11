# AgentResearch 能力差距分阶段实现计划

日期：2026-12-10。状态：阶段 1～10 已实施并验收；具体保证与限制见各阶段记录。

## 范围与基线

将本次对照得到的 10 类能力差距拆为 10 个可单独启动、验收和交付的阶段。阶段顺序按执行可靠性、扩展能力、应用接入排列，不沿用差距清单的编号。目标是补齐实际能力与保证，不要求复制 AgentResearch 的类型、存储布局或协议。

当前 MinGo 已有 Agent Loop、Builder/Module/中间件、审批与预算续跑、工具检查点、SQLite、后台 Run/SSE、Invocation、工作流、多模态、模型/协议偏好、MCP、工具结果续读、上下文诊断和摘要压缩。实施前以源码复核这些基础，直接复用。

相关入口：

- 执行与扩展：`src/Sdk/Core/AgentLoop.cs`、`src/Sdk/Harness/HarnessBuilder.cs`、`HarnessPipeline.cs`、`RunExecution.cs`。
- 会话与恢复：`src/Sdk/Harness/AgentRuntime.cs`、`RunRecovery.cs`、`src/Sdk/Harness.Abstractions`。
- 存储与查询：`src/Sdk/Harness.Sqlite/SqliteSessionStore.cs`、`src/Sdk/Hosting/UsageQueries.cs`。
- 接入与编排：`src/Sdk/Invocation/Invocation.cs`、`src/Sdk/Orchestration/WorkflowRunner.cs`。
- 应用：`src/Application/Server/AgentApi.cs`、`Program.cs`、`src/Application/Web`。

现有计划的关系：本文承接 [底层扩展计划](extension-roadmap.md) 与 [Agent 开发计划](agent-development-plan.md) 的已有交付；上下文能力以 [上下文验收](context-management-plan.md) 为准。旧文档的概述状态可能落后于章节验收和代码，不据其概述重复开发。新阶段的状态与证据只在本文维护。

## 优先级与依赖

P0：先保护副作用、恢复和实际用量。P1：完善可复用扩展、日常配置和排障。P2：在可靠基础上接入跨 Agent 场景。优先级表示实施顺序，不表示当前功能不可用。

| 阶段 | 对应原差距 | 交付主题 | 优先级 | 硬依赖 | 状态 |
| --- | --- | --- | --- | --- | --- |
| 1 | 2 | 组合校验、中间件调用约束与生命周期 | P0 | 现有 Builder/计划/检查点 | 已验收 |
| 2 | 3 | 授权、结果投影、过滤与观察接口 | P0 | 1 | 已验收 |
| 3 | 4 | 未知工具结果的人工核对闭环 | P0 | 1、2 | 已验收 |
| 4 | 9 | 独立、可恢复的模型调用账本 | P0 | 现有调用 ID、存储与用量查询 | 已验收 |
| 5 | 1 | 配置驱动的 Harness Profile 与目录 | P1 | 1、2 | 已验收 |
| 6 | 7 | 已有会话更换与清除工作区 | P1 | 3 的恢复门控与配置版本约定 | 已验收 |
| 7 | 8 | 供应商补充、模型容量目录与 IChatClient | P1 | 现有 Providers/多模态/预算契约 | 已验收（7A/7B/7C） |
| 8 | 10 | OpenTelemetry 与 OTLP 导出 | P1 | 4 | 已验收 |
| 9 | 5 | 完整远端 Agent 的会话与恢复接入 | P2 | 3、4、5 | 已验收 |
| 10 | 6 | 计划执行、主管路由与任务结果语义 | P2 | 3、5；远端参与者另依赖 9 | 已验收 |

建议交付顺序为 1 → 2 → 3 → 4 → 5 → 6 → 7 → 8 → 9 → 10。依赖允许时，4、7 可独立推进，8 可在 4 后推进；这表示任务解耦，不要求并行代理。阶段 10 的本地部分可在 9 之前交付，远端验收须等 9 完成。5、6 不依赖 4，不为等待账本而阻塞。

## 每阶段执行与完成规则

1. 先复核工作树、当前实现和硬依赖，列出本阶段缺口、涉及契约、存储兼容方案和验收样本。已有能力只补保证与证据。若依赖缺失，报告具体缺口，不把多个阶段合并实施。
2. Core 保持唯一模型—工具循环；Harness 拥有单 Agent 策略与恢复；Hosting 管运行寿命和查询；Orchestration 管跨 Agent 协调；Server/Web 负责装配与交互。新增名称为设计方向，实施时优先扩展现有契约。
3. 保留已有 SDK 入口与历史查询。需要存储升级时提供版本、旧数据默认语义、可重跑迁移和失败恢复策略；升级不执行模型或重放工具。旧检查点缺少新安全元数据时明确限制恢复，不伪造授权或执行结果。
4. 围绕可观察行为增加测试，重点验证副作用次数、状态恢复、修订冲突和数据不丢失。使用离线脚本模型、计数工具、临时 JSON/SQLite、模拟 HTTP/MCP 和本地接收器。模拟协议通过不等于真实供应商或远端服务已验收。
5. 涉及持久会话语义时，对内存、JSON、SQLite 运行适用的同组契约；不能只在 SQLite 中实现而让默认 JSON 路径失效。涉及公开投影时检查协议私有状态、凭据和受保护原文不泄露。
6. 涉及 API 时验证实际 HTTP/SSE；涉及 Web 交互时验证浏览器操作、切换会话的迟到响应和失败后的输入保留。按钮遵循根 `AGENTS.md`，默认透明无边框，纯图标有可访问名称。
7. 结束时更新本阶段清单与验收记录，写明命令、结果、交付接口、兼容行为及剩余限制。必需验收未完成时保持“部分完成”，不能以构建通过替代行为验收。代码提交与发布按当前任务授权处理。

共同验证入口：

```powershell
dotnet run --project tests/CoreContracts -c Release
dotnet build MinGo.Agents.slnx -c Release
# 涉及 Web 时执行，包含类型检查：
npm --prefix src/Application/Web run build
git diff --check
```

测试为控制台程序，使用 `dotnet run`，不以 `dotnet test` 代替。HTTP 回归按变更运行 `tests/ContextHttpSmoke.ps1`、`tests/ServerSmoke/smoke.py`、`tests/ServerSmoke/multimodal_smoke.py` 的适用部分，先确认各脚本的启动参数和隔离目录。仅本计划文档交付时无需执行实现测试。

## 阶段 1 · 组合校验与中间件约束

目的：让扩展组件的顺序、身份和执行次数可验证，为后续授权与配置提供基础。

交付：

- 为组件增加稳定 ID、版本及可选顺序约束；没有排序声明时保留现有注册顺序。编译时拒绝重复 ID、缺失依赖和顺序环。
- Run/Model/Tool 中间件的 `next` 仅在所属调用生命周期内有效，最多调用一次。处理 Run 的异步枚举延迟执行、提前关闭和取消，不能只保护普通 Task 路径。
- 明确宿主借用实例与 SDK 工厂创建实例的释放责任，冻结每次执行的实际组合。保存可恢复的组合身份；与现有计划版本、模型路由版本共同校验。

验收：

- [x] 混合注册与显式排序得到确定顺序；重复、缺失、环依赖在模型/工具执行前失败，副作用计数为 0。
- [x] 二次调用、并发调用、调用结束后继续使用 `next` 均被拒绝；合法短路仍可返回合法结果。
- [x] 异常、取消、提前结束事件枚举和脱离等待的 `next` 不遗留后台执行；SDK 拥有资源只释放一次，借用资源不被释放。
- [x] 组合变化后的旧审批/恢复被明确拒绝或绑定原冻结组合；旧数据兼容策略有回归，现有四类预设不变。

### 阶段 1 验收记录（2026-12-10）

前置复核：既有 Builder 立即配置 Module，Pipeline 按注册顺序包装 Run/Model/Tool；计划已有不可变阶段快照，模型路由已有版本绑定，三种会话存储已有 CAS。缺口为组件身份/排序、next 重入及生命周期保护、按次工厂所有权和恢复组合校验。本阶段只修改 SDK、测试及本文，无新增运行时依赖、API 路由或 Web 交互。

实际交付：

- `HarnessComponent(Id, Version, Before, After)` 为模块和中间件声明身份；ID 在 Builder 内唯一。中间件在各自阶段稳定拓扑排序，引用缺失、跨阶段引用及环在 Build 失败。模块仍立即 Configure，不支持声明中间件排序。旧中间件入口保留自动身份和注册顺序。
- `MiddlewareInvocation` 保护三个层级的 next：单次调用、调用结束失效、Run 返回流单次枚举和 MoveNext 互斥。父取消令牌始终连接到 next；提前返回或异常会取消并等待未结束工作，之后才释放工厂资源。正常关闭 next 的枚举器不取消外层中间件。
- `UseRunFactory/UseModelFactory/UseToolFactory` 每次执行创建 `HarnessMiddlewareInstance<T>`；其中显式传入的 Resource 由该次作用域逆序释放，同一对象去重，优先 IAsyncDisposable。部分工厂失败仍释放已创建资源，释放异常不阻断其他资源清理。现有直接注册的委托、Module、模型、工具和宿主资源继续由宿主所有。手动/自动摘要也使用模型中间件作用域；仅查询上下文不创建执行资源。
- `AgentRun.CompositionHash` 保存计划快照、组件顺序/版本、工具定义/Revision、供应商注册 Revision 和宿主 CompositionVersion 等身份。恢复在模型或工具执行前校验，并继续沿用既有模型路由检查。Builder 后续变更不改变已构建运行时的组件与排序；每次运行解析的工具集合保持本次执行使用。

SDK 示例（现有无描述符重载继续有效）：

```csharp
builder.UseModel(new HarnessComponent("audit", "1", Before: ["metrics"]),
    async (request, onDelta, next, ct) => await next(request, onDelta, ct));
builder.UseModel(new HarnessComponent("metrics", "1"),
    async (request, onDelta, next, ct) => await next(request, onDelta, ct));
// 工厂示意：new HarnessMiddlewareInstance<ModelMiddleware>(handler, disposableResource)
// 仅第二个参数显式转交的资源由 SDK 释放；工厂应为每个执行创建独立的可变状态。
```

兼容行为：新增快照字段可被内存/JSON/SQLite 读取，无需数据库 schema 迁移。已有会话与完成历史继续可查，新运行写入指纹。缺少指纹的旧审批/暂停检查点明确拒绝恢复，不自动补写指纹或重新执行工具；需使用部署前的原版本处理待恢复任务，或另开会话。新检查点在组件变化时拒绝恢复，恢复原版本后可继续原 Run；目录中新预设的版本不替换会话已保存的计划。重复完成决定仍沿用既有幂等行为。

验收证据：

- `tests/CoreContracts/CompositionContracts.cs` 覆盖三层排序、无效组合零工厂执行、输入集合隔离、Builder 冻结、next 重复/并发/越期与未使用 next 的越期调用、Run 重复/延迟枚举及并发 MoveNext、合法短路、未 await 工作的取消与等待、父取消、资源所有权与清理失败。
- 内存/JSON/SQLite 同组恢复测试覆盖组合版本变化拒绝、工具/供应商版本变化拒绝、旧指纹缺失时历史可查且恢复拒绝、原组合重建与新目录预设下保留旧计划、重复批准的副作用仅一次。既有四种预设、Research Brief 阶段、Coding/MCP 审批及上下文/压缩/多模态/Hosting/Invocation/Workflow 契约通过。
- Release 整库构建 0 警告、0 错误；完整 CoreContracts 退出 0。默认输出被已有测试进程占用，因此使用隔离输出；隔离 artifacts 模式触发联网还原被环境拒绝，改用现有 assets 的 `--no-restore` 构建通过。
- 实际 HTTP/SSE 与 Embedded 离线冒烟通过：JSON/SQLite 各自验证工具循环、重复提交、游标 410 与重启历史；上下文 HTTP 冒烟验证预算/策略、模型协议偏好、工作区门控、结果续读、会话隔离及重启。Windows 测试进程关闭 EventLog 输出，避免测试账号写系统日志权限影响服务启动。
- 观察项：一轮完整回归的既有 Invocation HTTP 场景曾返回 `error`，当时未记录底层异常类型，尚未定位原因。补充受控夹具的后台错误诊断与 `--invocation-only` 入口后，完整回归通过；独立连续 10 轮（每轮本地及两种 HTTP 模式，共 30 组）通过，未再复现。保留该观察项，不宣称已修复根因。阶段 1 的组合/生命周期测试及三存储恢复验收均通过。

本次可复用命令（在仓库根目录执行，OutputPath 使用本机仓库绝对路径）：

```powershell
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath=C:/Users/wangm19/source/repos/MinGo.Agents/.artifacts-agent/stage1-verified/
dotnet .artifacts-agent/stage1-verified/CoreContracts.dll
# 单独复核上述 Invocation 观察项：
dotnet .artifacts-agent/stage1-verified/CoreContracts.dll --invocation-only
$env:Logging__EventLog__LogLevel__Default = 'None'
./tests/ContextHttpSmoke.ps1 -ServerDll .artifacts-agent/stage1-verified/MinGo.Agents.Server.dll -Port 5299
# ServerSmoke 的 SERVER 与 EMBEDDED 指向上述隔离目录后运行 main()，不修改脚本默认路径：
@'
import importlib.util
from pathlib import Path
spec = importlib.util.spec_from_file_location('stage1_smoke', 'tests/ServerSmoke/smoke.py')
smoke = importlib.util.module_from_spec(spec)
spec.loader.exec_module(smoke)
output = Path('.artifacts-agent/stage1-verified').resolve()
smoke.SERVER = output / 'MinGo.Agents.Server.dll'
smoke.EMBEDDED = output
smoke.main()
'@ | python -
git diff --check
```

限制：组件版本是宿主声明的执行契约，不自动推断闭包配置。修改显式中间件或 Module 的实现/捕获配置须更新 Version；工具、供应商更换实现须更新 Revision；宿主审批/工具来源等回调配置变化须更新 `HarnessOptions.CompositionVersion`。旧委托入口的方法身份只是保守兼容检查，不能替代上述版本声明。受信进程内组件须响应取消；不响应取消的代码会持续占用调用，SDK 不会强制终止线程或在工作仍运行时释放资源。未调用真实模型/MCP，未做浏览器验收；本阶段未改变 Web/API 交互，HTTP 测试使用本地离线服务。阶段结论：已验收。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 单独实施阶段 1。先复核现有 Builder、Pipeline、计划快照和资源所有权，再补齐组件身份与排序、next 单次及生命周期约束和恢复组合校验。遵循本文共同规则，逐项完成本阶段验收，回填证据，不实施后续阶段。
```

## 阶段 2 · 授权与结果处理扩展

目的：为宿主提供明确的策略接口，并保证策略处于实际执行路径。

交付：

- 增加可组合授权决策（允许、拒绝、审批）、工具结果投影、流式文本过滤与只读观察接口；现有 `RequireApproval` 通过适配继续工作。
- 固定顺序：参数变换 → 最终参数校验 → 授权 → 冻结执行意图并保存 → 执行 → 保存原始结果 → 投影 → 公开事件/模型可见结果。审批绑定操作 ID、最终参数摘要与修订号。
- 原始、可续读和公开结果区分存储及访问范围；投影后的分页读取不能绕过策略。流式过滤覆盖分块边界。
- 明确观察器异常、过滤器异常及取消的处理语义；观察器不取得状态提交权，敏感内容过滤失败时停止发布相应内容。

验收：

- [x] 中间件修改参数后，授权器看到实际执行参数；授权后参数不能再变，拒绝及等待审批时工具执行次数为 0。
- [x] 多策略组合遵循确定规则，拒绝优先；批准只覆盖匹配的调用，新调用重新授权。
- [x] 原始结果可在受信通道恢复，模型、公开事件、详情和续读只见允许内容；过滤测试包含敏感片段跨 delta 边界。
- [x] 策略异常、取消、恢复与投影失败均保持可解释状态，不重执行已完成工具；现有审批和结果续读兼容。

### 阶段 2 验收记录（2026-12-10）

前置复核：阶段 1 的组件排序/冻结、next 单次调用与生命周期、工厂资源释放和三存储恢复身份校验已存在；完整 CompositionContracts 随本阶段回归通过。原缺口是审批在工具中间件改参之前、结果无独立受信原文与投影边界、文本增量及观察器未有专用策略入口。

实际交付：

- 新增 `IToolAuthorizer`、`IToolResultProjector`、`ITextFilter/ITextFilterSession`、`IHarnessObserver` 及 Builder 注册入口；复用组件 ID/Version，按类别内注册顺序组合，类别也进入恢复指纹。已有 RequireApproval 在最终参数终点适配，Deny 优先。
- Core 增加通用的准备/执行分离端口，唯一 Agent Loop 保持不变。Harness 在参数中间件之后克隆并校验最终参数、授权，Core 保存冻结意图后才执行。审批保存 OperationId/ArgumentsHash 与 revision；新增可选 SDK/HTTP 绑定字段，保留旧请求格式。恢复跳过已完成变换，只执行原批准调用；新调用重新授权。
- 受信快照分别保存 OriginalResult、ProjectionInput 和公开 Result；原始结果先于投影持久化。模型、事件、观察器和分页只消费可见 Result。新增 Session/Run 公共投影，统一会话与单轮 HTTP 出口，修复单轮详情未剥离原始工具字段的路径。
- 内置跨增量字面量过滤，每次模型调用使用独立过滤会话，覆盖最终文本和摘要调用，保留最终预算检查的异常语义。观察器收到脱离内部集合的公开事件；异常只发安全诊断，不取得提交权。失败保存 FailureCode，投影失败/取消后的同 Run 恢复只重做投影。

验收证据：

- `tests/CoreContracts/PolicyContracts.cs` 验证最终参数已授权且在工具副作用前落盘、参数文档释放后仍使用冻结副本、Schema/重复属性拒绝、三授权器的拒绝优先、授权器异常不执行工具、新调用重新审批及重复决定幂等。
- 内存/JSON/SQLite 同组验证：重建运行时后审批不重复改参，错误操作/摘要/修订及被修改的冻结参数不能执行，组件角色变化不能复用审批；投影失败或取消时原文可恢复、Result 不泄露、恢复无第二次工具执行。中间件后处理失败保留原文并安全拒绝自动重试。
- 模型结果续读、公开事件、观察器与公共详情均只含投影结果；工具调用 ID 跨轮重复不覆盖旧参数；跨 delta 敏感词替换、并发会话隔离、过滤失败/取消释放、最终预算仍在上游调用前拦截通过。阶段 1 及既有上下文/压缩/多模态/Hosting/Invocation/Workflow 回归全部通过。
- 生产 HTTP `policy_smoke.py` 验证 SSE 无原始字段；向受信快照放入可识别原文后，会话/单轮/分页均不泄露，跨会话读取 404；错误操作标识或摘要只返回执行错误且不调用模型，匹配决定继续原 Run。测试使用本地模型和隔离目录。
- Release 整库构建 0 警告、0 错误；完整 CoreContracts 退出 0；既有 JSON/SQLite HTTP/SSE 重启、Embedded、ContextHttpSmoke 均通过。输出沿用隔离目录以避开已有进程占用。无新增运行时依赖，无 Web 代码或页面流程变更。

复现命令（仓库根目录）：

```powershell
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath=C:/Users/wangm19/source/repos/MinGo.Agents/.artifacts-agent/stage2-verify/
dotnet .artifacts-agent/stage2-verify/CoreContracts.dll
python tests/ServerSmoke/policy_smoke.py --server .artifacts-agent/stage2-verify/MinGo.Agents.Server.dll
$env:Logging__EventLog__LogLevel__Default = 'None'
./tests/ContextHttpSmoke.ps1 -ServerDll .artifacts-agent/stage2-verify/MinGo.Agents.Server.dll -Port 5309
# HTTP/SSE/Embedded：使用阶段 1 记录中的导入运行方式，将 output 改为 stage2-verify。
git diff --check
```

兼容与限制：新增快照字段无需表结构迁移，历史继续可查；工具执行契约与策略分类纳入新指纹，旧待恢复运行不会自动升级为新授权意图。仅原始结果已保存、但中间件后处理未可靠完成时，返回 `result_postprocessing_incomplete` 并保留证据，拒绝重执行工具；人工核对仍归阶段 3。Schema 采用有界受支持子集，未支持的断言拒绝，工具自身继续校验业务边界。策略实例及版本由可信宿主管理，文本过滤不等于自动秘密识别，也不追溯改写旧历史。真实模型/外部策略服务和浏览器未验收；本阶段未修改 Web 交互。

接口、所有权、状态及示例见 [执行策略说明](harness-execution-policies.md)。阶段结论：已验收。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 单独实施阶段 2。确认阶段 1 已验收，复用现有工具审批与结果续读，增加授权、结果投影、文本过滤和观察接口。用最终参数授权和原始/公开结果隔离验证固定管线顺序，覆盖失败与恢复，按本文规则回填验收。
```

## 阶段 3 · 未知结果人工核对

目的：将“标记 unknown 并跳过”补成有依据、可持久化、可继续的核对流程。

交付：

- 未知副作用进入待核对状态，阻止自动重放及普通新输入。恢复信息包含操作标识、参数摘要、当前修订、核对要求和允许操作。
- 接受“已生效/未生效”及非空核对依据，原子保存原始 unknown、核对结论和恢复位置。依据是人工声明，不作为系统已验证外部真实性的保证。
- 已生效时接受经核对的结果并继续；未生效时保留历史且不自动重试，若需再次执行则创建新操作并重新授权。
- SDK、HTTP、Web 提供核对及原 Run 继续入口；为后续配置变更统一活动、审批、暂停、待核对的门控和修订约定。

验收：

- [x] 模拟工具已生效但响应丢失，重启后核对并继续原 Run，实际写入次数始终为 1。
- [x] 错误操作 ID、参数摘要、旧修订、空依据被拒绝且不变更状态；相同决定幂等，冲突决定拒绝。
- [x] 核对保存前后分别中断进程，恢复后结论与游标一致，已完成工具不重放；三种存储满足适用契约。
- [x] HTTP/SSE/Web 贯通；待核对期间普通发送与配置修改被拒绝，重复点击和会话切换不提交到错误对象。

### 阶段 3 验收记录（2026-12-10）

前置复核：阶段 1 的组合冻结/身份校验、next 单次与生命周期约束和阶段 2 的最终参数授权、冻结意图、原始/公开结果隔离及投影恢复均已存在，完整 CompositionContracts、PolicyContracts 随本阶段回归通过。原缺口是 unknown 恢复会跳过工具而缺少人工依据、原子决定与统一门控；Hosting/查询在重启后的状态及 Web 也没有核对闭环。继续沿用唯一 Core 循环、会话 CAS、已有继续/SSE 入口，不引入第二套执行引擎。

实际交付：

- SDK 新增 `ReconciliationDecision`、`ToolReconciliation`、`RunRecoveryInfo`，以及 AgentRuntime/RunHost 的 `GetRecoveryAsync`、`ReconcileAsync`。恢复信息提供操作/摘要/修订/允许动作；未知操作进入 `needs_reconciliation`，显式 `ToolOutcomeUnknownException` 可报告结果不确定，中间件捕获此异常返回兜底文本也不能解除核对。新输入、直接继续及模型/上下文配置和压缩共享阻塞约定。
- 核对保存不调用模型、工具或中间件，一次 CAS 同时写入原 unknown、人工依据、结论、工具状态和继续游标。已生效结果进入既有 projecting 路径，继续只投影；未生效以 `not_applied` 跳过旧操作，新操作重新授权。多项未知必须全部核对，保持原 Run ID，保存与继续明确分开。
- 决定 ID/完整内容提供幂等；错误操作、摘要、修订和冲突决定拒绝且不改状态。公开会话/运行/审计移除人工结果原文和工具私有字段，保留可读依据。内存、JSON、SQLite 无需 schema 迁移；历史终态不重新打开，缺失冻结意图/组合身份/游标的旧记录只读，不伪造恢复保证。
- HTTP 增加 `GET .../recovery`、`POST .../reconcile`，继续复用 `POST .../continue` 与 execution SSE。生产 SessionQueries 使用运行时规范化重启状态。Web 提供核对表单、审计、独立继续、输入保留、稳定重试 ID、409 后重新确认及跨会话迟到响应保护；复用全局透明无边框按钮。
- 回归发现 Windows 临时读取锁可导致 JSON 原子替换失败；会话及工作流存储现仅对同一已准备快照的替换做有界、可取消重试，不重试模型/工具。文件锁释放后提交与取消保留原修订均有行为测试。

验收证据：

- `tests/CoreContracts/ReconciliationContracts.cs`：内存/JSON/SQLite 同组覆盖未知门控、无效请求零变更、幂等/冲突、公开隔离、同 Run 投影继续、多未知操作、旧只读记录、未生效后新操作重新授权，以及保存前后异常重试。外部副作用以独立文件计数。
- JSON/SQLite 真实子进程分别在工具已写入但响应尚未返回、核对提交之前、核对提交之后被强制终止。重建运行时后决定与游标一致，重复核对只保留一条审计，继续原 Run 完成，外部写入始终为 1。
- `tests/ServerSmoke/reconciliation_smoke.py`：生产 HTTP/SSE 已生效与未生效两条路径通过，覆盖 400/404/409、跨会话隔离、发送/配置/继续门控、保存后服务重启、重复决定与原 Run 继续无 `tool_start`。HTTP 使用真实运行元数据构造 unknown；实际工具故障与进程退出由上述 SDK 子进程证明，不混淆两类证据。
- 实际浏览器：已生效保存及键盘继续完成；双击只发一次 POST；503 和提交成功但响应丢失均保留输入，重试复用同一 ID 且只一条审计；409 保留输入并刷新，显式重提生成新 ID；保存响应延迟期间切换会话没有串入新会话，回到原会话可查持久依据。390px 窄屏无横向溢出，普通按钮透明、边框 0。
- Release 整库构建 0 警告、0 错误，完整 CoreContracts 退出 0；阶段 2 policy HTTP、既有 JSON/SQLite HTTP/SSE/重启、Embedded、ContextHttpSmoke 均通过。Web 类型检查和生产构建通过（npm 提示现有 always-auth/email 用户配置将弃用）。所有模型均为本地离线夹具。

复现命令（仓库根目录；隔离输出避开既有进程占用）：

```powershell
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath=C:/Users/wangm19/source/repos/MinGo.Agents/.artifacts-agent/stage3-final/
dotnet .artifacts-agent/stage3-final/CoreContracts.dll
python tests/ServerSmoke/reconciliation_smoke.py --server .artifacts-agent/stage3-final/MinGo.Agents.Server.dll
python tests/ServerSmoke/policy_smoke.py --server .artifacts-agent/stage3-final/MinGo.Agents.Server.dll
$env:Logging__EventLog__LogLevel__Default = 'None'
./tests/ContextHttpSmoke.ps1 -ServerDll .artifacts-agent/stage3-final/MinGo.Agents.Server.dll -Port 5319
# 既有 HTTP/SSE/Embedded：沿用阶段 1 的导入运行方式，output 改为 stage3-final。
npm --prefix src/Application/Web run build
# 可选浏览器夹具：上述 reconciliation_smoke.py 增加 --hold，按其输出打开本地控制台。
git diff --check
```

兼容与限制：核对依据是人工声明，不代表系统验证外部真实性；SDK 防止原操作自动重放，不宣称外部服务通用 exactly-once。继续仍校验原组合/路由身份，缺少安全元数据的历史记录不能强行恢复。文件宿主仍为单实例写入。Web 未保存草稿仅在当前页面内存保留，已保存依据跨服务重启存在。不扩展本阶段为操作者身份认证或真实供应商测试。

接口、状态、SDK/HTTP 示例及边界见 [工具结果核对说明](tool-result-reconciliation.md)。阶段结论：已验收。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 单独实施阶段 3。确认阶段 1、2 的前置保证，补齐 unknown 工具结果的人工核对、证据持久化、SDK/API/Web 和同 Run 继续。以写入已发生但响应丢失为主样本，验证重启、幂等、冲突和副作用仅一次，按本文规则回填验收。
```

## 阶段 4 · 独立模型调用账本

目的：会话历史提交失败、取消或崩溃时，仍尽可能保留已观察到的调用与用量。

交付：

- 以现有 ModelCall ID 为权威身份，建立独立存储端口和单调修订更新；覆盖普通推理、阶段调用及摘要压缩调用，工具循环和重试明确逻辑调用/尝试的归属。
- 记录开始、已观察到的用量和终态；账本独立于会话历史成功提交，且不创建第二套 Run 状态机。账本写入失败须可观察，不能报告“可靠记录成功”。
- 旧快照用量按稳定身份可重跑导入，缺失数据保持未知；新旧查询使用统一去重口径，保留币种、价格版本和既有成本。
- JSON 默认宿主和嵌入场景也提供明确的实现或配置方式；SQLite 可使用独立表，不强制其他宿主依赖 SQLite。

验收：

- [x] 模型已返回 usage 后使会话历史提交失败，重开后账本仍有该调用；保存过的失败、取消、压缩调用也计入汇总且不重复。
- [x] 重复及乱序修订不会覆盖新值；崩溃后的未结束调用标记中断，未知 token 不归零，不把停机时间计入运行耗时。
- [x] 旧数据迁移中断后重跑无遗漏、无重复；会话快照与账本共存时汇总一致，删除会话后的账本保留/删除策略明确且经过验证。
- [x] 覆盖账本自身写入失败与恢复；用量页、调用详情、摘要次数和成本查询保持一致。

### 阶段 4 验收记录（2026-12-10）

前置复核：Core 已为每次模型调用生成 `ModelCall.Id`，工具通过 `SourceModelCallId` 引用；Run 与 ContextOperation 分别保留推理/摘要调用，usage/cost 支持可空 token、币种和价格版本。内存、JSON、SQLite 的会话提交有 CAS，但用量查询完全依赖会话快照，摘要操作在结束后才写入；历史提交失败会丢失相应记录，崩溃也没有独立的部分 usage。供应商已解析增量元数据，只在最终返回时交给上层。复用这些身份、计价与原始循环，不增加模型执行引擎或 Run 状态机。

实际交付：

- 新增 `IModelCallStore`、`ModelCallEntry(SchemaVersion=1)`、内存/文件/SQLite 实现。每条记录绑定原调用 ID、会话、Run 或压缩操作，使用独立单调修订；原子保留更高修订，相同/旧修订不写回，归属与开始时间不能更换。文件以每调用 JSON 原子 flush/替换，SQLite 使用独立 `model_calls` 表和事务，无新增第三方依赖。
- Core 增加 `RecordModelCall` 边界；供应商通过 `ObserveResponse` 在流式用量到达时先等待独立保存，最终返回的元数据仍兼容。开始先于供应商调用，失败/取消/提前关闭保存终态；阶段保留 StageId。摘要调用提前分配 ContextOperation ID，输出截断重试共享 LogicalCallId、分别记录 Attempt/Id，自动摘要沿用同一入口。
- 历史提交不决定账本提交。开始写入失败不调用模型；观察或终态写入失败终止执行，抛出安全错误码 `model_call_ledger_write` 并通知诊断回调。取消使用独立有界令牌保存。账本只保存元数据；移除上下文诊断里的系统/消息预览，不保留对话文本或工具结果。
- AgentRuntime 在首次执行前（Server 在监听前）导入旧快照、将遗留 running 调用标记 interrupted；终点截至最后保存的观察时间，DurationMs 为单调计时的已知区间，排除停机时间。缺失 token 保持 null，不猜测完整费用。账本中断状态不驱动 Run 恢复或重放模型。
- 旧快照按原 ID 以修订 0 可重跑导入，空 GUID 项使用稳定归属/索引摘要替代；保留旧成本、币种和价格版本，不重新计价。查询合并账本与快照，按调用 ID 去重、账本优先；汇总、趋势、分组、调用列表与单轮用量一致。独立 `GET /api/usage/calls/{callId}` 在原历史缺失时仍能读取。
- Server 的 JSON 默认账本目录为 `<SessionDirectory>-model-calls`；SQLite 使用同数据库独立表；Embedded 显式配置文件账本。SDK 不配置时使用进程内实现，跨重启保证需显式持久配置。删除会话保留不含对话预览的账本，用量页显示“已删除的会话”；内联调用详情可查看压缩/逻辑调用/尝试/耗时/价目，只有原 Run 存在时提供 Inspect。新增详情直接消费当前查询行，没有另建异步请求。

验收证据：

- `tests/CoreContracts/ModelCallLedgerContracts.cs`：内存/JSON/SQLite 同组覆盖返回 usage 后历史提交失败与重开、摘要历史提交失败、两阶段归属、摘要截断两次尝试只计一次压缩、普通/摘要失败及取消的部分用量、账本开始/观察/终态失败及终态提交后确认丢失。开始记录失败的模型调用数为 0，失败后可重新使用已恢复的账本。
- 同组验证并发与乱序修订保留最高版本、相同修订无覆盖、迁移提交后中断再重跑、缺失 ID 的稳定替代、快照与账本去重、旧 USD 价格版本不变、删除会话后用量保留，以及账本不包含提示词预览。
- JSON/SQLite 真实子进程在部分用量已持久化、模型尚未结束时被强制终止；重开后只一条 interrupted 调用，已知输入保留、未知输出仍为 null，观察终点与 DurationMs 不因恢复而增加，重复恢复不增加修订。
- `tests/ServerSmoke/ledger_smoke.py`：实际生产 HTTP/SSE 的 JSON/SQLite 路径验证普通推理与压缩计数、CNY 成本和价目、独立调用详情与单轮用量一致、最终响应前 usage 落盘、取消、强制终止服务并重启、删除与再重启均不重复。样本为 2 次推理 + 1 次摘要 + 1 次取消 + 1 次崩溃，合计 5 次请求、已知输入 65、已知输出 12、压缩次数 1、CNY 0.000063，用量不全 2。
- 实际浏览器验证上述汇总、未知输出“—”、取消/中断结果、已删除会话记录、键盘展开调用详情、摘要用途与价格版本、Run Inspect 的输入 13/输出“—”。无页面控制台错误。浏览器首次连接超时后重连完成所列验收；不把连接失败记为通过。
- Release 整库构建 0 警告、0 错误；完整 CoreContracts、阶段 2/3 policy/reconciliation HTTP、既有 JSON/SQLite HTTP/SSE/重启和 Embedded、ContextHttpSmoke 通过。Web 类型检查与生产构建通过（沿用现有 npm always-auth/email 配置弃用提示）。全部调用均为本地离线夹具。

复现命令（仓库根目录，隔离输出避开既有进程占用）：

```powershell
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath=C:/Users/wangm19/source/repos/MinGo.Agents/.artifacts-agent/stage4-final/
dotnet .artifacts-agent/stage4-final/CoreContracts.dll
dotnet .artifacts-agent/stage4-final/CoreContracts.dll --ledger-only
python tests/ServerSmoke/ledger_smoke.py --server .artifacts-agent/stage4-final/MinGo.Agents.Server.dll
python tests/ServerSmoke/policy_smoke.py --server .artifacts-agent/stage4-final/MinGo.Agents.Server.dll
python tests/ServerSmoke/reconciliation_smoke.py --server .artifacts-agent/stage4-final/MinGo.Agents.Server.dll
$env:Logging__EventLog__LogLevel__Default = 'None'
./tests/ContextHttpSmoke.ps1 -ServerDll .artifacts-agent/stage4-final/MinGo.Agents.Server.dll -Port 5329
# 既有 HTTP/SSE/Embedded：沿用阶段 1 导入运行方式，output 改为 stage4-final。
npm --prefix src/Application/Web run build
# 可选浏览器夹具：上述 ledger_smoke.py 增加 --hold。
git diff --check
```

兼容与限制：会话无 schema 迁移，账本独立建表/目录；旧快照仍可读，原费用不重算。默认保留账本，无级联删除或自动清理接口。每个账本由单一执行宿主拥有；不能对仍在活动的其他宿主调用启动恢复。持久保证截至最后一次成功提交，未报告/未保存的用量保持未知；自定义供应商若只在最终返回报告 usage，不能据此恢复其未返回的部分用量。崩溃后耗时是已知下界，非供应商账单对账。SDK/Hosting 自定义宿主需选持久端口并共享运行时查询，未配置时只承诺内存记录。

配置、失败边界、迁移和查询口径见[模型调用账本说明](model-call-ledger.md)。阶段结论：已验收。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 单独实施阶段 4。复用现有调用 ID、usage/cost 与压缩操作记录，增加独立调用账本及兼容迁移，避免第二套 Run 状态机。重点验证历史提交失败、乱序修订、进程中断、迁移重跑及汇总去重，按本文规则回填验收。
```

## 阶段 5 · 配置驱动的 Harness

目的：让已安装的扩展通过配置组合，不再为每个业务预设修改宿主装配代码。

交付：

- 定义带 schemaVersion 的 Profile，可引用已注册模块、工具、模型、资源、中间件、Adapter 和策略，支持组件版本、参数、顺序及预算约束。
- 解析、验证、排序、冻结后生成现有 Harness 计划；保留代码 Builder 和四类预设入口，避免另一套执行循环。
- 增加指令资源解析与版本快照；会话绑定实际组合，恢复使用准确资源内容或明确拒绝不兼容组合。
- Server 从显式配置发布目录，Web 复用现有预设选择；首版重启生效即可。配置只选择宿主注册的可信组件。

验收：

- [x] 仅新增配置即可发布一个组合现有模块/中间件/资源的业务 Harness，并完成 SDK、HTTP 和 Web 对话。
- [x] 未知字段、组件、版本、非法参数及顺序环在运行前失败，错误能定位配置项，工具执行计数为 0。
- [x] 修改展示名称或默认项不破坏旧绑定；执行配置变化按冻结快照或兼容规则处理，旧审批不套用新策略。
- [x] 旧配置/旧会话默认语义、根 AGENTS 规则、Research Brief 阶段和 Coding 审批回归通过。

### 阶段 5 验收记录（2026-12-10）

前置复核：阶段 1 已有组件 ID/Version、稳定拓扑排序、next 单次与作用域资源生命周期、恢复指纹；阶段 2 已有最终参数授权、结果投影、文本过滤和观察器。Builder 仅支持代码装配，目录来自 ApplicationHarnesses 的四个预设，管线为运行时全局组合。会话已保存 HarnessDefinition，Core 已支持阶段和预算。本阶段复用这些保证，在现有循环之前增加声明式编译与独立组合选择。

实际交付：

- 新增 schemaVersion=1 的 `HarnessProfileDocument`、Profile、组件/工具/模型引用和 `HarnessProfileBinding`；宿主注册表 `HarnessProfileRegistry` 提供精确版本、参数 schema、配置动作及资源。严格解析拒绝未知字段、重复属性、错误类型和无效 null，参数采用既有有界校验器；错误携带 JSON 路径。配置不能指定程序集、任意类型或自动安装代码。
- `HarnessBuilder.AddProfiles` 冻结目录和注册表，为各 Profile 复制宿主组合，再调用原 Builder 排序/编译。Module、Run/Model/Tool 中间件、Adapter 及执行策略均可由可信宿主注册；Profile 策略不进入其他预设。执行仍由根运行时持有同一会话互斥、准入、Core RunExecution 和模型账本，摘要也使用匹配的组合。
- 指令资源保存 ID、版本、内容和摘要；文件限制在目录内，拒绝越界/链接并限制大小。解析结果及参数、模型范围、预算写入会话计划快照。名称、阶段展示名、默认项不进入执行身份，旧会话不被新目录覆盖；执行指令、资源、参数、版本、顺序或预算变化时明确拒绝旧执行，恢复原配置后可继续同一审批。公共会话不返回组件参数和资源快照集合。
- Server 增加 `Agent:HarnessProfilesPath`、`GET /api/harness-components`，既有 `/api/harnesses` 提供默认项、模型范围、预算和版本/摘要。内置注册 response-style Module、model-instructions 中间件、redact 过滤和 approval 授权器；四种旧预设继续存在，配置 ID 不得覆盖。非法启动给出定位错误并退出。Web 复用菜单/模型选择，处理目录与模型请求的先后，限制预算，并在绑定失配时保留历史、禁止继续执行。
- 跨二进制验收发现 SDK 自有审批组合委托的原始 IL token 会随无关编译变更而变化。现用稳定身份描述该 SDK 委托；实际宿主策略仍在原管线身份中。仅对已验证的阶段 4 Release 委托提供精确旧完整指纹兼容，其他字段必须逐一匹配；不是忽略组合校验或按相同 ID 放行。未知旧指纹继续保守拒绝。

验收证据：

- `tests/CoreContracts/ProfileContracts.cs` 在内存/JSON/SQLite 同组覆盖 Module、Adapter、中间件排序、授权/投影/过滤/观察、资源快照、默认模型/预算、管线隔离、声明式两阶段与账本归属；改名、改默认 Harness/模型与阶段展示名不破坏旧绑定。参数/资源变化或目录删除后，旧审批在模型与副作用前拒绝且修订不变，恢复原配置后执行一次。
- 无效 schema 版本、未知/重复字段与 null、未知组件/工具/模型/资源版本、非法参数、缺失排序依赖、自环、非法预算和阶段工具范围均有拒绝测试，模型/工具计数为 0；文件资源越界有路径定位回归。完整 CompositionContracts/PolicyContracts 及已有四预设、项目规则、Research Brief、Coding 审批与恢复、摘要、账本、Invocation/Workflow 契约通过。
- `tests/ServerSmoke/profiles_smoke.py` 用生产 HTTP/SSE 验证仅新增 JSON+资源发布第五个业务预设，模块/中间件/资源进入模型请求，工具等待配置授权、结果通过配置过滤；普通预设不受影响。改名/默认项后服务重启继续原审批；参数/资源不兼容时返回执行错误且模型请求数不变；恢复原文件后继续。五组非法配置在监听前拒绝，并给出 `$.profiles[0]...` 定位。
- `tests/ProfileCompatibility/verify.py` 先用保留的阶段 4 SDK 二进制编译同一宿主并保存真实审批，再只替换 SDK DLL。原策略完成原 Run，外部文件仅写入一次；换宿主审批策略的负向样本在副作用前拒绝。该测试不以本版本自造快照代替二进制升级。
- 实际浏览器：目录默认“配置分诊”及原四项同在菜单，预算为 8.19K；新建、发送、键盘批准工具后得到 `profile-ok`；切换普通会话显示 `offline-ok` 与原预算。普通菜单按钮背景透明、边框 0。通过离线代理注入创建 503，输入保留且可重试；注入旧 Profile 会话读取延迟后切换普通会话，迟到响应未覆盖标题、模型预算或消息，回到 Profile 会话仍正确读取历史。
- Release 整库构建 0 警告、0 错误；完整 CoreContracts、Web 类型检查/生产构建、生产 Profile HTTP、阶段 2 policy HTTP、阶段 4 ledger HTTP、既有 JSON/SQLite HTTP/SSE/重启和 Embedded、ContextHttpSmoke 通过。模型均为本地离线夹具，无真实供应商调用；保留现有 npm always-auth/email 弃用提示。

复现命令（仓库根目录，使用隔离输出）：

```powershell
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath=C:/Users/wangm19/source/repos/MinGo.Agents/.artifacts-agent/stage5-final/
dotnet .artifacts-agent/stage5-final/CoreContracts.dll
dotnet .artifacts-agent/stage5-final/CoreContracts.dll --profiles-only
python tests/ServerSmoke/profiles_smoke.py --server .artifacts-agent/stage5-final/MinGo.Agents.Server.dll
python tests/ServerSmoke/policy_smoke.py --server .artifacts-agent/stage5-final/MinGo.Agents.Server.dll
python tests/ServerSmoke/ledger_smoke.py --server .artifacts-agent/stage5-final/MinGo.Agents.Server.dll
# 有保留的旧版 SDK 输出时：
python tests/ProfileCompatibility/verify.py --before .artifacts-agent/stage4-final --after .artifacts-agent/stage5-final
$env:Logging__EventLog__LogLevel__Default = 'None'
./tests/ContextHttpSmoke.ps1 -ServerDll .artifacts-agent/stage5-final/MinGo.Agents.Server.dll -Port 5339
# 既有 HTTP/SSE/Embedded：沿用阶段 1 导入运行方式，output 改为 stage5-final。
npm --prefix src/Application/Web run build
# 浏览器夹具：profiles_smoke.py 增加 --hold，控制台 /fixture-control 可注入失败/延迟。
git diff --check
```

兼容与限制：会话无表结构迁移，缺失 Profile 走旧代码路径。配置重启生效；执行组件版本由可信宿主声明，不推断捕获状态，不动态安装提供商或插件。首版对不兼容 Profile 明确拒绝，需恢复原资源/参数/组件才能继续，不在运行时重建已移除插件；未知历史组合指纹仍需原版本处理。工具预算沿用原暂停/显式续跑约定；上下文/输出受保存上限约束。资源与参数快照属于受信存储，凭据应留在宿主凭据设置。真实远端 Adapter/供应商不在本阶段验收范围。

配置、SDK、接口和兼容行为见 [Harness Profile 说明](harness-profiles.md)，可直接使用 [示例目录](../examples/profiles/catalog.json)。阶段结论：已验收；阶段 6 状态见下节。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 单独实施阶段 5。确认阶段 1、2 已验收，将声明式 Profile 编译到现有 Harness 计划，接入已注册组件、版本参数、指令资源和 Server 目录。以只改配置新增业务预设为主验收，保留现有 Builder、会话和恢复兼容，按本文规则回填结果。
```

## 阶段 6 · 会话工作区重新绑定

目的：让已有空闲会话更换或清除工作区，明确授权变化对下一轮的影响。

交付：

- SDK/Hosting/API 增加工作区配置入口，沿用现有工作区 ID 和服务端目录管理，允许清除为 None；通过预期修订原子保存。
- 活动、审批、暂停或待核对时拒绝变更。新 Run 使用新目录、工具权限和根 AGENTS；原 Run 的恢复快照保持原绑定。
- 工作区修改与模型/协议/上下文偏好相互独立；Web 在会话页显示、切换和清除，失败保留原绑定。

验收：

- [x] A → B → None → A 经重启仍正确；None 无文件工具，不读取项目规则；失效/停用目录不回退进程目录。
- [x] 并发修改模型和目录时旧修订返回冲突，不能覆盖彼此设置；新 Run 不能在旧配置版本上启动。
- [x] 活动及全部待恢复状态拒绝变更，原 Run 恢复仍使用原路径和规则快照；旧会话绑定可兼容读取。
- [x] 浏览器完成更换和清除，迟到响应不更新别的会话，错误提示与键盘操作符合现有交互约定。

2026-12-10 实施与验收记录：

- **前置复核**：阶段 3 的 `SessionOperations` 与 `RunHost` 已覆盖执行/排队互斥，`RunRecovery.IsBlocking` 覆盖审批、预算暂停、中断恢复和待核对；三种存储已有预期会话修订 CAS。阶段 5 的保存 Profile 仍通过 `ForPlan` 解析，未绕过组件版本、模型路由和工具组合检查。原有缺口是已有会话无修改入口、模型/新轮次缺少客户端修订，以及 Run 未独立保存工作区身份。
- **SDK/Hosting**：新增 `ConfigureWorkspaceAsync`，允许显式 null，复用门控和原子提交；带修订的 `ConfigureModelAsync`、`RunTurnInput` 与 Hosting 重载防止陈旧意图。每个新 Run 保存工作区 ID、宿主资源身份和入场会话修订；恢复校验绑定且复用原规则文本。新 Run 入场 CAS 提前至自动摘要之前，竞争失败不会先产生摘要模型调用。摘要正常失败保留账本/上下文失败证据并撤回未开始的普通 Run。
- **API**：`PATCH /api/sessions/{id}/workspace` 必须显式提供 `workspaceId`（可 null）和 `revision`；返回公开会话，错误为 400/404/409。模型 PATCH 支持 `revision`，新轮次支持 `sessionRevision`；已存在 execution ID 保持去重。Server 仍使用目录登记 ID，既有 ID 不可改路径；失效/停用资源不回退目录。
- **Web 实现**：已有会话选择器可更换/清除/新增，门控时禁用，保存反馈注明下一轮生效。捕获发起会话和修订；失败保留已确认绑定，409 读取该会话再提示，不自动重试；迟到响应仅写对应缓存，拒绝较旧修订。复用现有全局 Button、选择器和键盘逻辑；浏览器通过证据见下节。
- **已通过的行为验收**：`WorkspaceContracts` 对内存/JSON/SQLite 覆盖 A/B/None、重建 Runtime、模型/协议预算偏好不丢、陈旧修订、提交失败、注入并发入场 CAS 冲突（含潜在摘要，模型调用为 0）、真实运行/审批/暂停/未知工具核对门控。恢复后仍在 A 产生一次实际文件副作用，B 为 0；根规则更改不影响恢复，旧 Run 缺失 Workspace 字段可兼容。`workspace_smoke.py` 对 JSON/SQLite 多次终止并重启真实 Server，验证 HTTP/SSE、必填字段/非法选择、修订冲突、execution 去重、真实目录读取、审批后只编辑 A、运行中拒绝与停用/失效目录。
- **回归**：完整 `CoreContracts` 通过，覆盖阶段 1～5、压缩失败原子行为、Hosting/Invocation/Workflow；策略、人工核对、模型账本和 Profile 的 HTTP/SSE 回归通过。`ContextHttpSmoke.ps1` 的预算、协议/模型恢复、工作区及重启检查通过；初次启动遇到本机 Windows EventLog 写入权限错误，设置既有日志级别环境项后通过。最终 Release 构建 0 warning/0 error，Web 类型检查及 Vite 构建通过（仅既有 npm 用户配置提示），`git diff --check` 无空白错误。
- **浏览器初次受阻与恢复**：初次连接/导航多次超时，阶段当时保留部分完成。续验改用所选浏览器提供的文档化 Tab/Playwright 接口，连接恢复后完成下面全部真实页面验收，原阻塞已解除。

### 阶段 6 浏览器补充验收（2026-12-10）

隔离 Server + 离线模型 + 最新 Web 生产构建，使用 `workspace_smoke.py --hold` 的同源控制页及真实应用 iframe。故障控制只存在于测试代理，产品不含测试开关。

| 检查 | 实际操作与观察 | 结果 |
| --- | --- | --- |
| 更换与清除 | 已有会话 A→B→None→B→A；选择器、目录状态与下一轮生效提示一致。通过新增目录入口选择已登记 A，重新加载应用仍显示 A。 | 通过 |
| 保存失败保留 | B 绑定下将下一次 PATCH 置为 503，选择 None 后显示错误，仍为 B，未发送草稿完整；请求记录仅一次失败。显式重试用相同会话修订清除成功，无自动重试。 | 通过 |
| 真实修订冲突 | 代理先向 Server 提交竞争清除，再转发旧修订的 A 选择；Server 实际返回 409。页面刷新为竞争方的 None，显示重新确认提示，草稿保留，没有自动覆盖。请求样本：旧 revision 81，竞争提交后刷新 revision 82。 | 通过 |
| 迟到响应隔离 | 将原会话 None→B 的成功响应挂起，确认保存中控件禁用；在应用侧栏切到另一会话，填写另一份草稿，再释放响应。新会话仍为原通用预设、无工作区按钮，无原会话反馈，草稿不变；返回原会话显示 B，原草稿也未丢。请求记录始终指向原会话。 | 通过 |
| 键盘与焦点 | 通过筛选、ArrowDown/ArrowUp、Enter 更换和清除；空筛选 Enter 无误选；Escape 关闭并返回触发器，Tab/Shift+Tab 在选择器和发送按钮之间移动。发现并修复异步保存禁用触发器后丢失焦点：等待保存结束，仅同一视图、文档仍有焦点且当前焦点落在 body 时恢复触发器。最终构建重新加载复验：正常保存恢复焦点；已切到外层文档的控件时不抢回焦点。 | 通过 |
| 样式与名称 | 工作区触发器具有可访问名称；默认背景 rgba(0,0,0,0)、边框 0px，键盘焦点为 2px 实线轮廓。 | 通过 |

修复后重新运行 Web 类型检查/生产构建及三种存储 `CoreContracts --workspace-only`，均通过；浏览器重新加载最终构建复验焦点修复。共享选择器只补异步完成后的焦点恢复与视图检查，保留原选择/关闭操作。测试代理新增真实竞争提交、可释放的挂起响应和可见请求记录，便于后续复验。阶段结论：**已验收**。

本轮命令（在仓库根目录）：

```powershell
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath=C:/Users/wangm19/source/repos/MinGo.Agents/.artifacts-agent/stage6-final/
dotnet .artifacts-agent/stage6-final/CoreContracts.dll --workspace-only
dotnet .artifacts-agent/stage6-final/CoreContracts.dll
npm --prefix src/Application/Web run build
python tests/ServerSmoke/workspace_smoke.py --server .artifacts-agent/stage6-final/MinGo.Agents.Server.dll
python tests/ServerSmoke/policy_smoke.py --server .artifacts-agent/stage6-verify/MinGo.Agents.Server.dll
python tests/ServerSmoke/reconciliation_smoke.py --server .artifacts-agent/stage6-final/MinGo.Agents.Server.dll
python tests/ServerSmoke/ledger_smoke.py --server .artifacts-agent/stage6-verify/MinGo.Agents.Server.dll
python tests/ServerSmoke/profiles_smoke.py --server .artifacts-agent/stage6-verify/MinGo.Agents.Server.dll
$env:Logging__EventLog__LogLevel__Default = 'None'
./tests/ContextHttpSmoke.ps1 -ServerDll .artifacts-agent/stage6-final/MinGo.Agents.Server.dll -Port 5201
git diff --check
# 浏览器续验：打开输出 base 的 /fixture-control，控制页内嵌真实应用和请求记录。
python tests/ServerSmoke/workspace_smoke.py --server .artifacts-agent/stage6-final/MinGo.Agents.Server.dll --hold
```

兼容与限制：无存储表结构迁移；缺失 Run.Workspace 沿用旧恢复路径，新绑定检查不追溯伪造旧资源身份。原 SDK 模型/运行重载和不带修订的 HTTP 客户端仍兼容，需检测客户端陈旧意图时应传修订（Web 已传）。新 Run 使用当前目录、规则及权限，清除不会删除历史文件内容。自定义宿主须提供稳定 `WorkspaceIdentity` 或保证 ID 永不改指。沿用单 owning host 约定，不新增分布式执行锁。进一步接口和验收夹具用法见 [会话工作区绑定](session-workspace-binding.md)。本轮未提交 Git。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 单独实施阶段 6。确认阶段 3 的恢复门控与修订约定，基于现有 WorkspaceId 管理补齐已有空闲会话更换/清除工作区的 SDK/API/Web。验证 None、重启、冲突、模型偏好不丢失及原运行恢复仍用原绑定，按本文规则回填验收。
```

## 阶段 7 · 供应商与模型接入补充

目的：补充可复用接入能力，减少靠手填容量和协议细节才能使用的情况。

前置复核（2026-12-10）：现有 `ISupplierAdapter`/`SupplierRegistry` 已分离供应商与四种 wire 协议，`ProtocolModelProvider` 冻结路由并在请求前校验附件/档位；`ModelCompletion` 和阶段 4 账本保留部分/未知用量。Core 保持唯一工具循环，Harness 持久化模型/协议偏好与会话预算。阶段 7 复用这些入口，未增加平行 Loop，未修改阶段 3 恢复门控；新能力不能自动扩大已保存预算。

本阶段分三个交付单元，可依次实施并分别记录状态；三项都通过才完成阶段：

- **7A DashScope**：供应商专用目录分页、地域/端点、推理参数编码和配置预设；兼容网关继续使用通用入口。
- **7B 容量目录**：随包精确提供商＋模型快照、来源/日期和维护刷新入口。供应商声明优先，目录只补缺失字段，未知仍未知。目录更新不自动扩大会话已保存预算。
- **7C IChatClient**：提供可选适配入口，映射文本流、工具调用、usage、取消和错误；声明附件及私有续传的支持边界，明确借用客户端的生命周期。

### 7A 验收记录（2026-12-10）

已实现独立 `DashScopeSupplier` 与北京/新加坡/弗吉尼亚/香港类型预设，复用现有 Chat 协议、鉴权和 SSE 收集器。原通用兼容网关不继承 DashScope 参数规则。专用目录使用 `page_no/page_size` 和 `output.models/total`，分页去重，任一页失败整体拒绝，不保存部分清单；代理前缀保留。已确认模型的 none/high 编码为顶层 enable_thinking，qwen3.8-max 支持已声明的 effort；未知模型不猜测推理档位。配置样本见 `examples/providers/dashscope.json`。

离线 `CoreContracts --provider-expansion-only` 中 7A 已通过分页、鉴权、失败、去重、空缺/取消拒绝、代理前缀、地域与两类模型的实际请求体编码；Release 构建通过。补齐思考模式保守输入/输出限制，`reasoning_content` 使用原受保护续传字段，连空串也与“缺失”区分；JSON/SQLite 的实际 HTTP/SSE 验证了审批重启后回传且公开视图脱敏。SDK/HTTP 拒绝不支持的协议，HTTP 还覆盖错误地域、跨源目录和带查询的基础地址。依据：[模型清单](https://docs.modelstudio.console.alibabacloud.com/en/model-studio/list-models)、[地域端点](https://docs.modelstudio.console.alibabacloud.com/en/model-studio/base-url)、[Chat 参数](https://help.aliyun.com/en/model-studio/qwen-api-via-openai-chat-completions)。7A 已验收，之后按顺序实施 7B；真实联调状态单独列于下文。

### 7B 验收记录（2026-12-10）

已实现内嵌 JSON 容量快照与 `ModelCapacityCatalog`，按供应商类型＋模型 ID＋协议精确匹配。首包 12 项，覆盖 GPT-4.1/GPT-4.1-nano 的明确 ID/日期快照及两协议，以及四个 DashScope 地域的 qwen3.5-plus-2026-02-15；不做模糊前缀匹配，不补兼容网关或改指代理的原厂容量。每字段只补空缺，保留上游声明和手填窗口，并提供来源 URL、核对日期、具体补充字段。SDK 和 Server 装配应用相同目录，Server 暴露容量来源。`tools/model_capacity_catalog.py` 在离线候选上校验并显示差异，显式 --write 才更新随包资源，不读取凭据、不自动联网。

离线 7B 契约已通过：精确/未知/同名网关、上游逐字段优先及部分补充来源、手填窗口优先、来源日期、目录自身字段可刷新、能力刷新不扩大会话已保存 4096 token 预算。12 项快照校验通过，非法重复候选被维护命令拒绝；默认审阅不改变随包文件。实际 Server HTTP 证明原厂模型显示目录来源，同名兼容模型仍未知，原生清单刷新后会话预算保持 4096。依据来源保存在每条快照中。7B 已验收，之后按顺序实施 7C。

### 7C 验收记录（2026-12-10）

新增独立可选程序集 `MinGo.Agents.Providers.ExtensionsAI`，固定依赖 `Microsoft.Extensions.AI.Abstractions` 10.11.0；Core/Harness/原 Providers/Server 均不依赖它。`ChatClientModelProvider` 直接实现现有 `IModelProvider`，新建每次请求的 ChatMessage/ChatOptions，向借入客户端提供不可执行的函数声明，不包装第二个工具循环。

`ChatClientContracts` 已通过真实 Core 文本→函数调用→一次副作用→同 CallId 工具结果→最终答复；验证流式文本、模型/响应关联、增量用量、缺失用量保留 null、中途失败保留观察证据、取消和枚举器清理。图片/PDF 在显式声明能力后映射 DataContent，未声明图片在客户端派发前拒绝；私有推理块不进入答复，带原厂私有工具续传的历史明确拒绝。借用客户端不释放，显式 ownsClient 在 Dispose 时只释放一次，包装器释放后拒绝新请求。7C 已验收。

兼容边界：适配器要求支持流式、基于普通消息重放的客户端，不自动复用私有 ConversationId/ContinuationToken/RawRepresentation，不猜测会话推理档位映射；宿主应固定客户端策略并按既有注册契约管理版本。DashScope 首版支持 Chat，不启用未实现的 Responses/Messages 路由，也未新增 thinking_budget 配置入口；仅已核对模型显式编码推理档位。原兼容网关、四类协议和旧会话路径保留。

### 阶段 7 整体验收与真实联调状态

完整 `CoreContracts` 退出 0：覆盖四类协议、多模态编码/拒绝/媒体预算、阶段 1～6 的组合、核对、账本、Profile、工作区、Hosting/Invocation/Workflow。最终新增/修复后的 7A/7B/7C 专项再次通过；Release 整库构建 0 warning/0 error。JSON/SQLite 新供应商 HTTP/SSE、既有多模态上传/重启 HTTP、`ContextHttpSmoke` 的模型/协议/预算恢复与设置验证通过；Web 类型检查/生产构建通过（仅既有 npm always-auth/email 配置提示），`git diff --check` 无空白错误。还原首次受网络限制，使用已缓存的官方 NuGet 包完成，未改全局包源。

真实联调：本轮模型、认证、分页、故障和私有续传均使用本地离线夹具；未使用真实 DashScope 地域密钥、未发起计费推理，也未连接真实 IChatClient 供应商。地域账号权限、供应商可用型号及真实网络联调留给部署方，不把离线通过等同于供应商服务可用性。此为本阶段约定的独立记录，不影响已完成的离线协议验收。

复现命令（仓库根目录）：

```powershell
# 本轮受限环境使用本机已缓存的官方包；普通联网环境可按原流程 restore。
dotnet restore tests/CoreContracts/CoreContracts.csproj --source "$env:USERPROFILE/.nuget/packages" -p:NuGetAudit=false
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath=C:/Users/wangm19/source/repos/MinGo.Agents/.artifacts-agent/stage7-final/
dotnet .artifacts-agent/stage7-final/CoreContracts.dll --provider-expansion-only
dotnet .artifacts-agent/stage7-final/CoreContracts.dll
python tools/model_capacity_catalog.py
python tests/ServerSmoke/provider_expansion_smoke.py --server .artifacts-agent/stage7-final/MinGo.Agents.Server.dll
$env:MINGO_MEDIA_SERVER = (Resolve-Path .artifacts-agent/stage7-final/MinGo.Agents.Server.dll).Path
python tests/ServerSmoke/multimodal_smoke.py
$env:Logging__EventLog__LogLevel__Default = 'None'
./tests/ContextHttpSmoke.ps1 -ServerDll .artifacts-agent/stage7-final/MinGo.Agents.Server.dll -Port 5202
npm --prefix src/Application/Web run build
git diff --check
```

配置、维护刷新、SDK 使用和边界见 [提供商接入说明](provider-expansion.md)。阶段结论：**7A、7B、7C 全部已验收**。阶段 7 结束时未提交 Git；阶段 8 启动前已将当时全部本地变更提交为 `263641e`（`feat: implement workspace rebinding and provider expansion`）。

验收：

- [x] 分页去重、分页失败、代理前缀和地域配置有离线夹具；推理实际 HTTP 请求中的参数编码符合声明。
- [x] 精确目录匹配、上游覆盖、未知模型、同名兼容网关均得到正确容量与来源；刷新可审阅且不接触密钥。
- [x] IChatClient 完成文本→工具→结果→答复，保留调用关联；覆盖取消、未知 usage、多模态支持/拒绝及资源释放。
- [x] 四类现有协议、模型切换、媒体预算和提供商设置回归通过；真实供应商联调状态单独记录。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 实施阶段 7，先复核并从首个未完成单元 7A/7B/7C 顺序推进，分别记录验收。复用现有供应商/协议注册和能力来源契约，补齐 DashScope、精确容量目录与可选 IChatClient 适配。验证分页、编码、未知能力和工具调用关联，三个单元通过后才标阶段完成。
```

## 阶段 8 · 遥测导出

目的：让已有埋点可以在外部后端关联排障，同时保持账本为用量事实来源。

交付：

- SDK 使用现有 BCL ActivitySource/Meter，Server 可选配置 OTel/OTLP traces、metrics、logs；未启用时应用照常运行。
- 关联 Run、模型和工具；增加活跃操作、未知用量及账本错误指标，记录脱敏的结构化完成日志。
- 明确采样、队列、导出失败和关闭刷新策略；低基数指标标签不包含会话/运行 ID，日志与 traces 不包含凭据、正文及私有续传。

验收：

- [x] 本地 OTLP 接收器收到一条完整的 Run→模型→工具→模型链路及相应指标、日志，父子与关联 ID 正确。
- [x] 取消、失败和压缩调用归属正确，活跃计数归零；采样关闭或丢弃 traces 时账本统计不变。
- [x] 接收端失联、缓慢和重启时队列有界，业务不中断，服务关闭在有界时间内完成。
- [x] 导出内容脱敏测试通过；关闭导出无额外外联，文档提供可运行配置及已知丢失边界。

### 阶段 8 验收记录（2026-12-10）

前置复核：阶段 4 已有独立 `IModelCallStore`、按调用 ID/修订幂等写入、启动恢复、内存/JSON/SQLite 存储及基于账本的用量查询；既有调用 SpanId/Run TraceId 可继续使用。原 BCL `ActivitySource/Meter` 只覆盖普通模型/工具和部分耗时，缺少摘要、完成日志、活跃数、未知用量、账本错误以及 Server 导出装配。没有为遥测增加第二份用量事实或恢复存储。

实际交付：

- SDK 新增 BCL `AgentDiagnostics` 操作作用域和无正文完成通知，贯通 Run、阶段索引、模型调用 ID、attempt、摘要 ContextOperation、工具源模型调用。模型和工具在操作结束时及时停止 span，取消/异常/枚举结束释放活跃计数；监听器或导出异常不接管业务结果。摘要保留原 ContextOperation 账本归属，自动摘要可额外关联 Run。
- Server 新增默认关闭的 `Agent:Telemetry`，使用官方 OpenTelemetry/OTLP 1.21.0，分别启用 traces、metrics、logs。SDK 无新增包；无新增 API、Web 或存储格式。专用资源/源/指标视图/完成 logger 不自动导出通用应用日志、HTTP、异常和正文。
- traces 对标签和值执行白名单，去掉上游模型/工具名和原始调用 ID；工具操作 ID 仅输出 SHA-256。清除名称污染、状态描述和 tracestate，含扩展 events/links 的 span 丢弃。完成日志仅输出状态、计数和安全关联 ID，指标不含会话/Run ID，基数受限。配置与错误不带凭据。
- trace 比例采样、有限 traces/logs 队列与 batch、指标周期读取、HTTP 超时/大小/连接数限制、共享关闭期限均显式配置并校验；拒绝引入实验性独立 retry 队列的环境覆盖。接收器不可用不使模型/工具重试，账本继续独立写入。正常关闭尝试刷新三类信号，超过总预算即返回。

兼容：无存储迁移；历史调用缺少遥测 ID 仍可查询和恢复，不合成历史 spans。每次恢复操作可创建新 trace，用原 Run ID 关联。未启用导出时不构造导出器或发出遥测请求，现有嵌入宿主可继续订阅 BCL 埋点。指标只用于进程排障，不能替代账本结算。

验收证据：

- Release 全解构建：0 warning、0 error。`CoreContracts` 全量通过，包含阶段 1～7 保证、三种存储、账本提交失败/取消/进程崩溃恢复/去重、摘要及副作用恢复。
- `telemetry_smoke.py` 的标准库本地 OTLP HTTP/protobuf 接收器解码生产管线输出：Run→模型→工具→模型父子、日志 trace/span、持久 SpanId、源模型 ID、阶段 0/1 及摘要父操作/ContextOperation 均匹配；取消与失败保留部分 usage，活跃四类归零；未知用量与账本写入错误指标出现。
- 比例 1、比例 0、Enabled=false 三组模型调用数、purpose/status/usage 相同、工具副作用一次。比例 0 无 traces 但有 metrics/logs；关闭管线无遥测请求。敏感正文、参数、结果、模型名、凭据、上游 ID/私有续传及资源环境变量 canary 未进入任何 protobuf；注入的名称、属性、异常描述、事件和 tracestate 未泄露。
- 16 容量队列/8 项 batch 下连续 10000 次操作，生产耗时低于 5 秒，观察到饱和丢弃，单次 traces/logs 请求不超过 8 项；1 秒慢响应、503、失联、原端口重启均不阻断模型/工具与账本。接收器慢至 3 秒且存在待发 batch 时，关闭配置 2000 ms、实测小于 2600 ms。60 秒导出周期下提前正常关闭，三类待发信号均到达。
- 真实 Server HTTP/SSE 请求导出三类信号。独立账本 HTTP（JSON/SQLite）及上下文 HTTP 回归通过，包含重启、取消、用量去重、配置与恢复门控。上下文脚本首次运行因受限 Windows EventLog 权限未启动；仅在测试进程禁用该提供程序后通过，无生产日志配置变更。遥测脚本修正了 Windows 临时目录日志释放顺序，并容忍故障测试预期的连接重置。

本轮命令（输出隔离在 `.artifacts-agent/stage8`）：

```powershell
# 当前网络受限，先从本机已有包缓存恢复；未修改 NuGet 全局配置
dotnet restore src/Application/Server/MinGo.Agents.Server.csproj --source C:/Users/wangm19/.nuget/packages -p:NuGetAudit=false
dotnet restore tests/CoreContracts/CoreContracts.csproj --source C:/Users/wangm19/.nuget/packages -p:NuGetAudit=false
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath="$PWD/.artifacts-agent/stage8/"
dotnet .artifacts-agent/stage8/CoreContracts.dll
python tests/ServerSmoke/telemetry_smoke.py --probe .artifacts-agent/stage8/CoreContracts.dll --server .artifacts-agent/stage8/MinGo.Agents.Server.dll
python tests/ServerSmoke/ledger_smoke.py --server .artifacts-agent/stage8/MinGo.Agents.Server.dll
$env:Logging__EventLog__LogLevel__Default='None'
./tests/ContextHttpSmoke.ps1 -ServerDll .artifacts-agent/stage8/MinGo.Agents.Server.dll -Port 5279
git diff --check
```

配置、导出字段与故障策略见 [遥测导出](telemetry.md)。边界：本地协议接收器已验收，未部署真实外部观测平台或仪表盘；未更改 Web，无新增浏览器验收项。无持久遥测队列，不承诺满队列/采样/隐私筛除/接收故障后补发或强杀刷新；独立账本仍负责恢复与事实保存。阶段结论：**阶段 8 已实施并验收**。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 单独实施阶段 8。确认阶段 4 已验收，复用 SDK 的 ActivitySource/Meter，在 Server 增加可选 OpenTelemetry/OTLP 三类导出。用本地接收器验证完整链路、脱敏、采样不影响账本、故障有界及资源关闭，按本文规则回填验收。
```

## 阶段 9 · 完整远端 Agent 接入

目的：将现有 HTTP Invocation 能力接入可选择、可查询和可恢复的应用会话。

交付：

- 发布本地/远端 Agent 后端目录和能力声明；完整远端 Agent 拥有自己的 Loop/历史，与外部模型、MCP 工具区分。
- 新建远端会话不依赖本地模型；持久关联本地会话、稳定 Invocation ID 和远端 Run。仅按远端实际协议提供查询、取消、恢复和检查能力。
- Web 提供远端状态刷新、支持的恢复操作及未知结果人工核对；核对记录证据，不向远端重新派发。
- 扩展现有 Invocation 而非新建平行客户端；本地不能承诺拦截远端内部工具。远端 usage 不可获得时保持未知，避免同一调用重复计账。

验收：

- [x] 本地零模型配置时可以创建远端会话并完成请求；远端输入/输出在独立进程或 HTTP 夹具中验证。
- [x] 服务已受理但响应丢失、临时 404、连接中断及客户端重启后，重复提交同一 ID 只查询，远端副作用为 1 次。
- [x] 无查询/恢复能力时界面和 API 明确限制；不可确认结果进入核对而不重新派发。
- [x] 取消、远端审批/等待、人工核对、重复决定和原 Run 恢复贯通 API/Web；旧本地会话、凭据隔离与账本回归通过。

### 阶段 9 验收记录（2026-12-10）

前置复核：阶段 3 已有未知工具结果门控、证据与修订/幂等保护；阶段 4 已有独立调用账本、三种存储和启动恢复；阶段 5 已有冻结 Profile/版本及配置身份校验。现有 `InvocationClient` 已在外联前持久认领，相同请求只查询，并绑定返回的远端 Run；`HttpInvocationBackend` 已实现派发/查询/取消/恢复。缺口为应用级完整远端 Agent 目录、无模型会话、持久关联、能力门控、核对/审批转交以及 Web。工作树初始干净，基线提交为阶段 8 的 `2e9ab8a`；本轮未执行 Git 提交。

实际交付：

- SDK `RemoteAgentSessions` 在 Hosting 层复用 ISessionStore、IModelCallStore 和既有 InvocationClient，完整远端 Agent 不进入本地模型—工具循环。会话保存可选 Remote 绑定，Run 保存远端会话/Invocation/Run 关联、命令历史及核对证据；新建不依赖模型、工作区或本地 Profile。先持久化操作意图，再认领与外联；意图存在后，重复请求和重启只读取已确认结果或查询原操作，即使无法确定是否真正发出也不自动重派。
- `InvocationCapabilities` 增加查询、取消、恢复、审批、核对、检查和逐调用用量能力，沿用两布尔旧构造入口。新增决定/核对请求及公开状态 DTO，HTTP 客户端保留基址前缀，响应大小有界，不复制网络客户端。不支持能力在派发前拒绝；客户端不得声称本地可拦截完整远端 Agent 的内部工具。
- Server `Agent:RemoteAgents` 发布只读目录 `/api/agents`，现有创建会话 API 增加 backendId 分支；`/sessions/{id}/remote` 下提供派发、查询、命令和本地核对。目录、版本、目标身份与能力冻结，变化后旧会话拒绝转向新目标。凭据只从宿主环境变量读取，不出现在目录或会话；禁止不安全端点、凭据 URL、重定向和 cookie。恢复保持原本地 Run 和远端 Run，新 Invocation 只表示本次恢复操作。
- 无响应、临时 404、断连或无查询能力时保留 pending_confirmation，并阻止普通新轮次。人工核对结案与远端回执分开：保存外部依据和本地结果，保留远端最后未知状态，不伪造远端确认，不再次查询/派发。远端主动等待核对时，只在其声明接口的情况下转交依据，由远端拥有内部工具恢复策略。决定重复幂等、冲突 409；未变化查询不增加修订。
- 仅将远端实际报告的逐模型调用按命名空间后的稳定调用 ID 和修订写入独立账本；同一调用恢复/查询不会重复计账，已持久化的事实不依赖最终会话提交。远端 running 调用不因本地重启伪装为 interrupted。未报告逐调用时不造调用数或零 token，API 提供 remoteUsageUnknownRuns，页面明确显示未知；不套用本地模型价目。
- Web 复用现有会话侧栏、新会话菜单、对话记录和全局 Button；远端面板提供消息、状态、能力限制、检查、取消、审批、暂停恢复及两类核对。隐藏本地模型/工作区/附件/上下文控件。异步结果更新原会话，切换后不会串入当前会话；表单保留失败输入，原生按钮与表单支持键盘操作。

兼容：AgentSession/AgentRun 新增可选字段，旧 JSON/SQLite 数据默认为 null，无迁移；本地 SDK 运行、工具审批/核对和 Profile 保持既有语义，远端会话明确拒绝本地执行和模型/工作区/上下文配置。旧 Invocation 查询、工作流与资源所有权保持兼容，目录默认空；底层 Invocation HTTP 协议继续复用，新增 decision/reconcile 路由按能力声明使用。

验收证据：

- Release 全解构建 0 warning、0 error；前端类型检查与生产构建通过。CoreContracts 全量通过，覆盖阶段 1～8 的适用保证、本地会话/审批/核对/工作区/Profile、三种账本存储、崩溃恢复、旧 Invocation 与工作流。
- 新增 `RemoteAgentContracts` 在内存、JSON、SQLite 同组验证：零模型创建；受理后丢响应；临时查不到；重新构造客户端/存储后只查询；阻止未知时新派发；目标版本/身份冲突；无查询能力时无查询外联；本地证据与重复/冲突决定；远端暂停、审批、核对、取消和原 Run 继续；逐调用账本去重；派发前意图保存失败零副作用，以及响应后会话保存失败只查询恢复、不再次派发。
- `remote_agents_smoke.py` 启动实际零模型 Server 与独立 HTTP 远端夹具，对 JSON/SQLite 分别验证：远端受理后主动断连接、连续两次临时 404、强杀本地 Server、重启后重复原 ID/查询恢复完成，远端普通派发和外部副作用各 1 次；多轮沿用远端会话键；三次重复查询后用量仍为 1 调用、输入 11/输出 4；未知远端用量账本为空且未知运行数为 1；凭据/私有 JSON canary 不在公开快照。审批→暂停→继续、核对、取消、重复决定、冲突决定和不支持的恢复 API 均通过。
- 实际浏览器操作（本地生产 Web/Server、零模型目录）通过：选择远端 Agent，用 Tab 到发送按钮并 Enter 创建/发送，显示远端答复与报告用量；未知结果禁用新派发；保存外部依据后显示已核实答复；审批进入暂停、继续原运行；转交远端核对；远端取消；无查询/恢复能力按钮禁用且有解释。慢查询期间切换会话，迟到答复未污染新会话。最终人工结案页面复核显示“人工核对已完成 · 用量未知”，保留依据、说明远端最后回执仍未知，并禁用该操作的再次查询。检查实际按钮边框为 0px，并检查窄窗口布局及无前端控制台错误。
- 浏览器连接曾在创建/重载时超时，恢复同一标签页后完成全部验收，未以工具失败代替产品通过。HTTP 验收发现重复审批查询增加修订、导致后续恢复冲突的问题，已改为复用已确认决定和跳过未变化快照写入，并补充修订不变断言后通过。
- 既有 JSON/SQLite 独立账本 HTTP 回归通过，包含普通/摘要、取消、强杀、重启去重及删除后保留事实；阶段 8 的本地 OTLP 三信号、脱敏、采样独立、故障有界与关闭刷新回归通过。

本轮命令：

```powershell
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath="$PWD/.artifacts-agent/stage9/"
dotnet .artifacts-agent/stage9/CoreContracts.dll
dotnet .artifacts-agent/stage9/CoreContracts.dll --remote-only
python tests/ServerSmoke/remote_agents_smoke.py --server .artifacts-agent/stage9/MinGo.Agents.Server.dll
python tests/ServerSmoke/remote_agents_smoke.py --server .artifacts-agent/stage9/MinGo.Agents.Server.dll --hold
python tests/ServerSmoke/ledger_smoke.py --server .artifacts-agent/stage9/MinGo.Agents.Server.dll
python tests/ServerSmoke/telemetry_smoke.py --probe .artifacts-agent/stage9/CoreContracts.dll --server .artifacts-agent/stage9/MinGo.Agents.Server.dll
npm --prefix src/Application/Web run build
git diff --check
```

配置、SDK/API、远端协议和恢复边界见 [完整远端 Agent 会话](remote-agents.md)。限制：本轮验证协议夹具，未联调真实远端产品；远端必须实现现有 Invocation 协议或提供适配，任意模型/MCP URL 不自动适用。本地 MinGo Server 本轮作为完整远端协议的消费端，未额外发布通用远端服务端；无远端 SSE、附件或本地内部工具拦截保证。未知状态的人工结案不是远端取消，也不承诺任意远端 exactly-once。阶段结论：**阶段 9 已实施并验收**。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 单独实施阶段 9。确认阶段 3、4、5 已验收，在现有 Invocation 上接入完整远端 Agent 目录、无本地模型会话和 Web 恢复操作。以受理后丢响应为主样本验证稳定身份、能力声明、只查询不重派、人工核对和用量未知语义，按本文规则回填验收。
```

## 阶段 10 · 高级编排与任务语义

目的：从手工确定的工作流扩展为可插拔计划与路由，同时区分“模型结束回答”和“任务完成”。

交付：

- 在现有 WorkflowRunner 上增加委派门面、可插拔计划提供者和主管路由策略；接入按身份选择的本地/远端 Agent，不增加第二套 Agent Loop。
- 首次采用的计划与路由决策冻结并持久化，恢复不重新规划已执行步骤；增加总调用预算、步骤核对依据与可恢复状态。
- 定义任务结果：完成、等待用户、等待外部、受阻等；完成至少引用与本任务相关的执行证据或可检查交付物。单次成功工具观察只是最低校验，不能证明任意用户目标已完成。
- 设置/运行详情展示实际计划、参与者、步骤、证据和可用操作；保留已有 JSON 工作流入口。业务完成条件由任务策略提供。

验收：

- [x] 依赖环、未知 Agent 和超预算在相应调用前拒绝；计划、委派与主管路由各有可重复样本。
- [x] 中途暂停/重启后复用已保存计划、选择和输出；完成步骤不重跑，参与者未知结果只查询或核对。
- [x] 需要补信息、外部任务未完及只有“已完成”文本但无证据时，不标任务完成；输入/外部结果到达后可继续。
- [x] 本地参与者完成全链路；本地＋远端混合流程、取消及核对传播已验证。
- [x] 浏览器可检查步骤与证据，并操作合法恢复入口；聊天、审批、工作区、压缩与用量回归通过。

### 阶段 10 验收记录（2026-12-10）

前置复核：阶段 3 的未知工具结果门控、原 Run 核对与投影保持由 Harness 拥有；阶段 5 的 Profile、参数、指令资源与组件版本继续冻结；阶段 9 已有完整远端会话、持久 Invocation 关联、能力门控和只查询恢复。本阶段开始前按授权将全部阶段 9 变更提交为 `9b7a0a3`，随后在干净工作树实施。没有增加第二套 Agent Loop、模型客户端或计费账本。

实际交付：

- Invocation 增加可选 TaskId、任务结果和与实际 Run 关联的 tool/artifact 证据。Hosting 的本地投影只接受已开始且成功完成的持久工具事实；普通结束文本、编造工具引用和空证据完成声明不能满足默认任务策略。远端 TaskResults 能力默认关闭；启用后校验报告大小、证据归属与完成引用，工作流保留本地代理 Run 和远端原始引用的关联。
- 现有 WorkflowRunner 扩展 CreateTaskAsync、DelegateAsync、ActAsync，提供版本化计划提供者、路由和结果策略接缝；内置 manual/sequential、fixed/supervisor、task/execution/response。计划仅创建时生成，DAG、参与者和最低预算校验后保存。主管选择必须精确落在候选集合；实际输入、选择、理由、组件版本、参与者执行身份和稳定调用 ID 均先持久化再派发。
- 已保存意图重启后只查询；完成前缀不重跑、不重新规划或重新路由。等待用户、等待外部和受阻均保留独立任务状态；显式补充输入保存旧尝试再开启新调用。操作记录稳定决定 ID 与修订，重复幂等、内容冲突拒绝。审批/核对/暂停沿原 Run 转交；本地审批和核对继续使用原会话入口。
- 总取消先保存意图，未开始步骤不派发；进行中的参与者至多取消一次，丢失确认时保持等待外部，查询确认后结案。保留完成前缀与证据。MaxCalls 只限制工作流发起的 Agent 派发及恢复调用，查询、重复决定和取消不重复计数；不冒充参与者内部模型/token 总预算。
- Server 以已有本地/远端会话为参与者，发布目录、组件、任务、委派、动作 API。只读执行身份解析避免首次默认模型路由写回造成假冲突；会话改名可兼容，执行配置和路由/结果策略版本变化拒绝继续。Web 提供委派、冻结计划、参与者选择及理由、历史、证据、任务状态和合法恢复入口，保留旧 JSON 工作流并明确仅报告调用状态；复用全局无边框按钮和可访问表单。

验收证据：

- Release 全解构建 0 warning、0 error，Web 类型检查及生产构建通过；完整 CoreContracts 通过，包含三存储的阶段 3/4/5/6/9 保证和旧 Invocation/Workflow 回归。
- 新增 WorkflowTaskContracts 对内存/FileWorkflowStore 验证：非法图/参与者/最低预算零派发、计划提供者仅一次、主管选择与输出冻结、重启无需原计划提供者、组件/参与者变化拒绝、预算耗尽、等待/受阻不误判、显式输入及幂等冲突、意图提交后派发前崩溃只查询、取消丢确认及重启查询、人工核对后同 Run 恢复和副作用一次。
- workflow_tasks_smoke.py 对真实生产 Server 的 JSON/SQLite 会话分别验证本地工具前缀＋远端受理后断连、强杀重启只查询、完成前缀和远端副作用均不重复、主管路由、等待后补充输入、审批/暂停/恢复、混合流程取消及核对后后缀只执行一次。本地审批通过原会话 API 执行并传播到同一工作流 Invocation，不增加工作流派发次数。
- 使用真实阶段 9 Release 二进制创建远端待恢复运行和本地 Profile 待审批运行，切换阶段 10 后远端身份完全一致、可查询恢复，本地原 Run 审批继续完成。此项初次发现原始 IL 元数据 token 变化导致宿主回调身份误判；现仅为四个签名及解析后方法体指纹精确匹配的既有宿主/SDK 回调提供冻结别名。未知或真实变化回调仍使用原身份，组件/参数/资源等其余字段继续校验；Profile 非法配置及不兼容恢复负例回归通过。
- 真实浏览器使用生产 Web/Server 完成：键盘委派并推进、查看本地工具/远端交付证据、纯完成文本受阻、等待输入后保留历史完成、主管实际选择与理由、远端审批/暂停/核对/取消、本地审批链接回原聊天并查询传播、非法依赖拒绝且输入和旧快照保留。检查按钮边框为 0、表单布局和窄宽度无横向溢出，无控制台错误。浏览器连接曾长时间超时，重置连接后完成全部操作，没有将连接失败记为验收通过。
- 浏览器发现取消已确认后步骤结果仍显示等待的问题，已同步步骤状态与任务判定，增加断言并重新构建、重跑任务测试及浏览器复验通过。
- 既有 profiles_smoke、remote_agents_smoke、workspace_smoke、ledger_smoke 通过，覆盖配置恢复、真实工具审批、工作区 A/B/None、普通/压缩账本、取消与强杀重启去重；telemetry_smoke 三信号、脱敏、采样独立、故障有界和关闭刷新全部通过。
- ContextHttpSmoke.ps1 通过有效输入上限、自动压缩策略、空压缩拒绝、暂停排除、模型/协议恢复、工作区校验、有界工具结果读取、会话隔离及重启持久化回归。

本轮主要命令：

```powershell
dotnet build MinGo.Agents.slnx -c Release --no-restore -p:OutputPath="$PWD/.artifacts-agent/stage10/"
dotnet .artifacts-agent/stage10/CoreContracts.dll
dotnet .artifacts-agent/stage10/CoreContracts.dll --tasks-only
python tests/ServerSmoke/workflow_tasks_smoke.py --server .artifacts-agent/stage10/MinGo.Agents.Server.dll --previous-server .artifacts-agent/stage9/MinGo.Agents.Server.dll
python tests/ServerSmoke/profiles_smoke.py --server .artifacts-agent/stage10/MinGo.Agents.Server.dll
python tests/ServerSmoke/remote_agents_smoke.py --server .artifacts-agent/stage10/MinGo.Agents.Server.dll
python tests/ServerSmoke/workspace_smoke.py --server .artifacts-agent/stage10/MinGo.Agents.Server.dll
python tests/ServerSmoke/ledger_smoke.py --server .artifacts-agent/stage10/MinGo.Agents.Server.dll
python tests/ServerSmoke/telemetry_smoke.py --probe .artifacts-agent/stage10/CoreContracts.dll --server .artifacts-agent/stage10/MinGo.Agents.Server.dll
./tests/ContextHttpSmoke.ps1 -ServerDll .artifacts-agent/stage10/MinGo.Agents.Server.dll
npm --prefix src/Application/Web run build
git diff --check
```

SDK/API、报告协议和边界见[任务计划、委派与主管路由](workflow-tasks.md)。兼容：旧快照缺少 Task 沿用旧路径，无数据库迁移；未启用 TaskResults 的远端目录保持原身份。工作流沿用内存/文件存储、单宿主写入约定，参与会话和账本仍覆盖内存/JSON/SQLite。业务完成条件由宿主版本化策略负责，成功工具观察仅是最低证据要求。没有长期自主调度、分布式执行或任意外部服务 exactly-once 保证；远端验收使用独立 HTTP 协议夹具，尚未联调真实远端产品。阶段结论：**阶段 10 已实施并验收**。

启动提示词：

```text
按 docs/capability-gap-implementation-plan.md 单独实施阶段 10。确认阶段 3、5 已验收，远端部分另检查阶段 9。在现有 WorkflowRunner 上补齐委派、计划提供者、主管路由、任务结果与证据语义及应用详情。验证计划冻结、重启不重跑、等待/受阻不误判完成及混合参与者恢复，按本文规则记录各部分验收。
```

## 验收记录格式

实施时在对应阶段下追加以下记录，并更新总表状态：

```text
实施日期：
前置阶段与当前实现复核：
实际交付（SDK/API/存储/Web）：
历史数据、旧检查点与配置兼容行为：
验收清单及命令/观察结果：
未执行项、失败项与剩余限制：
阶段结论：待实施 / 进行中 / 部分完成 / 已验收
```

完成口径：10 类差距都有对应阶段，只有本阶段必需清单及共同适用检查全部通过才标“已验收”。不通过简单条目数推导整体完成百分比。

## 暂不纳入

长期自主目标管理、follow-up 队列/撤回、Skills/模板自动发现、会话树/fork、任意扩展动态安装、项目信任记录、多租户、分布式协调和 OS 沙箱均不属于本计划。阶段 10 只交付明确任务结果与证据接缝，不扩大为完整长期任务系统。已有摘要压缩、PWA、主题、MCP 多服务器等能力按原计划维护，不重新实施。
