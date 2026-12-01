# 调试设施与测试

涉及 `Services/DebugMcpServer.cs`、`DebugMcpContract.cs`、`DebugInstanceContext.cs`、`Tests/SmokeTest/Program.cs`，以及 `AGENTS.md` 里的迭代流程。

## 为什么要有 Debug MCP

这是个 GUI 应用，绝大多数机制（终端渲染、堡垒机登录、面板生命周期、AI 面板）只有在**真的跑起来**的时候才能验证。Debug MCP 让 agent 能像人一样驱动运行中的实例：读对象图、读可视树、截图、读日志，以及跑一组针对性的**探针工具**。

调试面在所有构建里都监听，Release 也一样，方便排查用户安装上的问题；Release 实例走裸管道 `JeekRemoteManager.Mcp.Debug`，Debug worktree 的管道带实例 id，两者不冲突（见 [MCP 架构](mcp.md)）。

## 三类工具

**1. 通用对象访问**（来自 JeekTools 的 `ObjectGraph`）

`describe`、`get_value`、`set_value`、`invoke`、`list_members`、`visual_tree`、`screenshot`、`read_logs`。根对象是 `App` / `Desktop` / `MainWindow` / `MainVm`，路径里的 `#Name` 段在可视树下按名字找控件。

`invoke` 能调用进程里的任何东西——所以应用写给用户 agent 的配置只指向产品面，调试面要显式 `--surface debug` 才能到达。

**2. `*_check` 探针**

每个探针把某一个机制的关键不变量在**真实代码路径**上跑一遍并返回结论。当前覆盖：按钮内容对齐、桌面 UI 设计审计（浅/深色 WCAG AA 对比度、控件高度一致性、空状态主操作、横向滚动条约束与窗口缩放弹性）、全局滚动条不自动变细与不遮挡内容、终端标签分页/搜索/标题/焦点/生命周期/连接动作、输出合并与背压、连接树加载与重载顺序、连接树虚拟化与惰性堡垒机解析（`connection_tree_virtualization_check`）、连接文件写入监视、SFTP 重试策略、SSH 认证提示、主机密钥信任、VNC 查看器启动与 SSH 隧道、ZMODEM 检测延迟与子包上限、监控挂起、终端字体同步、AI 面板生命周期/自动打开/紧凑布局、文件浏览器会话生命周期、AI CLI 的 Ctrl+C、agent 定位/探测缓存/MCP 配置、登录菜单选择、登录命令流程/补全/变量、堡垒机模板与预设、ConPTY 拆除竞态、堡垒机通道上限、复用落点、连接编辑器切换与多选批量编辑（`multi_connection_editor_check`）、密码框关输入法、产品 MCP、MCP 传输与取消、适配器离线工具发现、项目链接、全局 agent、自动更新暂存。

**3. 交互式 probe**

自动更新可用 `auto_update_mirror_check` 对照 GitHub 和代理镜像的真实下载采样，包含超时前已收到的数据；`auto_update_stage_check` 使用实例隔离的 updater 完成下载、解压、校验并清理，不依赖被禁用的 Debug 自更新服务。低速源兜底选择与测速超时回归在 `AutoUpdaterTests` 中通过受控 HTTP 流验证。

`ssh_mfa_check` 在隔离窗口维护共享 TOTP 配置，检查编辑界面中高级设置对新建/默认配置默认折叠、自定义触发配置自动展开，并通过真实下拉框让两个 SSH 连接引用它。可提供仅监听回环地址的测试 SSH 端口，检查同轮和分轮的 keyboard-interactive 登录。探针只返回验证结果。

`ssh_mfa_qr_check` 通过真实配置对话框导入合成的 Google Authenticator 二维码，勾选三个账号中的两个，检查加密保存的配置和验证码。探针只接触合成凭据。

`ssh_mfa_input_check` 验证默认自动识别（含分包带色 `2nd Password:`、空登录命令下的堡垒机提示和普通 shell 不误触发）、立即输入、分包提示匹配、第一个 `#input` 的跳过、后续手动输入以及写入失败的回退。也检查回显星号和重复验证提示会阻止后续登录命令，直至手动提交后收到远端回应，以及快速关闭并重开标签页会等到下一期验证码。可用回环 SSH 夹具验证 shell 请求完成前发出的提示。

`ssh_mfa_code_check` 用合成配置、可控时钟和测试剪贴板检查各条目独立的分组验证码显示、同周期顶部合并倒计时与混合周期按条目倒计时切换、按条目复制/编辑、双击条目复制、搜索过滤、关闭清空以及可视树摘要隐藏。

`ssh_mfa_pool_check` 使用每条 TCP 连接限制两个 shell 通道的回环 SSH 夹具，验证首次自动认证、复用无需重复输入，以及通道用满后新 TCP 再次自动认证。探针使用隔离的配置、信任记录和会话池。在安装了 Paramiko 的 Python 环境运行 `python Tests/Scripts/ssh_mfa_pool_fixture.py`，将它输出的端口传给 `loopback_port`。

`login_menu_select_probe`（open / status / close，支持 single / paged / switch 三种场景）和 `ai_render_probe`（open / status / hide / close）会开出一个真实但不联网的场景，供多步验证。

## 为测试而暴露的接口是一等公民

代码里有大量 `/// <summary>… exposed for Debug MCP …</summary>` 的属性和方法。这是刻意的设计：**新增功能或修复缺陷后，要把它需要的测试接口加进 Debug MCP**（`AGENTS.md` 的第一条规则）。

这类接口遵循几个模式：

- **返回渲染后的事实**而不是意图：实际字体大小、实际面板列宽、实际可见文本、实际转发的按键字节的十六进制。
- **走真实路由**：`DebugRaiseFunctionKey` 之类的方法触发的是真正的按键处理链，而不是绕过它去调内部方法。
- **提供无网络的夹具**：`SetConnectionWithoutStarting`、指向一个会拒绝连接的本地端口的探针标签页、SSH 类型的假标签页。这样面板的状态机（挂起/恢复、生命周期）可以在完全不碰真实服务器的情况下验证——因为这些状态机本来就与"采样是否成功"无关。

## 单元测试

`Tests/JeekRemoteManager.Tests`（xUnit）覆盖不需要窗口的逻辑：端口转发解析、终端编码与转义剥离、known_hosts 信任流程、连接树指纹与读取缓存、终端外观的规整化等。主工程对它开了 `InternalsVisibleTo`，用的是 Debug MCP 探针同样的内部接缝（如独立临时文件上的 `KnownHostsStore`、`ConnectionStore.ConnectionFileReadsForDebug`）。回归用例包括不完整的转发输入、密钥回调中的真实地址、压缩脚本的编码，以及批量写入期间的外部改动；真实适配器并发断线重连由 `mcp_reconnect_check` 验证。

**分工**：能脱离窗口和网络验证的断言写在这里，CI 每次发布前都跑；只有真实窗口、真实终端渲染或真实 sshd 才能验证的，才写成 Debug MCP 探针。新加的探针如果核心断言其实不依赖这些，应该下沉到单元测试。

`dotnet test Tests/JeekRemoteManager.Tests` 同样会重新构建主工程，跑之前也要先停掉应用。

## SmokeTest

`Tests/SmokeTest` 是控制台断言集，**直接引用主工程的类**（不是黑盒测试）。它覆盖那些纯逻辑、不需要 GUI 的部分：`ConnectionStore` 的文件操作、`Utf8ChunkAssembler` 的边界、`TerminalDimColorFilter` 的 SGR 解析、MCP 适配器的文件元数据比较、登录命令解析等。

它在一个隔离的临时根目录下工作，不碰用户的真实数据。

Reality shell 套件还可用 `python Tests/Scripts/test_xray_reality.py --xray <官方发行包中的 xray.exe>` 验证（Windows 需要 Git Bash，可用 `--shell` 指定路径）。测试隔离系统路径并替代 systemd、下载和防火墙操作，通过真实 Xray 核心校验脚本生成的配置，覆盖链接互通、IPv6、多上游、备份及失败路径；不代表已验证真实 Linux 安装或端到端代理流量。运行中的内置套件发现使用 Debug MCP 的 `builtin_scripts_snapshot`。

**注意**：`dotnet run` 跑 SmokeTest 会重新构建 `JeekRemoteManager`，所以必须先停掉运行中的应用（见 [构建与发布](build-release.md)）。

## 迭代流程

`AGENTS.md` 里定义的循环：

1. 改完功能/修完缺陷 → 把需要的测试接口加进 Debug MCP。
2. 以 **Debug** 构建并启动（`Run.cmd` 或不带 `-c Release` 的 `dotnet build`）。
3. 若本 worktree 的程序在跑，**只杀可执行路径匹配本 worktree 的那个进程**，其它 worktree 的 Debug 实例保留。
4. 停掉应用后，**一并清掉残留的 `JeekRemoteManagerMcp.exe` 适配器**。每个适配器占一个命名管道实例，攒多了应用会记录 "All pipe instances are busy"，后续 Debug MCP 调用超时。
5. 用本 worktree 的 `JeekRemoteManagerDebugMcp.cmd` 测试，有问题就修，直到通过。

## 读代码和日志都不够的时候

- **netcoredbg** 对 Debug 构建下断点、单步、看变量：用 stdin 喂命令脚本，通过 Debug MCP 把程序驱动到断点。
- **dotnet-dump** 分析挂起和崩溃。
- 两者都**只附加到本 worktree 的进程**，会话要带超时，用完必须 detach。

## 环境变量

- `JRM_AI_CAPTURE_DIR` —— 录制嵌入式 AI CLI 的原始 ConPTY 字节流，外加一个 `.resizes` 侧车文件（每行 `字节偏移:COLSxROWS`），用于离线重放渲染 bug。
- `JRM_ZMODEM_TRACE` —— 开启 ZMODEM 收发字节跟踪日志，写到实例运行时临时目录下的 `ZmodemLogs`。
