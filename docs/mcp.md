# MCP 架构（统一单管道）

涉及 `Services/ProductMcpServer.cs`、`ProductMcpContract.cs`、`DebugMcpServer.cs`、`DebugMcpContract.cs`、`JrmMcpIdentity.cs`、`DebugInstanceContext.cs`、`Tools/JeekRemoteManagerMcp/Program.cs`，以及 JeekTools 的 `Mcp.Adapter/`、 `McpHost.cs`、`McpPipeServer.cs`。

## 独立宿主接入

`Tests/AgentHost.Tests/IndependentHostTests.cs` 用四个公共项目验证最小链路。

1. 在 `JeekTools.Mcp.Adapter` 的 `JeekTools.Mcp` 命名空间声明 `McpApplicationIdentity`，用同一标识配置 `McpAdapterOptions` 和 `McpStdioAdapter`。
2. 在主库 `JeekTools.McpHost` 注册工具处理器与清单，设置 `DefaultPort = 0`，仅监听该标识对应的命名管道。
3. `JeekTools.Agents.McpConfigManager.EnsureWorkspace` 生成工作区。测试从生成的配置读取适配器参数，在进程内运行 stdio 适配器，经真实管道调用宿主工具。
4. `JeekTools.Agents.Windows.WindowsAgents.Create` 构造运行时，验证工作区打开计划。Agent 启动层与适配器互不引用。

## 单一统一管道与工具注册表

应用在所有构建中启动同一套 MCP 服务端，监听单条命名管道（Release 为裸名 `JeekRemoteManager.Mcp`，Debug 附加 worktree 实例 id）：

| 模块 | 内容 | 注册位置 |
| --- | --- | --- |
| 产品工具 | 连接管理、会话、终端命令、脚本、文件传输、端口转发、监控快照 | `ProductMcpServer` + `ProductMcpContract` |
| 调试与诊断工具 | `describe`、`read_logs`、`visual_tree`、`screenshot`、快照与 `*_check` 探针 | `DebugMcpServer` + `DebugMcpContract`（经 `DebugMcpContract.BuildUnifiedToolList` 合并公告） |

- **Release 诊断约定**：Release 也监听同一管道，排查用户安装时优先使用 `read_logs`、`visual_tree`、`screenshot` 与各类 `*_snapshot`；`*_check` 探针面向测试实例（部分在 Release 下显式拒绝执行，其余可能打开标签或修改状态）。
- **`--surface` 策略差异**：产品与调试共用管道与工具列表；`--surface product`（默认）在 `tools/call` 时按需拉起 GUI，`--surface debug` 关闭自动拉起（排查 Release 安装时可不带 `--app` 连到裸管道）。

## 后台 SSH 回环转发工具

产品面提供三项后台转发工具，完整 JSON Schema 以 `ProductMcpContract.cs` 为准。所有字段均必填，没有 local bind / remote host 参数；两端固定 `127.0.0.1`，本地端口由 OS 分配。

| 工具 | 参数 |
| --- | --- |
| `port_forward_ensure` | `connection: string`（精确树路径）、`owner: string`（非空 GUID）、`remote_loopback_port: integer`（1..65535）、`expected_host: string`（必须等于保存的 SSH host） |
| `port_forward_status` | `forward_id: string`、`owner: string` |
| `port_forward_close` | `forward_id: string`、`owner: string` |

三者结果均为 MCP text content 中的 JSON 对象（绝不返回凭据）：

```json
{
  "forward_id": "opaque-id",
  "state": "ready",
  "local_host": "127.0.0.1",
  "local_port": 49152,
  "remote_host": "127.0.0.1",
  "remote_port": 28190,
  "host": "110.43.37.79",
  "connection_id": "saved-stable-id",
  "host_key_verified": true,
  "error": "",
  "lease_expires_at": "2026-11-12T12:02:00.0000000+00:00"
}
```

- `state` 为 `ready` / `closed` / `failed` / `awaiting_user`；端口仅为示例，调用方必须使用实际返回值，且仅 `ready` 可用。
- 示例调用（PROD 使用独立 owner 和对应路径/host）：

```json
{"name":"port_forward_ensure","arguments":{"connection":"AI-Router/Proxy/PP-Proxy-1","owner":"4cf0cdd8-07d9-4f2c-b422-af963fc05fd5","remote_loopback_port":28190,"expected_host":"110.43.37.79"}}
{"name":"port_forward_status","arguments":{"forward_id":"opaque-id","owner":"4cf0cdd8-07d9-4f2c-b422-af963fc05fd5"}}
{"name":"port_forward_close","arguments":{"forward_id":"opaque-id","owner":"4cf0cdd8-07d9-4f2c-b422-af963fc05fd5"}}
```

- `ensure` / `status` 续租 120 秒，建议 30 秒续租；断线后 `ensure` 恢复，应用重启或 ID 过期后重新 `ensure`。
- 条目处于 `ready` 时拒绝静默切换保存的 SSH 路由；处于 `failed` / `awaiting_user`（或手动转发处于 `closed`）时，更新路由会取消旧拨号并自动按新路由重试。
- 用户在连接面板关闭一条 MCP 转发后，`ensure` / `status` 续租并返回 `state: "closed"`、`error: "stopped_by_user"`，持续至用户在界面重新开启或应用退出。
- 未知 ID、owner 不匹配、无效参数或 saved host 不匹配返回 MCP `isError`，不产生转发；所有权为同账户调用方的资源隔离约定，非额外认证边界。
- 生命周期、严格 host-key 校验及无写请求重放约束见 [SSH 连接](ssh-connection.md)。

## 会话并发、取消与适配器路由

- **无空闲超时与并发执行**：管道实例数取 `NamedPipeServerStream.MaxAllowedServerInstances`，会话仅在客户端关闭管道时结束。同会话内请求并发执行、响应按 JSON-RPC `id` 乱序返回；`notifications/cancelled` 取消令牌沿 `McpHost` 传到脚本、`terminal_run`、批量命令和文件传输，取消返回 `-32800`（回归：`mcp_concurrency_check`）。开发构建前需清理残留 `JeekRemoteManagerMcp.exe`，避免占满管道实例或锁住固定适配器。
- **断线重连与工具表变更**：`initialize` 声明 `tools.listChanged`，重连新进程后工具表变化会发送 `notifications/tools/list_changed`（回归：`mcp_adapter_offline_check`）。待回复请求归属各自管道实例，旧连接异常不关闭新管道也不干扰复用的 `id`（回归：`mcp_reconnect_check`）。Windows 适配器使用 Windows 线程池以减少间歇调用的句柄堆积。
- **`--connection` 与 `--session` 绑定**：`--connection` 将适配器钉在指定连接路径，项目链接配置无需每次重复传参；复制标签页（如 `vps/bwg (2)`）额外传 `--session`，调用方未显式传参时默认将会话内工具路由到对应标签页，连接级工具仍用 `--connection`，显式参数优先。
- **禁止静默回退到 Release**：显式指定 `--app` / `--instance`（或固定实例）的适配器在目标 Debug worktree 离线时绝不回退连接用户安装的 Release 实例；仅未指定实例且与应用同目录的适配器允许尝试本目录后兼容裸管道。

## 实例 id 与并行 worktree

- `DebugInstanceContext` 将 worktree 实例 id（`JrmMcpIdentity` + `McpApplicationIdentity.InstanceId`）扩展到单实例互斥体名、激活事件名、AppUserModelId、运行时临时目录与窗口标题装饰，确保并行 Debug worktree 互不顶掉也不互相应答。
- **AI 工作区隔离**：Debug 构建的 `AgentWorkspaces` 写到 `%LOCALAPPDATA%\JeekRemoteManager\Debug\<实例 id>\AgentWorkspaces`（`AgentCliWorkspace.RootRelativePath`），与 Release 的 `AgentWorkspaces` 分离，防止 Debug 生成的带 `--instance <id>` 配置导致正式版中启动的 agent 反拉 Debug 进程。

## 产品面特有约定

- **远程命令与树节点删除例外**：`terminal_run` / `terminal_run_batch` 不做命令内容拦截或弹窗确认，直接执行；`connection_delete` / `folder_delete` 经回收站删除可恢复，免 GUI 确认，避免阻塞 agent。
- **会话寻址与打开语义**：会话 ID 使用与 agent 工作区一致的树相对路径（如 `vps/bwg`、`vps/bwg (2)`），由 `product_mcp_check` 回归验证：
  - `session_open`：复用已连接或正在连接的标签页，无可用会话时按连接树“连接”逻辑新建；`activate` 默认 `true`（选中标签并置前），可设 `false` 在后台使用。
  - `session_open_new`：每次新建标签页，可用时复用已认证的 SSH 传输（替代旧 `duplicate: true`）；RDP/VNC 由外部查看器打开。
