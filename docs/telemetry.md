# 可选 OpenTelemetry 导出

Server 使用 OpenTelemetry .NET 1.21.0，通过 OTLP HTTP/protobuf 导出 traces、metrics 和结构化完成 logs。SDK 仅使用 BCL 的 `ActivitySource`、`Meter`、`DiagnosticListener`，没有 OpenTelemetry 包依赖。用量统计仍读取阶段 4 的独立模型调用账本；采样、队列溢出或导出失败不会删除、补写或重复计算账本。

## 启用

在 Server 内容目录的 `appsettings.json` 合并以下配置，然后启动 Server。本机 Collector 的 OTLP HTTP 接收器需监听 4318；也可以把地址改成 HTTPS 接收器。

```json
{
  "Agent": {
    "Telemetry": {
      "Enabled": true,
      "Endpoint": "http://127.0.0.1:4318",
      "Traces": true,
      "Metrics": true,
      "Logs": true,
      "SampleRatio": 1.0,
      "QueueSize": 2048,
      "BatchSize": 256,
      "IntervalMs": 1000,
      "ExportTimeoutMs": 1000,
      "ShutdownTimeoutMs": 5000
    }
  }
}
```

`Endpoint` 是基址，分别追加 `/v1/traces`、`/v1/metrics`、`/v1/logs`，支持代理路径前缀。只接受 HTTPS 或本机回环 HTTP，不接受用户名、密码、查询串和 fragment；不发送认证头、不跟随重定向、不保存 cookie。需要认证的远程后端可通过本机 Collector 转发。各信号可独立关闭。配置在启动时生效，不新增管理 API 或 Web 设置。

`Enabled` 默认 false：不构造导出器、不订阅完成日志、不启动导出外联。单独设置 `OTEL_*` 环境变量不会启用这条 Server 管线。SDK 的 BCL 埋点仍可供嵌入宿主自行订阅。

## 链路与账本

源名称均为 `MinGo.Agents`。`invoke_agent` 表示一次 Run 执行或恢复操作；普通及阶段模型调用为 `chat`，工具为 `execute_tool`，二者按显式上下文关联到 Run。工具通过 `mingo.model_call.id` 关联产生它的模型调用。阶段索引从 0 开始，模型重试含 attempt。

`compress_context` 包含摘要模型 `chat`，带 `mingo.context_operation.id`，模型 purpose 为 `compaction`。自动压缩还关联当前 Run；手动压缩无 Run。摘要账本继续以 ContextOperation 为所有者，不把关联的 Run 当作第二份用量。

安全 GUID 标签包括 `gen_ai.conversation.id`、`mingo.run.id`、`mingo.model_call.id`、`mingo.context_operation.id`。有采样时持久化的 `ModelCall.SpanId` 与导出 span 相同；未启用监听时允许为空。恢复操作可产生新 trace，通过持久 Run ID 关联，不承诺跨进程继续原 Activity。

## 指标和日志

| 指标 | 含义 |
| --- | --- |
| `gen_ai.client.operation.duration` | 模型调用时长（秒），包括摘要 |
| `gen_ai.client.token.usage` | 已知输入、输出 token；未知值不填 0 |
| `mingo.tool.executions` / `mingo.tool.duration` | 工具完成次数和时长 |
| `mingo.operations.active` | run/model/tool/compaction 四类当前活跃数 |
| `mingo.model.usage.unknown` | 输入或输出用量缺失的模型调用次数 |
| `mingo.model.ledger.errors` | 账本写入失败次数，业务仍沿用既有失败与恢复策略 |

指标仅允许 `operation`、`purpose`、`mingo.status`、`gen_ai.token.type` 标签，单个流基数上限 32；会话、Run、模型名和工具名不作为指标维度。指标是进程内观测，会随进程重启归零，不能用来替代账本结算。

完成日志使用独立 logger，固定类别 `MinGo.Agents.Operations`、事件 8001、正文 `Agent operation completed`。字段限于 operation、status、session_id、duration_ms，以及存在时的 run_id、model_call_id、context_operation_id、tool_id、input_tokens、output_tokens；关联当前 trace/span。账本错误以 ledger/failed 记录，不记录异常消息。

模型/供应商名、上游响应和工具调用 ID、参数、输入输出正文、私有续传、凭据、异常消息、baggage 均不导出。工具操作 ID 可能含任意上游文本，因此仅导出其 SHA-256 哈希；哈希和 GUID 仍可关联操作，不代表匿名。traces 按标签名及值白名单清洗，清除自定义名称、状态描述和 tracestate；含扩展事件或 links 的 span 整条丢弃，避免附带异常正文。资源仅包含固定服务身份，不继承 `OTEL_RESOURCE_ATTRIBUTES`。不会自动导出 HTTP 请求、应用通用 ILogger、日志 scopes 或异常对象。

## 有界故障与关闭

trace 采用 trace ID 比例采样，`SampleRatio=0` 时不导出 traces，metrics、完成日志及账本照常产生。Server 专用管线不注册 HTTP 自动埋点。traces/logs 分别使用有限批处理队列，业务线程不等待接收器；队列满时可丢弃。metrics 使用周期读取、有限基数聚合。每次请求限制 1 MiB、响应限制 64 KiB，每个导出器最多一个 HTTP 连接。

校验范围：采样比例 0～1；队列 16～65536；batch 1～队列容量；interval 100～60000 ms；export timeout 100～10000 ms；shutdown timeout 500～15000 ms。非法启用配置在启动时拒绝，错误不回显配置内容。启用时也拒绝通过 `OTEL_DOTNET_EXPERIMENTAL_OTLP_RETRY=disk/in_memory` 引入独立的实验性重试队列；需要持久重试时由 Collector 承担。接收器故障不使模型/工具重试，不改变账本失败策略。

正常关闭时停止完成日志订阅，按共享总预算依次刷新/关闭 traces、metrics、logs，并释放 provider。超过 `ShutdownTimeoutMs` 即返回，尚未完成的清理由后台任务收尾；请求自身也有超时。关闭、队列满、超过请求大小、采样、隐私筛除、接收端故障均可能造成遥测丢失。Server 未启用磁盘遥测队列，不承诺离线补发、exactly-once 或强杀进程后的刷新。运行中的模型/工具仍服从宿主既有取消与恢复语义。

## 本地验收

无需 Collector 或外部账号。标准库接收器解码真实 OTLP protobuf，驱动生产 `ServerTelemetry`、SDK 和真实 Server HTTP/SSE：

```powershell
dotnet build MinGo.Agents.slnx -c Release -p:OutputPath="$PWD/.artifacts-agent/stage8/"
python tests/ServerSmoke/telemetry_smoke.py --probe .artifacts-agent/stage8/CoreContracts.dll --server .artifacts-agent/stage8/MinGo.Agents.Server.dll
```

验收覆盖完整调用链、阶段/摘要归属、失败/取消部分用量、零采样/关闭时账本一致、活跃数归零、正文及伪造敏感字段探针、低基数标签、账本错误指标、10000 次操作与有限批量、缓慢/503/断连/重启接收器、业务连续性，以及 60 秒发送周期前关闭仍刷新三类信号。真实外部观测平台部署与仪表盘不属于此验收。

官方协议与接收器说明：[OpenTelemetry .NET exporters](https://opentelemetry.io/docs/languages/dotnet/exporters/)。
