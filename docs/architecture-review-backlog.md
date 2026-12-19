# 架构评审改进任务列表

日期：2026-12-16 创建，2026-12-17 起改为单会话逐项推进。来源：一次只读架构评审（对照 Microsoft Agent Framework / Microsoft.Extensions.AI / Semantic Kernel）。

执行方式：单会话串行推进，一次一项，不再使用 Orca 编排任务（编排 Run 与 17 个任务已于 2026-12-17 移除）。基线：`master`（2026-12-17 已合并至 `f681dec`：第三方技能目录与 Registry 管理）。本文件是唯一任务列表，完成一项即勾选并回填证据。

约定：与[底层扩展能力改造计划](extension-roadmap.md)一致——状态字符串、公开事件名与错误文案在改造期间禁止顺手修改，它们被契约测试与 Server 断言文本耦合。

## 一 · 总览

| 编号 | 改进项 | 优先级 | 规模 | 状态 |
| --- | --- | --- | --- | --- |
| AR-12 | 补全依赖守护断言 | P0 | 极小 | ✅ 已完成 |
| AR-13 | 修正 README 漂移 | P0 | 极小 | ✅ 已完成 |
| AR-14 | 修复测试工程边界 | P0 | 小 | ✅ 已完成 |
| AR-03 | `AgentApi` 按端点域拆分 | P1 | 小-中 | ✅ 已完成 |
| AR-04 | `ProviderSettings` 按域拆分 | P1 | 小-中 | ✅ 已完成 |
| AR-01 | `RunExecution.ExecuteAsync` 拆分 | P1 | 中 | ✅ 已完成 |
| AR-02 | `AgentRuntime` 按领域分型 | P1 | 中 | ✅ 已完成 |
| AR-15 | 统一契约语义（LSP/ISP） | P1 | 小-中 | ✅ 已完成 |
| AR-05 | 供应商能力声明化 | P2 | 小-中 | ✅ 已完成 |
| AR-08 | 供应商注册表注入化 | P2 | 小 | ✅ 已完成 |
| AR-06 | 工具语义元数据化 | P2 | 小 | ✅ 已完成 |
| AR-07 | 组合指纹配置化 | P2 | 小 | ✅ 已完成 |
| AR-09 | 静态状态收敛 | P2 | 小 | ✅ 已完成 |
| AR-10 | 运行时注册表原子改写 | P2 | 小 | ✅ 已完成 |
| AR-11 | 读时投影语义显式化 | P2 | 小 | ✅ 已完成 |
| AR-16 | AIFunction / IChatClient 双向适配 | P3 | 大 | ✅ 已完成 |
| AR-17 | 测试迁移到标准框架 | P3 | 大 | ✅ 已完成 |

## 二 · 推进顺序与回归基线

串行推进，前置项完成后再动依赖项：

```
AR-12 → AR-13 → AR-14
AR-01 → AR-02
AR-03 → AR-04
AR-15 → AR-16
AR-05 → AR-08 → AR-09
AR-06 → AR-07 → AR-10 → AR-11 → AR-17
```

每项完成后的回归基线：

```powershell
dotnet build MinGo.Agents.slnx -c Release            # 目标：0 警告 0 错误
dotnet run --project tests/CoreContracts -c Release   # 契约套件
python tests/ServerSmoke/smoke.py                    # HTTP/SSE 冒烟
python tests/ProfileCompatibility/verify.py          # 预设兼容
```

`tests/CoreContracts` 支持按子命令收敛范围（`--tasks-only`、`--profiles-only`、`--workspace-only`、`--provider-expansion-only` 等），改动范围大时先跑专项再跑全量。

## 三 · P0 护栏

### AR-12 补全依赖守护断言 ✅

现状：`tests/CoreContracts/RefactoringContracts.cs` 的 `VerifyDependencies` 只有 4 条断言，README 声明的模块规则多数未锁定；`Hosting`、`Harness`、`Harness.Sqlite` 通过传递引用隐式获得 `MinGo.Agents.Core`。

完成内容：

1. 新增 `tests/CoreContracts/DependencyGuard.cs`，用声明式矩阵锁定 13 个项目的允许与必需直接引用：Core 与 Invocation 为零依赖；Harness.Abstractions → Core；Harness → Abstractions + Core；Harness.Sqlite → Abstractions + Core；Skills → Abstractions；Hosting → Harness + Abstractions + Invocation + Core；Orchestration → Invocation；Providers / Providers.ExtensionsAI / Tools → Core；Server → Hosting + Skills + Providers + Tools + Harness.Sqlite + Orchestration；Embedded → Hosting + Providers + Skills。
2. 守护三类越界：未列入矩阵的引用、必需引用缺失、SDK 层依赖 `src/Application`。
3. 运行时一致性：程序集实际引用的每个 MinGo 程序集必须在 csproj 中直接声明，不允许靠传递引用隐式获得。
4. 顺带修复隐式传递依赖：`Harness`、`Harness.Sqlite`、`Hosting` 显式声明 `Core`（`Hosting` 另声明 `Harness.Abstractions`）；测试工程显式声明 `Harness` 与 `Harness.Abstractions`。
5. `RefactoringContracts.VerifyDependencies` 改为调用守护，并保留契约同层校验。

证据：

- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，输出 `Dependency guard: 13 layering rules and runtime references verified.`。
- 反向验证：临时给 `Harness` 加 `Orchestration` 引用后守护失败并报 `MinGo.Agents.Harness references MinGo.Agents.Orchestration, which is not an allowed dependency.`（退出码 -532462766），撤回后复测通过。
- 守护首次运行时即发现 `Embedded` 未声明新增的 `Skills` 依赖，矩阵按 `master` 实际边补齐。

### AR-13 修正 README 漂移 ✅

完成内容（基线已合并主线 `f681dec`，含第三方技能目录与 Registry 管理）：

| 编号 | 漂移 | 处理 |
| --- | --- | --- |
| D1 | 默认会话目录 | ✅ 主线已修复（README 现写 `data/harness-sessions`） |
| D2 | 前端反馈脚本写成 `feedback.js` | 改为 `src/Application/Web/src/feedback.ts`（README:118） |
| D3 | HTTP API 表遗漏端点 | 重写为五组表：设置与提供商、模型与会话、执行/上下文与交互、技能与注册表、工作流/远端 Agent 与用量；共 95 个端点行，逐条对照 `src/Application/Server` 下全部 `Map*` 调用（97 个映射，其余 2 个为 `/settings` 与 `/settings.html` 重定向），覆盖主线新增的 `SkillApi`、`SkillManagementApi`、`RegistryApi`、`RegistryPackages` 端点 |
| D4 | 预设工具表漏 `request_user_input` | ✅ 主线已修复 |
| D5 | 默认审批范围描述窄于代码 | 改为：托管 MCP 工具、`workspace_command` 始终需要审批，`Agent:Approval:RequireWorkspaceEdit=false` 仅关闭 `workspace_edit` 的默认审批（对照 `Program.cs:113-114` 与 `AgentOptions.cs:48`） |
| D6 | `docs/core-refactoring.md` 依赖图缺边 | 按 `master` 当前直接引用重画：补 `Providers.ExtensionsAI → Core`、`Skills → Harness.Abstractions`、`Server/Embedded → Skills`，以及 AR-12 显式化的 `Harness → Core`、`Hosting → Core/Harness.Abstractions`、`Harness.Sqlite → Core`；并注明由 `DependencyGuard` 守护 |

证据：`git diff --stat` 只改 `README.md`（+111/-）与 `docs/core-refactoring.md`；构建保持 0 警告 0 错误。

约束：只改文档；每个端点以源码路由为准，不臆造。

### AR-14 修复测试工程边界 ✅

完成内容：

1. `tests/CoreContracts/CoreContracts.csproj` 删除 3 个指向 `src/Application/Server` 的 `<Compile Include>`（ServerTelemetry、UsageRate、ApplicationHarnesses），改为 `<ProjectReference>` 引用 `MinGo.Agents.Server`（与 `tests/RegistryContracts` 既有模式一致）；Server 侧用 `<InternalsVisibleTo Include="CoreContracts" />` 提供内部访问。
2. 引用 Server 后 `MinGo.Agents.Server.dll` 进入测试输出，AR-12 的运行时引用守护因此覆盖 Server：按实际引用在 Server.csproj 补声明 `Core`、`Harness`、`Harness.Abstractions`、`Invocation`，并同步扩展 `DependencyGuard` 的 Server 规则；`docs/core-refactoring.md` 依赖图同步补这 4 条边。
3. 中文文案断言改为结构化断言：`AgentEvent` 增加可选 `Code` 属性，`RunHost` 为容量不足错误写入 `provider_capacity` / `global_capacity`；测试改为断言 `providerError.Code == "provider_capacity"` 与 `globalError.Code == "global_capacity"`（原为 `Text.Contains("模型提供商")` / `StartsWith("服务正在处理")`）。README 事件说明同步补充 `code`。
4. 测试用自身类型定位程序集（`typeof(RefactoringContracts).Assembly.Location`），消除与 Server 全局 `Program` 类型的名字冲突（原 `typeof(Program)` 触发 CS0436 警告）。
5. IL 指纹耦合：移除源码直编译后，Server 回调指纹只在其自身程序集计算，不再随测试编译方式变化；`tests/CoreContracts/Program.cs` 的 `--callback-identities` 诊断分支随 AR-07 配置化一并移除。

证据：

- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，依赖守护 13 条规则与运行时引用通过，Hosting 容量断言通过。
- `dotnet run --project tests/RegistryContracts -c Release` → 退出码 0（`Registry contracts passed.`）。
- `tests/` 下所有 csproj 已无 `Compile Include`。

## 四 · P1 拆巨石

### AR-01 `RunExecution.ExecuteAsync` 拆分 ✅

现状：`src/Sdk/Harness/RunExecution.cs` 原单方法约 455 行（文件 470 行），承载 16 个局部变量、本地函数 `StampCall`/`StampTool`、`SaveRunAsync`、`SaveProgressAsync`，内嵌恢复校验、组合哈希、准入、压缩触发、阶段循环、暂停状态映射与清理。

完成内容（新增类型置于 `src/Sdk/Harness/`，命名空间 `MinGo.Agents.Harness` 不变）：

| 文件 | 行数 | 职责 |
| --- | --- | --- |
| `RunState.cs` | 38 | 显式化单次执行的共享可变状态（session、run、previous、committedRevision、准入、阶段、模型调用、历史、流式标志、循环引用） |
| `RunJournal.cs` | 48 | `SaveRunAsync` / `SaveProgressAsync` / `StampCall` / `StampTool` 与计价 |
| `RunStatusTransitions.cs` | 50 | 纯函数：循环事件 → 结果枚举、`ForPause`（预算暂停 / 审批 / 结构化提问 → 状态、ApprovalId、PauseReason、HumanInteraction、Continuation）、上下文超限失败码、清理期状态 |
| `RunResumeValidator.cs` | 132 | 会话加载前置校验、恢复/决策校验、组合哈希重算与 legacy 哈希、冻结工具身份检查 |
| `CompressionTrigger.cs` | 42 | 运行前压缩判定与事件、失败时移除未开始 Run 并重抛 |
| `StageExecutor.cs` | 166 | 单阶段执行：循环构造、工具过滤、事件投影、停止迁移、阶段完成 |

`RunExecution.cs` 现为 250 行，其中 `ExecuteAsync` 收缩为 60 行骨架（准备 → 压缩 → 运行事件 → 阶段循环 → 完成保存 → `finally` 清理）；`PrepareRunAsync` 承接原 123-265 行的准备逻辑，`CompleteAsync` 承接 `finally` 清理与中断保存，`ExpandSkillResources` 承接技能资源工具展开。

实现说明与取舍：

- 循环事件到状态的映射以事件类型（`run_paused` / `interaction_required` / `approval_required` / `reconciliation_required` / `context_limit`）为输入，因为 `ExecuteAsync` 在拿到 `AgentLoopResult` 之前就需要决定暂停与交互；纯单测覆盖全部事件类型、三种暂停迁移、上下文失败码与清理期状态。
- `RunStatusTransitions.ForPause` 同时返回 `Continuation`，避免调用方重算 `budgetPaused ? snapshot.Progress : snapshot.Continuation`。
- 检查点调用点与顺序保持逐点一致；检查点、保存、状态字符串与错误文案未改动。
- `MinGo.Agents.Harness.csproj` 增加 `<InternalsVisibleTo Include="CoreContracts" />`，用于运行内部纯函数单测（AR-09 收窄可见性时复核）。

证据：

- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0；新增 `Run transitions: loop outcomes, pause transitions, context-limit and cleanup statuses passed.`；审批、暂停、恢复、中断、对账（memory/json/sqlite）与技能用例均通过。
- `python tests/ServerSmoke/smoke.py` → 退出码 0（Server JSON/SQLite 与 Embedded）。
- `python tests/ServerSmoke/interaction_smoke.py`、`python tests/ServerSmoke/skills_smoke.py` → 退出码 0。
- `reconciliation_smoke.py` 需 `--server` 参数，未单独运行；对应行为由 CoreContracts 的 memory/json/sqlite 对账用例覆盖。

遗留观察：`tests/ProfileCompatibility` 不在 `MinGo.Agents.slnx` 中，且当前无法编译（`Program.cs` 缺少 `ModelRequest`/`AgentMessage` 引用），属本次改造前的状态，待后续单独处理。

### AR-02 `AgentRuntime` 按领域分型 ✅

完成内容：

1. 取消 partial：原 6 个 partial 文件（AgentRuntime、HarnessProfiles 中的 AgentRuntime 段、SessionContext、SessionInteractions、SessionReconciliation、SessionWorkspace）收敛为单一 `AgentRuntime` facade（`AgentRuntime.cs`，291 行）+ 5 个组合服务：

| 文件 | 行数 | 职责 |
| --- | --- | --- |
| `AgentSessionDirectory.cs` | 66 | ListAsync / GetAsync / CreateAsync / DeleteAsync / RenameAsync |
| `AgentSessionConfiguration.cs` | 114 | ConfigureContextAsync / ConfigureContextWindowAsync / ConfigureModelAsync 系列 / ConfigureAutoContextAsync / ConfigureWorkspaceAsync |
| `AgentContextService.cs` | 51 | GetContextAsync / CompressContextAsync |
| `AgentInteractionService.cs` | 110 | AcceptInteractionAsync / CancelInteractionAsync / CancelPausedSkillAsync |
| `AgentReconciliationService.cs` | 103 | GetRecoveryAsync / ReconcileAsync |

2. 共享变更入口 `MutateSessionAsync(id, expectedRevision, Func<AgentSession, AgentSession>, ct)`：统一租约、本地会话校验、阻塞检查、修订校验与提交，替换配置上下文、配置模型、自动上下文、工作区、重命名 5 处模板。`RenameAsync` 因此补齐运行中守卫与远端会话守卫（原实现缺失）；无变更时以 `ReferenceEquals` 跳过提交。交互/核对/取消保持各自的租约与校验流程（作用于阻塞中或暂停中的运行，空闲守卫不适用）。
3. 统一解析链 `ResolveSessionExecution(session)`：返回生效运行时、模型、提供方注册与工具表，用于 `GetExecutionIdentityAsync` 与 `ValidateAttachmentsAsync`；配置路径保留各自面向用户的 `ArgumentException` 文案（异常契约不同）。
4. `RunHost` 提取 `Configure(id, action)` 合并 7 处重复的加锁转发，保留全部 `ConfigureModelAsync` 重载以兼容既有调用方。
5. 新增 `tests/CoreContracts/SessionMutationContracts.cs`：重命名裁剪与修订、缺失会话、无变更不增修订、远端会话守卫、阻塞运行守卫。

证据：

- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，新增 `Session mutations: rename trim/revision, no-op configuration, remote and blocking guards passed.`。
- `python tests/ServerSmoke/smoke.py`、`interaction_smoke.py`、`skills_smoke.py` → 退出码 0（`workspace_smoke.py`、`profiles_smoke.py` 需 `--server` 参数，对应行为由 CoreContracts 的工作区与 Profile 用例覆盖）。

### AR-03 `AgentApi` 按端点域拆分 ✅

完成内容：`src/Application/Server/AgentApi.cs` 从 549 行收敛为 28 行入口，按端点域拆分：

| 文件 | 行数 | 职责 |
| --- | --- | --- |
| `AgentApi.cs` | 28 | `/api` 分组、远端会话异常过滤器、`/settings` 回环过滤器、按序调用各域映射 |
| `SettingsApi.cs` | 198 | 工具清单、工作区设置、工具配置、提供商 CRUD / 测试 / 发现 / 凭据 |
| `SessionApi.cs` | 135 | 模型与 Harness 目录、会话列表/读取/创建/重命名/删除、模型与工作区配置 |
| `ContextApi.cs` | 51 | 上下文快照、自动压缩策略、手动压缩、预算配置 |
| `RunApi.cs` | 198 | 工具结果读取、轮次提交、审批决定、继续、恢复、核对、执行查询、SSE 事件流、纠偏与停止 |
| `ApiSupport.cs` | 15 | `PublicSession`、`Busy`、`RevisionConflict`、`WorkspaceChoices` 公共辅助 |

同时统一回环校验：`McpSettings.cs` 的内联 loopback/Origin 过滤器改为调用 `SettingsAccess.Allowed`；`SettingsAccess.Allowed` 吸收原 MCP 实现的 IPv4 映射地址归一、带括号 IPv6 主机与大小写不敏感 `localhost` 判断。副作用：MCP 设置端点现在也拒绝 `Sec-Fetch-Site: cross-site`（更严格，与其它设置端点一致）。

证据：

- 路由矩阵对照：拆分前后从 Server 源码提取的 `Map*` 路由字面量集合均为 97 条，`Compare-Object` 无差异。
- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0。
- ServerSmoke 全部通过：`smoke.py`、`interaction_smoke.py`、`skills_smoke.py`、`skills_management_smoke.py`、`registry_smoke.py`、`multimodal_smoke.py`（以 `MINGO_MEDIA_SERVER` 指向当前构建，默认路径 `.artifacts-agent/stage710` 为旧产物）、`workspace_smoke.py --server`、`policy_smoke.py --server`、`profiles_smoke.py --server`、`reconciliation_smoke.py --server`、`workflow_tasks_smoke.py --server` → 退出码 0。

### AR-04 `ProviderSettings` 按域拆分 ✅

完成内容：

| 文件 | 行数 | 职责 |
| --- | --- | --- |
| `ProviderSettings.cs` | 191 | 门面：供应商实例加载、协议默认值（`ResolveProtocols`）、持久化与发布协调、凭据集合操作 |
| `ProviderCatalogBuilder.cs` | 99 | 校验提供商/模型配置并构建 `ModelProviderRegistration` 与 `AgentModel` 目录 |
| `ProviderModelDirectory.cs` | 117 | 已发现模型快照、刷新状态、`ViewModels` 与模型发现请求 |
| `ProviderProbe.cs` | 67 | 连接探测、推理探测与凭据校验（含 `RequestCredential`） |
| `RuntimeComposition.cs` | 52 | 从 Program.cs 装配闭包抽出的运行时装配：准入策略、用量价目校验与计价委托、审批策略、Profile 装配 |

`Program.cs` 从 175 行降到 140 行，DI 闭包收缩为 `RuntimeComposition.Build(sp, contentRoot, mcpEndpoint)` 一行；`ProviderSettings` 全部公开签名保持兼容（`Build`、`ViewModels`、`RefreshStatus`、`DiscoverAsync`、`ProbeAsync`、`ProbeInferenceAsync`、`SaveOneAsync`、`RemoveAsync`、`SaveAsync`、`SetCredentialAsync`、`Current`、`Address`、`HasCredential`、`ModelRefresh`）。

新增 `tests/CoreContracts/ServerCompositionContracts.cs`：覆盖价目校验（负值、缺失币种、同一生效时间冲突）与准入策略（全局上限与提供商上限）。

证据：

- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，输出 `Server composition: usage-rate validation and admission policy passed.`。
- `python tests/ServerSmoke/smoke.py`、`provider_expansion_smoke.py`、`ledger_smoke.py`、`profiles_smoke.py`、`skills_smoke.py` → 退出码 0。

## 五 · P1 契约语义

### AR-15 统一契约语义（LSP / ISP） ✅

完成内容：

1. **模型提供方能力声明与降级**：新增 `ModelProviderCapabilities`（`src/Sdk/Core/ModelProviderCapabilities.cs`），声明 `SupportsReasoningEffort`、`SupportsThoughtSignatureReplay`，`Adapt(ModelRequest)` 显式裁剪不支持的请求字段（只改可选字段，不改调用方对象、消息顺序、调用 ID 与其它字段）。`IModelProvider` 增加默认接口成员 `Capabilities`（默认全支持）；`PreparedModelProvider`、`HarnessPipeline.ModelPipeline`、`FilteredModelProvider` 透传 `Capabilities`。`ChatClientModelProvider` 声明两项均不支持并在入口调用 `Capabilities.Adapt(request)`：ReasoningEffort 与 ThoughtSignature 不再抛 `NotSupportedException`，改为降级；未知响应 content 仍抛 `NotSupportedException`。`ProtocolModelProvider` 保留默认全支持。
2. **响应观察去重统一**：新增 `ModelResponseObservation`，按“元数据相关更新且合并快照变化才回调”的规则统一去重；`Providers` 的 `ModelCompletion` 与 `ChatClientModelProvider` 共用同一实现（结果与原先 Protocol 路径一致，ChatClient 路径不再在每个流更新上重复回调）。
3. **路由解析默认实现**：`IModelRouteResolver.SelectRoute` 默认实现对显式协议返回 `null`（显式不支持结果）而不是抛异常；`ProtocolModelProvider` 类上保留非空 `SelectRoute` 重载，显式实现接口返回可空结果。`AgentSessionConfiguration` 处理 `null` 结果：请求了协议但解析器不支持时抛 `ArgumentException("Protocol selection is unsupported.")`；解析器缺失时的既有行为不变（仅显式 `protocol` 参数报错）。
4. **调用能力分组**：新增 `InvocationQueryCapabilities` / `InvocationControlCapabilities` / `InvocationInspectionCapabilities` 视图 record，`InvocationCapabilities` 暴露 `QueryCapabilities` / `Control` / `InspectionCapabilities`（`[JsonIgnore]`，扁平 JSON 字段集合与顺序不变，远端 Agent 身份哈希不受影响）；`InvocationClient` 的检查改为读取分组视图。明确并文档化 `Query=false` 契约：`QueryAsync` 不联系后端——有本机认领记录时返回 `pending_confirmation`，无记录时返回 `null`（现有行为，补入 XML 文档与契约测试）。

证据：

- 新增 `tests/CoreContracts/SemanticsContracts.cs`：能力默认与裁剪（单 Call 与 Calls 两种签名位置、调用方对象不变）、默认接口成员与包装透传、默认 `SelectRoute` 显式不支持返回 `null`、观察去重、能力分组映射与扁平 JSON 字段集合、盲后端 `Query=false` 的 `pending_confirmation` / `null` / `NotSupportedException` 契约。
- `ChatClientContracts` 更新：断言桥接声明能力、ReasoningEffort 与签名降级后请求仍送达客户端且调用 ID 保留（原“拒绝抛异常”改为降级）。
- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，输出 `Semantics: provider capabilities/adaptation, route default result, observation dedup, grouped capabilities and blind query contract passed.`。
- `python tests/ServerSmoke/smoke.py`、`provider_expansion_smoke.py` → 退出码 0。
- 遗留观察：`remote_agents_smoke.py` 在 `a8c644f`（AR-14 后、AR-15 前）即以同一断言（远端用量 requests=0）失败，属改造前既有问题，未纳入本次。

## 六 · P2 开闭原则与静态状态

### AR-05 供应商能力声明化 ✅

完成内容：

1. `ISupplierAdapter` / `SupplierAdapter` 增加能力声明（接口带默认实现，既有实现免改）：`DeepSeekThinking`、`PreserveChatReasoning`、`AcceptsNoneReasoningEffort`、`RequiresEndpoint`、`ValidatesExplicitEndpoint`、`RestrictsEndpointQuery`、`AllowsCustomEndpoints`、`DocumentedEfforts(model, protocol)`、`IsValidModelId(id)`、`ValidateSettings(setting)`、`ValidateProvider(provider)`。
2. 各内置适配器声明自身规则：DeepSeekSupplier（`DeepSeekThinking`、`AcceptsNoneReasoningEffort`）、DashScopeSupplier（`PreserveChatReasoning`、端点校验与查询/片段限制、自定义端点允许、`DocumentedEfforts`、`ValidateSettings` 保留“DashScope 使用基础地址与同源模型清单地址。”、`ValidateProvider` 保留“DashScope currently supports the chat protocol only.”）、OpenAiSupplier（`DocumentedEfforts`，静态方法改名为 `KnownEfforts`）、OpenCodeSupplier（`IsValidModelId` 正则）、CompatibleSupplier（`RequiresEndpoint`、`AllowsCustomEndpoints`）。
3. 通用代码不再按类型或 ID 特判：`ProviderDirectory.CreateClient` 改调 `supplier.ValidateProvider` 并读取 `supplier.DeepSeekThinking` / `supplier.PreserveChatReasoning`；`ResolveProtocols` / `ReadEfforts` 改用 `DocumentedEfforts` / `AcceptsNoneReasoningEffort`；`ProviderCatalogBuilder` 的认证方式、端点、自定义端点、模型 ID 校验全部改读适配器声明（认证方式复用 `Definition.AuthenticationModes`），DashScope 专属规则由 `ValidateSettings` 承担。`ProtocolModelProvider` 去掉按 hostname（`api.openai.com` / `api.deepseek.com`）推断 `IncludeUsage` 的回退，未声明时默认不包含（经 `ProviderSettings` 构建的路径由 `IncludeChatUsage` 显式设置，行为不变）。
4. `ProviderCatalogBuilder.Build` 的凭据参数类型改为 `ICredentialResolver`，降低对 Server 具体类的依赖并便于适配器契约测试。

证据：

- 新增 `tests/CoreContracts/SupplierContracts.cs`：断言内置适配器能力声明与文档化 effort 列表、DashScope 校验消息、以及一个测试用适配器（`LoopbackSupplier`）无需修改通用工厂即可经 `SupplierRegistry` 注册、经 `ProviderCatalogBuilder` 构建目录、经 `ProviderDirectory.CreateAuthenticated` 绑定路由并完成推理调用与发现。
- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，输出 `Suppliers: capability declarations, adapter-owned validation and custom adapter registration/build/discovery passed.`。
- `python tests/ServerSmoke/smoke.py`、`provider_expansion_smoke.py --server <dll>` → 退出码 0（含 DashScope 区域、分页、推理强度编码与私有 reasoning 重放用例）。

### AR-08 供应商注册表注入化 ✅

完成内容：

1. 删除 `ProviderDirectory.Suppliers` 静态单例注册表，改为 `ProviderDirectory.DefaultAdapters()` 工厂方法，每次调用返回全新适配器实例；`Program.cs` 用该工厂逐个注册 DI 适配器，`SupplierRegistry` 仍由 DI 按构建期实例组装。
2. 删除所有依赖静态注册表的便捷静态入口（`ListTypes`、`Protocols` 两个重载、`Address`、`Inference`、`DiscoverAsync(provider…)`、`DiscoverAuthenticatedAsync(provider…)`、`ResolveProtocols(kind…)`、`Create(provider…)`、`CreateAuthenticated(provider…)`）；保留按显式 `ISupplierAdapter` 操作的入口，`Create` 改为必须传入 `SupplierRegistry`。
3. `ModelCapacityCatalog.Apply` 改为 `Apply(ISupplierAdapter? supplier, ProviderSetting provider, ModelSetting model)`：由调用方从注入的注册表解析适配器后显式传入（不引入注册表反向回查）；同时把原先 `supplier is not DashScopeSupplier` 的信任判断下沉为适配器能力 `UsesCapacityCatalog(provider)`（DashScope 覆盖为默认地址或未显式覆盖时信任），移除最后一处供应商标识类型测试。
4. 更新服务端调用点：`ProviderCatalogBuilder`、`ProviderModelDirectory.ViewModels`、`ProviderSettings.ResolveProtocols` 显式传入解析出的适配器；测试 `ProviderExpansionContracts` 自建 `SupplierRegistry(DefaultAdapters())` 并传入 `Create`/`Apply`。

证据：

- 源码中已无 `ProviderDirectory.Suppliers` 或 `ModelCapacityCatalog.Apply(provider, model)` 双参静态回查调用点（全仓检索确认）。
- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0（供应商目录、容量目录、凭据作用域、自定义适配器用例均通过）。
- `python tests/ServerSmoke/smoke.py`、`provider_expansion_smoke.py --server <dll>` → 退出码 0。

### AR-06 工具语义元数据化 ✅

完成内容：

1. 新增 `ToolKind`（`Standard` / `AskUser` / `ResultReference`）与 `ToolSemantics` 声明，挂在 `AgentTool.Semantics`（默认 `ToolSemantics.Standard`）；`AskUser` 语义携带 `ParseQuestions` / `AnswerQuestions` 回调与 `InvalidArgumentsResult` 文案。`UserInput.Tool` 声明 `AskUser` 及其解析、回答渲染与失败文案；`ToolResultReader.Create` 返回的工具声明 `ResultReference`。
2. `AgentLoop` 不再识别委托或内嵌用户输入解析：
   - 恢复参数校验（原 `target.Execute != UserInput.Tool.Execute`）改为 `target.Semantics.Kind != ToolKind.AskUser`。
   - 提问工具判定与非法参数失败文案改为读取 `candidate.Semantics.Kind`、`ParseQuestions` 与 `InvalidArgumentsResult`；回答渲染改为调用 `AnswerQuestions`（循环内不再引用 `UserInput.Parse` / `UserInput.Tool`）。
   - 工具结果读取器的注入按名称保留原冲突提示，并新增语义保留校验（宿主不得自行声明 `ResultReference` 工具）；长结果可用性判断改为按 `ToolSemantics.Kind` 查找读取器并排除结果引用类工具产生的工具消息。
3. `RunResumeValidator.ValidateToolIdentity` 的提问工具检查改为语义类型判断（`ToolKind.AskUser`）。
4. 说明：`ContextProjector` 与 `ToolResultReader` 内的结果读取器名称判断仍以 `ToolResultReader.Name` 常量表示（依赖模型请求仅含 `AgentToolDefinition`，未携带运行时语义）；Harness 的 `RunStatusTransitions.ForPause` 仍以 `UserInput.Parse` 构造人工交互中的问题结构。

证据：

- 新增 `tests/CoreContracts/ToolSemanticsContracts.cs`：断言内置工具语义声明；用与 `UserInput.Tool` 委托不同、名称任意的自定义 `AskUser` 工具验证暂停、恢复回答渲染（`custom:hello`）与自定义失败文案；验证语义声明的 `ResultReference` 工具被循环按保留语义拒绝。
- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，输出 `Tool semantics: declared kinds, custom AskUser pause/answer/validation and reserved ResultReference passed.`。
- `python tests/ServerSmoke/smoke.py`、`interaction_smoke.py`、`skills_smoke.py` → 退出码 0。

### AR-07 组合指纹配置化 ✅

完成内容：

1. **声明式身份**：`HarnessCallbackIdentity` 改为声明式组件身份——`Describe(HarnessComponent?)` 返回 `ID@版本:语义哈希`（语义哈希覆盖组件 `Id`、`Version`、`Before`/`After` 排序语义），删除基于 IL 字节的 `Fingerprint`/`Describe(MethodInfo)`/别名 `Apply`；`HarnessComposition.Describe(Delegate?)`（IL 哈希）删除。未声明组件的宿主回调使用稳定占位身份 `undeclared:<委托类型>`（区分“有回调/无回调”，不依赖方法名或 IL）。
2. **宿主回调组件声明**：`HarnessOptions` 用 `RequiresApprovalComponent`、`GeneralToolsComponent`、`WorkspaceToolsComponent`、`AllowSkillComponent` 取代 `CallbackIdentityAliases`；`HarnessBuilder` 新增 `AddGeneralTools(HarnessComponent, …)` 与 `RequireApproval(HarnessComponent, …)` 重载，默认重载按序号生成稳定组件 ID（`general-tools:{n}` / `approval:{n}`，版本 `"1"`）；遗留 `UseRun/UseModel/UseTool` 的组件版本改为声明式 `"1"`（不再由 IL 推导）。`Build` 中宿主回调用组件声明并计算组合（多个来源按 ID/版本语义哈希合并），`GeneralTools`/`RequiresApproval` 的 SDK 组合回调不再参与指纹。
3. **恢复校验**：`RunResumeValidator.CompositionHash` 的 `Workspace`/`General`/`Approval`/`Policy` 全部改用 `HarnessCallbackIdentity.Describe(callback, component)`；硬编码的 stage-4 审批标识保留为兼容回退并标注失效期限（目标 2027-06-30，随下一组合 schema 版本移除）。
4. **解除 IL 耦合**：删除 `src/Application/Server/ApplicationCompositionIdentity.cs`；`RuntimeComposition` 改为显式声明组件（`server.mcp.general-tools`、`server.approval-policy`、`server.workspace-tools`，版本 `"1"`）；删除 `tests/CoreContracts/Program.cs` 的 `--callback-identities` 诊断分支，`docs/skills-c-verification.md` 中对应条目标注为已移除的历史记录。

证据：

- 新增 `tests/CoreContracts/CompositionIdentityContracts.cs`：断言声明式身份确定性及对 ID/版本/排序语义的敏感性；未声明回调在不同方法/委托下身份一致且区分有无；恢复暂停运行时，更换回调方法（模拟重命名）但保持同一组件身份可继续完成，仅提升组件版本则拒绝恢复（`InvalidOperationException`）。
- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，输出 `Composition identity: declarative ID/version/semantic hash, rename stability and versioned resume passed.`（含 CompositionContracts 恢复用例）。
- `python tests/ServerSmoke/smoke.py`、`interaction_smoke.py`、`skills_smoke.py`、`profiles_smoke.py --server <dll>` → 退出码 0。

### AR-09 静态状态收敛 ✅

完成内容：

1. **文件存储锁实例化**：删除 `FileSessionStore`、`FileModelCallStore`、`FileWorkflowStore` 的静态 `Gates` 字典。三个存储改为实例级 `SemaphoreSlim`，并提供可选构造参数 `SemaphoreSlim? gate = null`，需要跨存储实例串行提交的调用方（以及并发契约测试）显式共享同一个 gate；类型文档写明单宿主进程内单目录独占、未共享 gate 的其它实例或跨进程不协调。`ModelCallLedgerContracts` 与 `Program.cs` 的 JSON 会话契约改为每目录共享一个门对象。
2. **组合默认值显式化**：删除 `HarnessComposition.Empty` 静态默认与 `AgentRuntime` 可静默落空的 `Composition` 初始化器。`AgentRuntime` 构造改为 `internal` 并要求传入 `HarnessComposition`；新增公开工厂 `AgentRuntime.CreateDirect(...)` 传达“显式空组合、无中间件/策略流水线”的语义；`HarnessBuilder.Build` 通过构造函数传入组合。`examples/Embedded` 与契约测试中直接构造改用 `AgentRuntime.CreateDirect`。
3. **收窄 InternalsVisibleTo**：
   - `AgentMessage.ToolCalls` 由 `internal` 提升为公开既有属性（补充文档），删除 `MinGo.Agents.Core.csproj` 对 Providers 的 `InternalsVisibleTo`。
   - 删除 `MinGo.Agents.Harness.csproj` 对 Hosting 的 `InternalsVisibleTo`；将 Hosting 实际消费的成员提升为公开契约：`AgentRuntime.ListSkills`、`AgentRuntime.RunTurnAsync`、`AgentRuntime.InvokeAsync`、`HarnessRunRequest.TurnExecutionId` 以及 `SkillAccessException`、`DuplicateTurnException`（Hosting 需要按错误码映射）。
   - 仅保留测试项目 `CoreContracts` 对 Harness 的可见性（用于内部 `RunStatusTransitions` 与 `TurnAdmission` 契约测试），并在 csproj 注释说明用途。

证据：

- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0（含并发提交、修订冲突、并发用量账本、中断恢复等并发契约）。
- `dotnet run --project tests/RegistryContracts -c Release` → 退出码 0。
- `python tests/ServerSmoke/smoke.py`、`interaction_smoke.py`、`skills_smoke.py` → 退出码 0。
- 生产项目 csproj 中已无跨生产程序集的 `InternalsVisibleTo`。

### AR-10 运行时注册表原子改写 ✅

完成内容：

1. **不可变快照**：`RuntimeRegistrations` 改为 `RuntimeRegistrationSnapshot`（`Catalog` + `Tools` + `Plans`）单一不可变快照；`Tools`/`Plans` 使用 `ReadOnlyDictionary` 冻结（保留插入顺序），`Catalog` 本身按不可变对象处理。每次读取获取一致的快照引用（`Volatile.Read`）。
2. **单一替换路径**：新增 `Replace(RuntimeRegistrationSnapshot)` 作为唯一写入入口（`Volatile.Write`）；`AddPlan`/`AddPlans` 在同一把 `Gate` 锁内基于当前快照重建 `Plans` 字典并一次替换，校验失败不改动状态。
3. **共享锁与跨运行时原子提交**：`HarnessBuilder.BuildCore` 将根运行时的 `Gate` 传入所有 profile 子运行时（`RuntimeRegistrations` 共享 gate）。`SetTools` 在锁内先计算并校验根与全部 profile 运行时的下一快照（冲突在提交前抛出），再统一替换；`SetModelCatalog` 同样在锁内统一替换全部运行时。`ListTools` 在锁内捕获根与 profile 工具快照，`ListTools` 调用 `GeneralTools` 回调在锁外执行。
4. **profile 运行时快照**：`profileRuntimes` 由可变 `Dictionary` 改为 `ReadOnlyDictionary` 快照，`AttachProfiles` 在锁内先校验并注册计划，再发布新的 profile 快照；`ForPlan`/`ProfileRuntimes` 读取原子快照。

证据：

- 新增 `tests/CoreContracts/RuntimeRegistrationContracts.cs`：
  - 32 并发任务在同一屏障释放后调用 `Registrations.AddPlan`，20 轮校验所有预设全部保留且顺序稳定。
  - profile 运行时（含 profile 专属工具）上并发执行 24×5 次 `SetTools`、8 次 `AddPlan` 与 8 次 `SetModelCatalog`，并并发读取 `ListTools`：读线程从未观察到混合工具集；最终根运行时与 profile 运行时的工具目录及模型目录一致，且并发的预设与目录更新全部保留（12 轮）。
- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，输出 `Runtime registrations: immutable snapshots, atomic replacement and concurrent plan/tool/catalog updates passed.`。
- `python tests/ServerSmoke/smoke.py`、`profiles_smoke.py --server <dll>` → 退出码 0。

### AR-11 读时投影语义显式化 ✅

选项：**(b) 保持投影，但明确标注"派生状态、不持久"**。不把 `GetAsync`/`ListAsync` 改为写入路径，保持读取无副作用、不额外占用会话修订 CAS；派生状态在后续变更提交时落盘。

完成内容：

1. **契约注释**：
   - `RunRecovery` 类与 `RecoverInterrupted` 增加 XML 契约说明：纯派生函数、不写存储；`GetAsync`/`ListAsync` 只对空闲本地会话的内存副本应用；投影出的 paused/interrupted/needs_reconciliation、工具 unknown 与派生修订均为"派生状态、不持久"，存储保留原始状态与修订直至变更操作提交；派生修订对给定持久运行确定，是恢复/决定/核对校验使用的值；远端运行与进程内执行中的运行原样返回；无 `Continuation` 的 `interrupted` 投影 `EndedAt` 为读取观察时刻，不是持久崩溃时间；对其自身输出幂等。
   - `AgentSessionDirectory`、`AgentRuntime.ListAsync`/`GetAsync`（公开 XML 文档）标注读时投影不持久。
   - `ISessionStore.ListAsync`/`GetAsync` 标注返回原始持久快照，不应用运行中断恢复投影。
2. **契约文档**：`docs/harness-execution-policies.md` 新增"中断恢复读投影"小节，说明各状态投影规则、派生修订、幂等性、远端/活跃运行边界与 `EndedAt` 语义；`README.md` 运行记录条目补充读时派生投影与落盘时机说明及文档链接。
3. **契约用例**：`tests/CoreContracts/Program.cs` 的 `InterruptedAndUnknownRecovery`（内存/JSON/SQLite 三存储同组）新增断言：派生修订符合预期（`interrupted` 不变，`needs_reconciliation` 为原修订 + 2）；对投影结果再次应用 `RecoverInterrupted` 幂等；`ListAsync` 与 `GetAsync` 投影一致；读取与列表后原始存储仍为 `running`、原修订、`EndedAt` 为空，未持久化派生状态；核对与继续仍按派生修订正常提交。

证据：

- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，输出包含 `memory/JSON/SQLite: atomic commits, revision conflicts, approval and interruption recovery` 及 `Invocation (...)` 等全部契约通过。

## 七 · P3 中期

### AR-16 AIFunction / IChatClient 双向适配 ✅

完成内容：

1. **`AgentTool → AIFunction`**：`AgentToolExtensions.ToAIFunction` 返回可调用 `AIFunction`（名称/描述/克隆 JSON Schema，`AIFunctionArguments` → JSON 对象，取消透传，结果文本/JSON 归一为字符串）；`ToAIFunctionDeclaration` 返回不可执行 `AIFunctionDeclaration`。`ChatClientModelProvider` 复用该声明工厂，仍只向借入客户端暴露声明（`ChatClientContracts` 断言 `is AIFunctionDeclaration and not AIFunction` 保持通过）。
2. **`AIFunction → AgentTool`**：`AgentToolExtensions.ToAgentTool` 包装 `AIFunction` 为标准语义、修订 `"1"` 的 MinGo `AgentTool`；非对象参数拒绝，取消透传，`AIFunctionFactory` 返回的 `JsonElement` 字符串解包为纯文本，经 MinGo 运行时循环执行并保留工具调用关联。
3. **`IModelProvider → IChatClient`**：新增 `ModelProviderChatClient : IChatClient`，无状态包装任意 `IModelProvider`（可作 `ChatClientAgent` 内核）：合并 `Instructions` 与 system 消息为 `SystemPrompt`；映射 user/assistant/tool 消息、`FunctionCallContent`/`FunctionResultContent`、附件 `DataContent`、工具声明（仅 `AIFunctionDeclaration`，拒绝重复名/其他工具）、`MaxOutputTokens`、`ReasoningOptions.Effort`（`none/low/medium/high/xhigh`）；非流式与流式返回文本、函数调用、`UsageContent`、`ModelId`/`ResponseId`/`FinishReason`，`GetService` 暴露自身与 `ChatClientMetadata`。不回放 `ConversationId`/`ContinuationToken`/`TextReasoningContent`/`ThoughtSignature`，不执行工具；提供者 `onDelta` 为空时返回完整文本。文档明确：MinGo 循环拥有工具执行权时须禁用 `FunctionInvokingChatClient` 或只暴露 `AIFunctionDeclaration`。
4. **文档**：更新 `src/Sdk/Providers.ExtensionsAI/README.md` 与 `docs/provider-expansion.md`（双向适配小节及验收说明）。

证据：

- 新增 `tests/CoreContracts/ExtensionsAIBridgeContracts.cs`（并在 `--provider-expansion-only` 与主流程运行）：覆盖 `AgentTool ↔ AIFunction` 元数据、参数/空参数/取消/声明不可调用；`AIFunctionFactory` 函数经 MinGo 循环执行一次且保留 CallId；`ModelProviderChatClient` 非流式/流式文本增量、函数调用、usage（含 cache-read/reasoning）、模型/响应 ID、结束原因、系统指令合并、预算/推理档位、工具历史/错误标志/附件映射、未知 usage 不造值、流式取消、缓冲回退、拒绝非声明工具/重复工具/孤立工具消息/未知内容、`GetService` 元数据。
- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet run --project tests/CoreContracts -c Release` → 退出码 0，输出 `7D ExtensionsAI bridge: AgentTool<->AIFunction and IModelProvider->IChatClient streaming, tool history, usage, cancellation and error paths passed.`（含 7C `ChatClientContracts`）。
- `python tests/ServerSmoke/provider_expansion_smoke.py --server <Server.dll>` → 退出码 0。

### AR-17 测试迁移到标准框架 ✅

完成内容：

1. **CoreContracts 迁移 xUnit**：`tests/CoreContracts/CoreContracts.csproj` 保留 `OutputType=Exe`（供子进程探针/旧 CLI 入口）并接入 `Microsoft.NET.Test.Sdk` 18.10.1、`xunit` 2.9.3、`xunit.runner.visualstudio` 3.1.5（`GenerateProgramFile=false` 避免入口冲突，0 警告）。新增 `CoreContractTests` 36 个 `dotnet test` 测试：每个契约套件独立 Fact，三存储中断/审批恢复改为 `[Theory]` 三后端，Invocation/Workflow 等目录夹具各自创建清理；失败仅影响当前测试，可用 `--filter` 按套件/用例筛选。
2. **入口收窄与共享**：`Program.cs` 改为显式 `Main` 仅负责 `telemetry-probe`/`sqlite-crash`/`reconciliation-child`/`ledger-child` 子进程模式、旧 `--*-only` 兼容标志与遗留全量回归入口；原内联行为契约迁入 `InlineContracts`，`ContractSuites.RunAllAsync` 维持旧 `dotnet run` 顺序，`TestDoubles` 保留共享测试替身。
3. **结构化断言**：原 `Check`/`Require`/`Reject` 自研断言改为 `Xunit.Assert.True`/`Assert.Fail`（27 个契约文件），内联 AgentLoop 用例与 Web 组件/反馈用例使用 `Assert.Equal`/`Assert.Null`/`expect(...).toBe` 断言结构化结果（状态、修订、顺序、属性、事件参数），不再仅抛裸 `Exception`。
4. **CI 与 ServerSmoke 门禁**：新增 `.github/workflows/tests.yml`：构建 Release → `dotnet test tests/CoreContracts` → RegistryContracts → 构建 Web dist 夹具 → 运行 14 个离线 ServerSmoke 套件（smoke/interaction/ledger/multimodal/policy/profiles/provider_expansion/reconciliation/registry/skills_management/skills/telemetry/workflow_tasks/workspace，`multimodal` 指定 `MINGO_MEDIA_SERVER`，`telemetry` 指定 CoreContracts probe DLL）；`remote_agents_smoke.py` 既有远端用量账本断言失败在 CI 中注明为已知缺陷未纳入阻塞门禁。
5. **Web 门禁与最小测试**：`package.json` 新增 `"test": "vitest run"` 与 `vitest`/`jsdom` 开发依赖；新增 `vitest.config.js`（Solid 插件 + jsdom）、`src/Button.test.tsx`（共享 ghost 按钮样式、`aria-label`、点击转发）与 `src/feedback.test.ts`（status/alert 路由与清理）；CI web job 执行 `npm ci` → `npm run typecheck` → `npm test` → `npm run build`。更新 `docs/frontend-development.md` 与 Web README 的门禁说明。

证据：

- `dotnet build MinGo.Agents.slnx -c Release` → 0 警告 0 错误。
- `dotnet test tests/CoreContracts -c Release --no-build` → 通过 36 / 失败 0；`--filter "FullyQualifiedName~CompositionIdentity"` → 通过 1。
- `dotnet run --project tests/CoreContracts -c Release --no-build` → 退出码 0（旧回归入口保留）；`dotnet run --project tests/RegistryContracts -c Release --no-build` → 退出码 0。
- `python tests/ServerSmoke/telemetry_smoke.py --probe <CoreContracts.dll> --server <Server.dll>` → 退出码 0（验证收窄后子进程探针入口）。
- `npm run typecheck`、`npm test`（2 个测试文件 2 项通过）、`npm run build` → 退出码均为 0。

## 八 · 不纳入本轮

- AgentEvent 字符串判别联合改为类型化事件层：SSE 与 Web 是既有消费者，序列化兼容风险最高，放到最后单独提案。
- 多租户配额、分布式会话锁、长期记忆与向量检索：与当前单实例本地部署模型不匹配，留在[上下文能力 backlog](context-management-backlog.md)。
- 远端结构化提问、异步提问、多人审批链：见[人工交互 backlog](human-interaction-backlog.md)。

## 九 · 回填记录

| 编号 | 状态 | 记录 |
| --- | --- | --- |
| AR-12 | 已完成（2026-12-17） | 新增 `tests/CoreContracts/DependencyGuard.cs`；13 条分层规则 + 运行时引用一致性；构建 0 警告 0 错误；契约套件退出码 0；反向验证（临时加越界引用）如期失败并撤回 |
| AR-13 | 已完成（2026-12-17） | 修正 `feedback.ts` 引用；HTTP API 表重写为 5 组共 95 个端点行；审批范围对齐 `Program.cs:113-114`；`core-refactoring.md` 依赖图补齐 `Providers.ExtensionsAI`、`Skills` 与 AR-12 显式化直接引用；已合并主线 `f681dec` 后执行 |
| AR-14 | 已完成（2026-12-17） | 删除 Server 源码 `<Compile Include>`，改为 ProjectReference + InternalsVisibleTo；Server 补 4 条显式引用并更新守护矩阵与依赖图；容量断言改用新增的 `AgentEvent.Code`；构建 0 警告，CoreContracts 与 RegistryContracts 退出码 0 |
| AR-01 | 已完成（2026-12-17） | 拆为 RunState/RunJournal/RunStatusTransitions/RunResumeValidator/CompressionTrigger/StageExecutor 六个类型；ExecuteAsync 455 → 60 行；新增 RunTransitionContracts 纯单测；构建 0 警告，CoreContracts、smoke、interaction、skills 冒烟通过 |
| AR-02 | 已完成（2026-12-18） | 取消 partial，拆为 AgentSessionDirectory/AgentSessionConfiguration/AgentContextService/AgentInteractionService/AgentReconciliationService + AgentRuntime facade；新增 MutateSessionAsync 共享模板（Rename 补齐守卫）与 ResolveSessionExecution；RunHost 合并加锁转发；新增 SessionMutationContracts；构建 0 警告，CoreContracts 与 smoke/interaction/skills 冒烟通过 |
| AR-03 | 已完成（2026-12-18） | AgentApi 549 → 28 行，拆出 SettingsApi/SessionApi/ContextApi/RunApi/ApiSupport；MCP 回环校验统一到 SettingsAccess；路由字面量 97 → 97 无差异；构建 0 警告，CoreContracts 与 11 个 ServerSmoke 套件全部通过 |
| AR-04 | 已完成（2026-12-18） | ProviderSettings 拆出 ProviderCatalogBuilder/ProviderModelDirectory/ProviderProbe；Program.cs 装配闭包抽为 RuntimeComposition；新增 ServerCompositionContracts；构建 0 警告，CoreContracts 与 5 个相关 ServerSmoke 套件通过 |
| AR-15 | 已完成（2026-12-18） | 新增 ModelProviderCapabilities/ModelResponseObservation；ChatClient 桥接改为显式降级与统一去重；SelectRoute 默认返回 null 显式不支持；InvocationCapabilities 分组视图保持扁平 JSON 与 Query=false 契约；新增 SemanticsContracts；构建 0 警告，CoreContracts、smoke 与 provider_expansion 冒烟通过（remote_agents 冒烟为改造前既有失败） |
| AR-05 | 已完成（2026-12-18） | ISupplierAdapter/SupplierAdapter 增加能力声明与校验钩子，内置适配器各自声明；通用工厂、目录构建与模型解析不再按类型/ID/主机特判；新增 SupplierContracts（含自定义适配器注册/构建/发现/调用）；构建 0 警告，CoreContracts、smoke、provider_expansion 冒烟通过 |
| AR-08 | 已完成（2026-12-18） | 删除 ProviderDirectory.Suppliers 静态注册表及依赖它的静态便捷入口，改用 DefaultAdapters 工厂 + 注入注册表；ModelCapacityCatalog.Apply 显式接收适配器，DashScope 信任规则下沉为 UsesCapacityCatalog 能力；构建 0 警告，CoreContracts、smoke、provider_expansion 冒烟通过 |
| AR-09 | 已完成（2026-12-19） | 三处文件存储静态 Gates 改为实例级可选共享 gate 并更新类型文档；HarnessComposition.Empty 删除，AgentRuntime 构造显式要求组合并新增 CreateDirect 工厂；ToolCalls/ListSkills/RunTurnAsync/InvokeAsync/TurnExecutionId 及技能异常公开化，移除 Core→Providers 与 Harness→Hosting 的 IVT；构建 0 警告，CoreContracts、RegistryContracts、smoke/interaction/skills 通过 |
| AR-06 | 已完成（2026-12-19） | 新增 ToolKind/ToolSemantics（AskUser 携带解析/回答/失败文案回调，ResultReference 标记读取器）；AgentLoop 与恢复校验改为按语义判定，移除委托等值与内嵌 UserInput 解析；新增 ToolSemanticsContracts；构建 0 警告，CoreContracts 与 smoke/interaction/skills 通过 |
| AR-07 | 已完成（2026-12-19） | HarnessCallbackIdentity 改为组件 ID@版本:语义哈希声明式身份，删除 IL 指纹与别名；HarnessOptions/Builder 声明宿主回调组件；删除 ApplicationCompositionIdentity 与 --callback-identities 入口；legacy stage-4 常量标注失效期限；新增 CompositionIdentityContracts；构建 0 警告，CoreContracts、smoke/interaction/skills/profiles 通过 |
| AR-10 | 已完成（2026-12-19） | RuntimeRegistrations 改为单一不可变快照（ReadOnlyDictionary + Volatile.Read/Write）与 Replace 单一替换路径；BuildCore 将根 Gate 共享给 profile 运行时；SetTools/SetModelCatalog/AttachProfiles 锁内先校验后统一提交；profileRuntimes 改为不可变快照；新增 RuntimeRegistrationContracts 并发校验；构建 0 警告，CoreContracts、smoke/profiles 通过 |
| AR-11 | 已完成（2026-12-19） | 选择方案 (b)：保持读时投影并显式标注"派生状态、不持久"；RunRecovery/AgentSessionDirectory/AgentRuntime/ISessionStore 补充契约注释；harness-execution-policies.md 新增"中断恢复读投影"小节并更新 README；InterruptedAndUnknownRecovery 增加幂等、List/Get 一致与存储未持久化断言；构建 0 警告，CoreContracts 退出码 0 |
| AR-16 | 已完成（2026-12-19） | 新增 AgentToolExtensions（ToAIFunction/ToAIFunctionDeclaration/ToAgentTool）与 ModelProviderChatClient（IModelProvider→IChatClient 无状态流式包装）；声明式声明工厂复用；扩展 README 与 provider-expansion 文档；新增 ExtensionsAIBridgeContracts；构建 0 警告，CoreContracts 与 provider_expansion 冒烟通过 |
| AR-17 | 已完成（2026-12-19） | CoreContracts 接 xUnit（36 个测试、可过滤、独立失败，保留旧 CLI/子进程入口），27 份契约断言改用 Xunit.Assert，内联与 Web 用例采用结构化断言；新增 tests.yml CI 门禁（dotnet test + Registry + 14 个 ServerSmoke + Web typecheck/test/build）；Web 新增 Vitest/jsdom、Button 与 feedback 最小测试及依赖锁更新；构建 0 警告，dotnet test 36 通过，npm typecheck/test/build 与 telemetry 冒烟通过 |
