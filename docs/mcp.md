# MCP 架构（统一单管道）

涉及 `Services/ProductMcpServer.cs`、`ProductMcpContract.cs`、`DebugMcpServer.cs`、`DebugMcpContract.cs`、`JrmMcpIdentity.cs`、`DebugInstanceContext.cs`、`Tools/JeekRemoteManagerMcp/Program.cs`，以及 JeekTools 的 `Mcp.Adapter/`、 `McpHost.cs`、`McpPipeServer.cs`。

## 独立宿主接入

`Tests/AgentHost.Tests/IndependentHostTests.cs` 用四个公共项目验证最小链路。

1. 在 `JeekTools.Mcp.Adapter` 的 `JeekTools.Mcp` 命名空间声明 `McpApplicationIdentity`，用同一标识配置 `McpAdapterOptions` 和 `McpStdioAdapter`。
2. 在主库 `JeekTools.McpHost` 注册工具处理器与清单，设置 `DefaultPort = 0`，仅监听该标识对应的命名管道。
3. `JeekTools.Agents.McpConfigManager.EnsureWorkspace` 生成工作区。测试从生成的配置读取适配器参数，在进程内运行 stdio 适配器，经真实管道调用宿主工具。
4. `JeekTools.Agents.Windows.WindowsAgents.Create` 构造运行时，验证工作区打开计划。Agent 启动层与适配器互不引用。

## 单一统一管道与工具注册表

应用在所有构建中只启动一套统一 MCP 服务端，监听同一条命名管道（Release 为裸名 `JeekRemoteManager.Mcp`，Debug 附加 worktree 实例 id）：

| 模块 | 内容 | 注册位置 |
| --- | --- | --- |
| 产品工具 | 连接管理、会话、终端命令、脚本、文件传输、端口转发、监控快照 | `ProductMcpServer` + `ProductMcpContract` |
| 调试与诊断工具 | `describe`、`read_logs`、`visual_tree`、`screenshot`、快照与 `*_check` 探针 | `DebugMcpServer` + `DebugMcpContract`（经 `DebugMcpContract.BuildUnifiedToolList` 合并公告） |

- **Native AOT 兼容性**：原先依赖反射的 `ObjectGraph` 工具（`get_value`、`set_value`、`invoke`、`list_members`）已移除，不再包含任意反射调用面。
- **访问控制**：命名管道 ACL 限制仅运行应用的同账户（及 SYSTEM）可读写。
- **Release 诊断约定**：Release 也监听同一管道，方便随时用 `read_logs`、`visual_tree`、`screenshot` 与各类 snapshot 排查用户安装上的问题；`*_check` 探针面向测试实例（部分会在 Release 下显式拒绝执行，其余可能打开标签或修改状态）。
- **`--surface` 参数的作用**：产品与调试共用管道与工具列表，差异在于适配器策略——`--surface product`（默认）在 `tools/call` 时允许按需拉起 GUI，而 `--surface debug` 关闭自动拉起（假定开发者已启动目标实例）。
- **注册工具要改两个地方**：处理器在 Server 里，schema 在 Contract 里。**Contract 里漏掉的工具对客户端不可见。**

## 传输：命名管道，不是回环 HTTP

### 后台 SSH 回环转发工具

产品面增加三项工具，完整 JSON Schema 以 `ProductMcpContract.cs` 为准。
所有字段均必填，没有 local bind/remote host 参数；两端固定 `127.0.0.1`，本地端口由 OS 分配。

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

state 为 `ready/closed/failed/awaiting_user`。端口只是示例，调用方必须使用实际返回值，且仅 ready 可用。
示例调用（PROD 使用独立 owner 和对应路径/host）：

```json
{"name":"port_forward_ensure","arguments":{"connection":"AI-Router/Proxy/PP-Proxy-1","owner":"4cf0cdd8-07d9-4f2c-b422-af963fc05fd5","remote_loopback_port":28190,"expected_host":"110.43.37.79"}}
{"name":"port_forward_status","arguments":{"forward_id":"opaque-id","owner":"4cf0cdd8-07d9-4f2c-b422-af963fc05fd5"}}
{"name":"port_forward_close","arguments":{"forward_id":"opaque-id","owner":"4cf0cdd8-07d9-4f2c-b422-af963fc05fd5"}}
```

ensure/status 续租 120 秒，建议 30 秒续租。断线后 ensure 恢复；应用重启或 ID 过期后重新 ensure。
条目处于 `ready` 状态时拒绝静默切换保存的 SSH 路由；处于 `failed` / `awaiting_user` 状态（或手动转发处于 `closed` 状态）时，更新路由会取消旧拨号并自动按新路由重试。
用户在连接面板关闭一条 MCP 转发后，ensure/status 续租并返回 `state: "closed"` 和
`error: "stopped_by_user"`。这个停止状态持续到用户在界面重新开启转发，或应用退出。
未知 ID 或 owner 不匹配、无效参数、saved host 不匹配返回 MCP isError，不产生转发。
所有权为同账户 MCP 调用方的资源隔离约定，不是新的安全认证边界。
生命周期、严格 host-key 校验及无写请求重放约束见 [SSH 连接](ssh-connection.md)。

原来是回环 HTTP，现在全部改成 Windows 命名管道。理由是一串连锁的：

- **没有端口要分配**，所以管道名永远稳定，可以直接写死在用户的项目配置里。HTTP 端口每次启动都可能不同，配置就会过期。
- **没有防火墙提示**。
- **访问控制来自管道 ACL 而不是 URL 里的 token**：管道实例只对运行应用的账户（加 SYSTEM）可读写，其他用户是被内核拒绝的，不是被一个我们还得存起来的秘密拒绝的。
- **双工流**给服务端主动推送的通知留了空间，POST/response 的 HTTP 监听器做不到这个。

分帧是**每行一条 JSON-RPC 消息**——和 stdio 适配器另一端说的是同一种分帧，所以适配器转发字节时不需要重新分帧。

每个接受的客户端占一个管道实例，也就是它的 MCP 会话。实例数取 Windows 允许的最大值（`NamedPipeServerStream.MaxAllowedServerInstances`），**会话只在客户端关闭管道时结束，没有空闲超时**：适配器在 agent 关闭 stdin 时退出，管道随之关闭，所以不存在需要按时间回收的“残留会话”；一个暂时没调用的会话背后是仍然活着的 agent，断开它只会换来一次重连。旧版的 32 实例上限加 10 分钟空闲断开，是在用计时器弥补一个自设的上限。开发构建前仍要清掉残留的 `JeekRemoteManagerMcp.exe`：它们会锁住固定适配器。

**同一会话内的请求并发执行。** 读循环只负责解析和派发，不等待某个工具完成后才继续读下一行；响应写入另行串行化，并按 JSON-RPC `id` 由适配器复用的读循环路由，所以响应可以乱序返回。`notifications/cancelled` 在读循环里直接找到对应请求的 `CancellationTokenSource`，取消令牌沿 `McpHost` 工具处理链传到脚本、`terminal_run`、批量命令和文件传输。被取消的请求返回 JSON-RPC `-32800`。长请求不能挡住取消通知、`ping` 或 `terminal_interrupt`。回归检查是 Debug MCP 的 `mcp_concurrency_check`。

## 实例 id 与并行 worktree

Release 构建用裸管道名（产品面和调试面都是）。Debug 构建在名字后面附加一个**从可执行文件目录哈希出来的 12 位十六进制实例 id**（`McpApplicationIdentity.InstanceId`）。应用和适配器共同引用独立的 `JeekTools.Mcp.Adapter`，由 `JrmMcpIdentity` 提供应用标识和工具契约。适配器不依赖 JeekTools 主库。

固定适配器通过 `--app` 指定的应用目录推导实例，或直接使用 `--instance`。缺值或两者冲突时拒绝启动。只有未指定实例、与应用同目录的适配器可在尝试本目录实例后兼容裸管道。

`DebugInstanceContext` 把这套身份扩展到别的地方：单实例互斥体名、激活事件名、AppUserModelId、运行时临时目录、窗口标题装饰。所以并行的 Debug worktree 各跑各的，互不顶掉，也不互相应答。

AI 工作区根目录也按实例隔离：Debug 构建写到 `%LOCALAPPDATA%\JeekRemoteManager\Debug\<实例 id>\AgentWorkspaces`，不写 Release 的 `AgentWorkspaces`（`AgentCliWorkspace.RootRelativePath`）。Debug 生成的配置带 `--instance <id>`，而固定适配器在产品面会按 HKCU 登记的路径自动拉起应用；如果两者共用一个根目录，用户在正式版里打开的 agent 一调用工具就会把 Debug 构建拉起来。

## 固定路径的适配器

agent 启动的是 `%LocalAppData%\JeekRemoteManager\Mcp\JeekRemoteManagerMcp.exe`（产品配置），或者仓库根的 `JeekRemoteManagerDebugMcp.cmd`（不在 `bin\` 下）。排查 Release 安装时，用固定适配器加 `--surface debug`、不带 `--app`，它会连到裸管道 `JeekRemoteManager.Mcp` 且不自动拉起应用。

**`bin\` 下的那个文件只是构建产物**，应用在启动时把它安装到固定路径。**agent 绝不能直接启动它**——运行中的 agent 会锁住这个文件，导致重新构建失败。所以构建步骤里也不安装固定适配器。

`McpApplicationIdentity` 定义固定位置，`McpAdapterRegistry` 管理每实例注册表（HKCU）：

- Release 用稳定的 `release` 键；每个 Debug worktree 用它路径派生的 id。
- `McpAdapterInstaller.RegisterCurrentInstance` 会在旁边发布的副本与固定副本不同时总是刷新——agent 启动的是固定路径，无论是 Release 更新还是 Debug worktree 调试，都需要推送最新的适配器修复。
- 目标文件被锁时保留旧文件。这是安全的：**适配器是协议无关的转发器**，旧的一样能转发。
- 判断"已安装的适配器是否最新"**只看文件大小和 UTC 修改时间，刻意不读内容**。

## 适配器的行为

`Tools/JeekRemoteManagerMcp/Program.cs` 通过 `JrmMcpIdentity.CreateOptions` 配置公共转发器 `McpStdioAdapter`。几条关键规则：

- **只有真正的工具调用才值得启动 GUI。** MCP 客户端在会话开始时就打开 stdio 服务器，每次会话都弹个窗口是很无礼的。
- 应用不可达时**保持会话可用**而不是让握手失败：客户端保持连接，只有真正的工具调用才报告为什么什么都没发生。离线 `tools/list` 直接从链接进适配器的对应 Contract 返回静态工具表；不能返回空表，否则客户端根本没有工具可调用，而只有 `tools/call` 才会按需启动应用。
- `initialize` 声明 `tools.listChanged`。适配器连到一个新应用进程后会把在线工具表与客户端上次看到的表比较，变化时发送 `notifications/tools/list_changed`，让一次长期存在的 agent 会话能发现应用升级后的工具。回归检查是 Debug MCP 的 `mcp_adapter_offline_check`。
- **断管道时重试一次**，这样应用重启不会结束 agent 的会话。
- **待回复请求属于各自的管道实例。** 断线清理只能关闭出错的那条管道、失败它自己的请求；旧请求较晚处理异常或收到旧响应时，不能关闭新管道，也不能完成新管道上复用了相同 id 的重试。Debug MCP 的 `mcp_reconnect_check` 连续五轮在 20 个请求等待回复时断线，检查全部回复和唯一一次重连。
- 适配器用一条专门的读循环按 JSON-RPC `id` 路由响应，并把服务端主动通知原样转给 stdio 客户端；不能让每个调用自己读一行，否则并发响应会串台，通知也可能被误当作回复。
- 客户端关闭 stdin 时，适配器取消挂起的管道操作和回包等待，关闭管道后退出。宿主收到断开后取消该会话的请求。Debug MCP 的 `mcp_concurrency_check` 覆盖有请求挂起时的断开。
- Windows 适配器使用 Windows 线程池，减少间歇调用反复创建和回收工作线程时积存的线程与 Event 句柄。
- `--connection` 参数把适配器**钉在**某个连接上，链接到项目里的配置就不必每次调用都写连接路径；复制标签页（如 `vps/bwg (2)`）额外传入 `--session`，在调用方未显式传 `session`/`connection` 时默认把会话内工具精准路由到对应标签页，而连接级工具仍使用 `--connection`。显式参数总是优先。
- **显式路由过的或固定的适配器绝不回退到 Release**：如果一个 Debug worktree 离线了，转而连上用户已安装的实例是危险的。
- 只有产品面会按需启动应用；Debug worktree 由已经开着应用的开发者驱动。

## 产品面的两条铁律

`ProductMcpContract` 的注释里写死了这两条，实现必须一致：

1. **密码只写不读。** 没有任何工具返回密码、口令或 `jrm1` 加密 blob，只返回 `hasPassword` 这类布尔值。响应**按显式字段白名单逐个组装，从不序列化模型**——以后往模型上加字段不会意外泄漏。
2. **任何需要用户的事情都发生在 GUI 里。** 用户必须输入的秘密（主密码、二次因子）在 GUI 输入，绝不作为工具参数；破坏性动作在 GUI 确认。远程 shell 命令不做内容检查或执行确认，统一通过 `terminal_run`/`terminal_run_batch` 直接执行。另一个例外是 `connection_delete`/`folder_delete`：删除树节点一律进回收站、可恢复，所以不弹确认，免得 agent 卡在对话框上。工具的做法是激活窗口并返回一个 agent 可以轮询的状态（如 `awaiting_user`），而不是无限期地阻塞一次工具调用。

另外：**碰 UI 状态的工具工作都通过 host 的 `UiInvoker` 跑在 UI 线程上**。

产品面上的会话用**和 agent 工作区一样的树相对路径**寻址（`vps/bwg`、`vps/bwg (2)`），这样 id 对人是有意义的，也不需要维护一张注册表。

- `session_open` 按保存的连接路径查找已连接或正在连接的标签页，并返回该标签页的会话 ID。没有可复用的会话时，沿用连接树「连接」操作的行为打开一个。`activate` 默认选中标签页并把窗口带到前台，可设为 `false` 在后台使用。
- `session_open_new` 每次打开一个新标签页，沿用界面「新建会话」的行为，在可用时复用已认证的 SSH 传输。原先使用 `duplicate: true` 的调用改用 `session_open_new`。RDP/VNC 由外部查看器打开。
- Debug MCP 的 `product_mcp_check` 通过统一管道验证会话复用、激活、显式新建标签页以及统一工具列表。
