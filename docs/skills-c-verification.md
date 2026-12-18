# Skills 批次 C 验收记录

## 运行边界

- `HarnessOptions.AllowSkill` 由宿主提供，可用会话的 `Plan`、Profile 和其他可信状态限制权限。清单隐藏未授权项。新运行按修订重读会话，来源负责对同一份内容检查作用域、启用状态和版本。Harness 再核对 ID、摘要、权限、工作区和实际可用工具。声明依赖不会新增工具。远端会话不列出本地技能。
- 会话清单和公开运行摘要增加 `requiresWorkspace`、`requiredTools`、`available` 和 `unavailableReason`。不可见或删除返回 404，版本变化返回 409，缺少工作区或工具返回 422。受理后校验失败走原有 SSE `error`。输入预算按本轮项目规则、技能、附件、工具和模型输出预留计算，超限发出带调整建议的 `context_limit`，运行记录写入 `skill_context_limit`。压缩模型只接收早期历史。
- 仅选择技能的运行把快照和宿主授权回调纳入 `CompositionHash`，来源目录及启用状态不进入哈希。宿主改变回调捕获的执行配置时仍须更新 `CompositionVersion`。恢复使用原快照并重验权限、工作区身份、Profile 和原执行配置。旧运行沿用原哈希及精确的回调兼容映射。
- 同一会话的执行 ID 在进程内复用事件流。普通运行持久化执行 ID，失败压缩预检在压缩记录保留该 ID。事件流已过期或重启后重投，HTTP 返回 409 `execution_already_accepted`，刷新会话即可查看结果。多个服务进程之间不共享内存事件流。
- 禁用、删除或替换技能仅阻止新加载。紧急撤销时，运行中的请求使用原执行停止接口，待审批或提问使用原交互取消接口。暂停的本地技能运行可调用 `POST /api/sessions/{id}/runs/{runId}/cancel?revision={revision}`，修订号取当前运行。成功返回 204，过期修订、非技能运行、未核对的未知工具结果均不可取消。已发生的外部工具操作不会回滚。

## 修改范围

- SDK 契约及运行逻辑涉及 `Harness.Abstractions/{Skills,AgentRun,AgentSession}.cs`、`Harness/{AgentRuntime,HarnessBuilder,HarnessOptions,RunExecution,SessionContextManager,SessionInteractions,SkillAccess}.cs` 与 `Hosting/RunHost.cs`。
- Server 会话路径涉及 `AgentApi.cs`、`SkillApi.cs`。设置访问检查复用 D 的 `SettingsAccess`，管理目录和内联样本注册由 D 维护。
- 回归入口为 `tests/CoreContracts/{Program,SkillContracts}.cs`、`tests/ServerSmoke/skills_smoke.py`。

## 验证

修改前运行 `dotnet run --project tests/CoreContracts -c Release --no-build` 通过。接入 D 的目录来源后在仓库根目录复测。

| 命令 | 结果 |
| --- | --- |
| `dotnet build MinGo.Agents.slnx -c Release` | 通过，0 警告、0 错误 |
| `dotnet run --project tests/CoreContracts -c Release --no-build -- --skills-only` | 通过。含无工作区零工具 Profile、附件、项目规则、多阶段、授权撤销、能力缺失、预算、压缩及其失败重投、遥测和公开投影 |
| `dotnet run --project tests/CoreContracts -c Release --no-build` | 全套通过，含 JSON 和 SQLite 重新打开存储后审批恢复、来源换版或下架、策略和工作区身份变化、预算暂停、重复提交、取消与未知工具核对。批准的工具副作用仅一次 |
| `python tests/ServerSmoke/skills_smoke.py` | JSON、SQLite 均通过。覆盖服务进程重启重投、取消边界、日志、事件、运行详情和模型账本 |
| ~~`dotnet run --project tests/CoreContracts -c Release --no-build -- --callback-identities src/Application/Server/bin/Release/net10.0/MinGo.Agents.Server.dll`~~ | 历史记录：AR-07 起组合身份改用声明式组件 ID/版本/语义哈希，IL 指纹入口与 `ApplicationCompositionIdentity` 已移除 |
| `git diff --check` | 通过 |

测试使用离线模型。公开视图、遥测和日志检查覆盖内部快照直接泄露，模型主动复述输入的内容仍属于模型输出。独立发布基线升级测试和真实模型抽查交 F。实际 Credits 不可见，记为未知。

## G 复查修复

项目规则来源原先会把宿主绝对路径带入运行详情和 `project_rules` 事件。现由 `AgentRun.ForPublicView` 与 `RunExecution` 统一输出 `AGENTS.md`，内部来源原样保留。使用独立目录 `$env:TEMP/mingo-c-g-verification` 构建 Release 解决方案，0 警告、0 错误。该目录下的 CoreContracts `--skills-only` 和 `python tests/ServerSmoke/skills_management_smoke.py --server $server` 在 JSON、SQLite 均通过，覆盖含绝对路径的旧快照、项目技能和规则共存、审批前与重启恢复后的 SSE、会话和运行详情。另已通过 `git diff --check`。
