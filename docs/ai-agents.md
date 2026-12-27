# AI Agent 集成

涉及 `JeekTools.NET/src/JeekTools.Agents/`、`JeekTools.NET/src/JeekTools.Agents.Avalonia/`、`JeekTools.NET/src/JeekTools.Agents.Windows/`、`Services/AgentCliCatalog.cs`、`AgentRemoteTools.cs`、`AgentCliWorkspace.cs`、`AgentProjectLink.cs`、`AgentMcpConfigCatalog.cs`、`ViewModels/AgentCliPanelViewModel.cs`、`Views/AgentCliPanelView.axaml.cs`。

## 公共接口与宿主边界

- `JeekTools.Agents`（net10.0）定义工作区、MCP 配置、显式注册的 `AgentCatalog`、`AgentRuntime`、无 UI 的 `AgentSessionController`、跨应用共享配置存储与最小差量编辑模型（`SharedAgentConfigStore`、`AgentConfigEditorState`）、零反射 Native AOT 兼容的 ACP 协议客户端与状态机（`Acp/`：`IAcpTransport`、`StdioAcpTransport`、`AcpClient`、`AcpSession`、`IAgentAcpSession`），以及直连 API Key 的 LLM 会话引擎（`Api/`：`ApiAgentSession`、`LlmApiClient`、`McpStdioClient`，支持 OpenAI 兼容与 Anthropic SSE 流式协议、思考流、工作区 `AGENTS.md` 自动注入、模型切换与多轮 MCP 工具调用循环）。宿主通过 `DiscoverAsync(forceRefresh)`、`GetInstallPlanAsync`、`PlanAsync` 和 `OpenAsync` 分开探测、预览和启动。
- `JeekTools.Agents.Avalonia`（net10.0）提供可复用的原生聊天控件 `AcpChatView`（同时承接 ACP 与直连 API 会话，含 AOT 安全 Markdown 渲染、折叠思考/工具卡片、计划条、动态模型/模式选择、斜杠命令补全与权限审批条）与 `AcpChatStrings`，以及可复用的共享 AI Agent 配置界面 `AgentConfigView` / `AgentConfigDialog` / `AgentConfigStrings`（支持新增/编辑自定义 API / ACP / CLI、内置 OpenAI / DeepSeek / Anthropic / Ollama 快捷预设、覆盖内置可执行路径、追加附加参数、配置环境变量如 `CODEX_HOME` 等），供多个 Avalonia 桌面应用共用。
- `JeekTools.Agents.Windows`（net10.0-windows）只依赖 Agents。`WindowsAgents.Create` 按配置注册 Provider，可注入 `AgentProbeEnvironment`，并支持 `discoverT3Acp: true` 自动发现 `%T3CODE_HOME%/userdata/settings.json` 中启用的本地 `acpRegistry` 实例（受 `Agents.json` 覆盖）。每个目录独立缓存 5 秒。每个 surface 分别返回 Installed、ProtocolRegistered、WebLauncher、InstallerAvailable（Codex CLI 可打开桌面安装器）或 Missing。缺失时仍可查询命令或下载页。
- `WindowsAgentLauncher` 支持嵌入终端、外部终端、桌面、IDE、嵌入 ACP（`AgentLaunchMode.Acp`，经 `session/new` 直接注入当前连接的 `mcpServers`）与直连 API（`AgentLaunchMode.Api`，经 `ApiAgentSession` + `McpStdioClient` 直接调用 OpenAI 兼容或 Anthropic 接口并执行本连接 MCP 工具，按许可策略自动放行）。T3 Code 及其兼容桌面宿主使用 Desktop 模式。资源管理器和复制路径分别使用 `OpenFolder` 和 `WorkspacePath`，剪贴板由 UI 写入。
- JRM 的 `AgentCliCatalog` 映射持久化模式和工具许可，`IAgentRemoteTools` 保留远程业务接口。面板负责本地化、工作区刷新、诊断录制、终端绑定与 ACP 聊天视图绑定。WSL、本地终端与嵌入式 CLI 共用 `JeekTools.Agents.Windows.Terminal.ConPtySession`。

## 配置与扩展

公共库嵌入 [Agents.defaults.json](../JeekTools.NET/src/JeekTools.Agents/Agents.defaults.json)，包含 10 家 Provider、19 个 Surface（含 OpenCode 与 GitHub Copilot 的原生 ACP surface）、7 个项目与 13 个全局 MCP 目标。`AgentRegistryConfig.Defaults.ToJson()` 导出模板。`WindowsAgents.Create()` 按以下优先级合并配置：`Defaults` → T3 Code 本地 `acpRegistry` 自动发现（可由 `DiscoverT3Acp` 关闭） → **JeekTools 跨应用共享配置目录**（`sharedStore:`，默认 `%APPDATA%\JeekTools\Agents\`，可通过 `JEEKTOOLS_AGENTS_DIR` 覆盖） → 可选的应用级覆盖层（`config:` 或 `store:`）。`DirectoryAgentConfigStore` 按每个 Agent 一个独立文件（`<id>.json`）加可选全局 `_settings.json` 存储，保存时按内容比对仅原子写回有变更的文件、跳过 `.sync-conflict-*` 冲突副本并使用跨进程路径哈希互斥锁，适合多设备文件同步（如 Syncthing）与多应用并发读写。

Provider 级 `Environment`（如 `CODEX_HOME`、`CLAUDE_CONFIG_DIR`）与 Surface 级 `Launch.Environment` 合并后注入所有运行模式（嵌入式 ConPTY、外部终端 Windows Terminal、Desktop/IDE、嵌入式 ACP），并同步参与 `McpConfigCatalog` 的全局 MCP 路径展开（如 `%CODEX_HOME%/config.toml`）；`Probe.Command` 可显式覆盖可执行文件或命令，`Launch.ExtraArguments` 追加在内置 CLI 参数之后。

JRM 同时读取共享 `%APPDATA%\JeekTools\Agents\` 目录、活动配置目录下的可选 `Agents.json` 以及 T3 Code `userdata/settings.json`，并在 AI 面板菜单与「设置」对话框中提供统一的「配置 AI Agent…」入口（写回共享目录的独立单文件，保存后立即广播 `AgentCliCatalog.ConfigurationChanged` 刷新所有已打开的 AI 面板）。新开面板和访问 MCP 清单时检查目录元数据指纹，外部应用或同步工具修改文件时自动重建运行时。缺失时不创建文件，解析失败记录警告并使用内置配置。面板保存 Provider ID，兼容旧显示名。以下示例添加一个 Agent、修改 Codex 路径并停用 Pi。

```json
{
  "Providers": [
    { "Id": "pi", "Enabled": false },
    { "Id": "codex", "Surfaces": [
      { "Id": "terminal", "Probe": { "Paths": ["%USERPROFILE%/tools/codex.exe"] } }
    ] },
    { "Id": "demo", "DisplayName": "Demo", "Surfaces": [
      { "Id": "terminal", "Probe": { "Executables": ["demo.exe"] },
        "Launch": { "Arguments": ["--cwd", "{workspace}"], "AllowServer": ["--allow", "{server}"] } },
      { "Id": "desktop", "Probe": { "Schemes": ["demo"], "Paths": ["%LOCALAPPDATA%/Demo/app.exe"] },
        "Launch": { "DeepLink": "demo://open?folder={workspace_uri}", "Arguments": ["{workspace}"] } }
    ] }
  ],
  "ProjectTargets": [{ "Id": "demo", "Path": ".demo/mcp.json", "JsonRootKey": "mcpServers" }],
  "GlobalTargets": [{ "Id": "demo", "Path": "%APPDATA%/Demo/config.toml", "Format": "Toml" }]
}
```

- `Providers`、`Surfaces`、`ProjectTargets`、`GlobalTargets` 按 `Id` 忽略大小写匹配，新增项追加，同名对象逐字段覆盖。这四类数组传 `[]` 时保留原有条目。其他数组整组替换，传 `[]` 清空。所有可选字段（含顶层数组）省略或传 `null` 均沿用原值。允许注释和尾逗号。`Enabled: false` 停用对应项，目标独立于 Provider，停用目标不会清理已写入的文件。
- 每个 Provider 的 `Terminal`、`Desktop`、`Ide`、`Acp` 各一个，可省略与类型同名的 `Surface` 字段。`LaunchModes` 默认分别为嵌入和外部终端、桌面、IDE、ACP。能力字段为 `SupportsWorkspace`（默认 true）、`SupportsInitialPrompt`、`SupportsNewConversation`、`SupportsResume`（默认 false）。
- `Probe` 依次尝试 `EnvironmentVariables` 指向的文件、展开 `%变量%` 的 `Paths`、PATH 内的 `Executables`，`ResolveLinks` 和 `PreserveShims` 默认开启；指定 `RequiredFiles` 时需全部存在才视为可用。`Schemes` 支持 MSIX。`Launch` 优先已注册的 `DeepLink`，其次 `WebUrl`，最后可执行文件，可选 `Environment` 追加环境变量。`Arguments` 每项一个参数，按许可追加 `ClientDefault`、`Ask`、`AllowServer` 或 `AllowSelectedTools`。`{tool}` 让整组按工具重复，`{tools_csv}` 按 `ToolTemplate` 拼接。另支持 `{prompt}`、`{resume}`、`{scheme}`。`Install.Kind` 选 `Command`（`Command` 和 `Arguments`）或 `DownloadPage`（`DownloadUrl`），可设 `DisplayText`。
- 项目 `Path` 使用相对路径，全局使用绝对路径模板或 `Strategy`（`claude-desktop-msix`、`dsh-home`、`t3-code-antigravity`），显式路径优先。`Format` 默认 `Json`，支持 `JsonEntryStyle`、`IncludeAllTools` 和 TOML 的 `SupportsApprovalMode`。宿主传 `new McpConfigManager(owner, targets: runtime.Targets)`，静态查询传 `runtime.Targets.Projects` 或 `.Globals`。无参清单保留内置目标。
- Debug MCP `agent_config_override_check` 在临时目录验证配置覆盖、面板识别、项目及全局写入和损坏文件回退。

## 两种 agent

- **连接内 agent** —— 每个 SSH 终端标签页旁边的侧面板。它拿到的 MCP 适配器被 `--connection` 钉在这个连接上（复制标签页额外带 `--session` 精确绑定到对应标签页），工具作用于这条 shell。
- **全局 agent** —— 独立标签页。适配器**不钉连接**，所以它能浏览整棵连接树、跨多个连接工作、寻址任意会话。

## 核心设计决定：上下文写进工作区，不写进命令行

每个终端标签页有一个持久的本地工作目录，位于 `%LOCALAPPDATA%\JeekRemoteManager\AgentWorkspaces\<树相对路径>`（Debug 构建是 `%LOCALAPPDATA%\JeekRemoteManager\Debug\<实例 id>\AgentWorkspaces\<树相对路径>`，见 [MCP 架构](mcp.md#实例-id-与并行-worktree)），里面放：

- `AGENTS.md` —— 完整的远程服务器上下文（每次启动前刷新）
- `CLAUDE.md` —— 一行 `@AGENTS.md` 的引用（DeepSeek Harness 原生支持这两个指令文件）
- `AgentMcpConfigCatalog.All` 里列出的每一个项目级 MCP 配置

这样**任何**支持的 agent 或编辑器打开这个目录，都能拿到同一份远程服务器上下文，不需要命令行提示词或参数。而且这些配置启动的是本地 stdio 适配器，**里面没有端口也没有 token，所以跨应用重启永远有效，工作区可以冷启动打开**。

AI 面板的选项菜单既能在资源管理器中打开工作区，也能复制它的绝对路径，方便把同一个目录交给没有文件夹 deep link 的 agent 宿主。

工作区在 `%LOCALAPPDATA%` 下，是机器本地的，**不跟便携/漫游配置根走**——它是生成物。

### 并行标签页隔离

第 1 个会话就用连接路径本身（稳定的默认值）。第 2 个及以后的会话把**叶子文件夹**改名成和标签页标题一样的形式：`vps/bwg (2)`、`vps/bwg (3)`……注意是**兄弟目录，不是子目录**。这样复制出来的标签页之间的 agent 状态互相隔离，同时目录名和用户在标签栏上看到的完全一致。

## MCP 配置目录

`JeekTools.Agents.McpConfigCatalog` 统一定义客户端路径和 stdio 格式。`McpConfigManager` 负责写入与撤销，默认沿用客户端授权策略。JRM 适配层提供连接上下文、实例参数、可移植脚本和工作树保护规则，并显式选择 `AllowServer`。

**有两个写入方，语义完全不同**，这正是把清单集中在这里的原因：

- `AgentCliWorkspace` 拥有生成的工作区。连接工作区**整文件重写**，应用级工作区保留原有的标记块合并方式。只有生成工作区允许清理旧客户端和写入 Claude、Grok Desktop 的本地授权文件。
- `AgentProjectLink` 写进用户自己的项目，**必须合并**——TOML 和 Cordis YAML 用标记块，JSON 逐键合并。

项目目标按显示名排序，依次为 Antigravity、Claude / Copilot / Pi 共用的 `.mcp.json`、Codex、DeepSeek Harness、Grok CLI、Grok Desktop 和 OpenCode。

- **按字母排序**：`AgentCliCatalog` 里的 agent 列表与 `AgentMcpConfigCatalog.All` 都按显示名（`Label`）字母序排列。已移除的 agent（如 Cursor CLI、Gemini CLI、OMP、VS Code、Zed）在生成的工作区刷新时会顺手删掉旧配置（如 `.cursor/cli.json`、`.omp`、`.vscode`、`.zed`），但**绝不动**用户项目目录里可能属于用户自己的同名文件夹。
- **Codex 的 `default_tools_approval_mode` 必须写在配置文件里**，不能用 `codex -c` 覆盖。没有 `url`/`command` 的部分 `mcp_servers.*` 补丁会以 "invalid transport" 加载失败。
- **OpenCode** 的条目形状是 `{ type: "local", command: [exe, ...args] }`，根键名为 `mcp`（其余 JSON 配置均为 `mcpServers`）。
- **Claude** 把项目级 `.mcp.json` 的服务器视为未受信任，直到用户批准。工作区是 JRM 自己生成的且适配器已钉在当前连接上，所以在项目局部设置里**只批准我们这一个服务器**。不这么做的话，新连接会静默地在没有任何 `jrm-remote` 工具的情况下启动 Claude，即使 `--allowedTools` 里写了这些工具名。
- **Grok Build 桌面版（Agents Window）**源于 Cursor 合并重塑，项目级和全局 MCP 配置仍分别读 `.cursor/mcp.json` 和 `~/.cursor/mcp.json`（不读 `.grok/config.toml`）。生成的工作区同步写 `.cursor/permissions.json` 的 `mcpAllowlist` 仅放行本连接 MCP 服务器工具，不放大本地终端权限。
- **Antigravity** 的 `.agents/mcp_config.json` 没有文档化的按服务器自动批准；它的一揽子自动批准会连本地 shell 和文件写入一起覆盖，比其它 agent 在这里被授予的远程工具宽太多。**所以对 Antigravity 不加授权参数**，由用户在 agent 里自己确认。
- **Pi** 上游刻意没有内置 MCP 客户端。JRM 附带一个小的第一方扩展，读取工作区的 `.mcp.json` 并只暴露那一个服务器的工具。扩展直接维护在 `bin/Data/AgentSupport/Pi/jrm-mcp.ts`。其他宿主可通过 `piExtension` 指定路径，设置 `JEEK_MCP_SERVER` 精确选择服务器、`JEEK_MCP_TOOL_GUIDANCE` 定制工具提示。显式指定的服务器不存在时不回退，未指定时兼容 JRM 原有命名。

## 链接到用户自己的项目

`AgentProjectLink` 把一个连接写进任意本地项目文件夹：项目 `AGENTS.md`（和 `CLAUDE.md`）里的一个带标记块，加上目录里每个配置的一条 MCP 服务器条目。

和生成的工作区不同，**这个文件夹属于用户**：条目是合并进去、也能再摘出来的，绝不整体覆盖。取消链接时要**把项目还原成之前的样子**——块和条目删掉，只因我们才存在的文件或文件夹被删除而不是留下空壳。

项目原有的空配置、空目录或单行 Claude 引用容易和生成物混淆。遇到这些情况时，链接在 `AGENTS.md` 中用一条 HTML 注释记录需保留的相对文件名，最后一条链接撤销时一并移除注释。

几条具体约束：

- 提交进版本库的文件里**不能出现用户名**。所以 MCP 条目启动的是项目旁边的一个可移植 `JeekRemoteManagerMcp.cmd`，它在运行时展开 `%LocalAppData%`。同理，`AGENTS.md` 块里的工作区路径也写成 `%LocalAppData%\...` 而不是展开的 `C:\Users\...`。
- **Release 不带 `--instance`**，这样提交的文件能和用户安装的应用对话；**Debug 带 `--instance`**，这样在该文件夹上打开的 agent 到达的是写配置的那个 worktree，而不是另一个正在跑的实例。
- **TOML 块永远重新追加到文件末尾**：TOML 的表头会捕获它后面的所有键，我们的表绝不能坐在属于项目自己的裸键上方。写入和移除时除匹配注释标记块外，也会按表名清理被客户端重写后失去标记的同名 `[mcp_servers.<name>]`（及其子表），避免表头重复导致 TOML 解析失败。
- MCP 服务器名**按连接加后缀**（`vps/bwg (2)` → `vps-bwg-2`），这样多个 JRM 标签页可以链接进同一个项目而不撞名。
- **拒绝把产品 MCP 配置写进 JeekRemoteManager 自己的 worktree**（靠根目录的 `JeekRemoteManagerDebugMcp.cmd` 识别）——那些文件夹已经有 Debug MCP 了。

### 全局写入本软件 MCP

“写入本软件MCP”对话框支持在**全局配置（所有会话）**和**项目目录**之间切换（单连接的“写入本连接MCP”仅限项目目录）。`AgentMcpConfigCatalog.GlobalAll` 定义各家 agent 的用户级全局配置路径（按显示名排序）：

- Antigravity (CLI / 2.0 / IDE)：`~/.gemini/config/mcp_config.json`
- Antigravity (T3 Code)：`%T3CODE_HOME%\userdata\providers\antigravity\<sha256(instanceId)>\config\mcp_config.json`（默认 `%USERPROFILE%\.t3`，自动发现已初始化的实例目录及 `userdata\settings.json` 中启用的 Antigravity 实例，空目录时回退到默认 `antigravity` 实例）
- Claude Code：`~/.claude.json`
- Claude Desktop：MSIX 包存在 `LocalCache\Roaming\Claude` 时写包内 `claude_desktop_config.json`，否则写 `%APPDATA%\Claude\claude_desktop_config.json`
- Codex：`%CODEX_HOME%\config.toml`（默认 `~/.codex/config.toml`）
- DeepSeek Harness：`%DSH_HOME%\cordis.patch.yml`（默认 `%USERPROFILE%\.dsh\cordis.patch.yml`，所有加载该层的 profile 共用）
- GitHub Copilot：`%COPILOT_HOME%\mcp-config.json`（默认 `~/.copilot/mcp-config.json`）
- Grok CLI：`%GROK_HOME%\config.toml`（默认 `~/.grok/config.toml`）
- Grok Desktop：`~/.cursor/mcp.json`
- OpenCode：`~/.config/opencode/opencode.json`
- Pi：`%PI_CODING_AGENT_DIR%\mcp.json`（默认 `~/.pi/agent/mcp.json`，兼容新版 Pi 原生 MCP 与 `pi-mcp-adapter`）

与项目链接的关键区别：

- 全局配置属于本机用户，不提交版本库，且从任意工作目录启动，因此**直接启动固定适配器** `%LocalAppData%\JeekRemoteManager\Mcp\JeekRemoteManagerMcp.exe`（不写 `cwd`、不生成 `JeekRemoteManagerMcp.cmd`，也不写 `AGENTS.md`/`CLAUDE.md`）。Release 不带 `--instance`，Debug 带 `--instance`。
- 写入与移除只合并/摘除 `jeek-remote-manager` 条目，保留文件内其余用户配置；文件彻底为空时删除文件，但**绝不删除**父目录（如 `~/.codex`、`%APPDATA%\Claude`）。
- 单元测试与 Debug MCP 探针通过 `GlobalConfigEnvironment.Isolated` 指向临时目录，不触碰用户真实全局配置。

## Agent 定位与安装

`AgentCliLocator` 在 PATH 之外还探测各家官方安装器的默认位置，因为**子安装器无法更新本进程继承的 PATH**。

兼容约束如下。

- **符号链接/目录联接要解析到真实安装目录**。Codex 独立安装器通过联接暴露 `codex.exe`，而 `codex.exe` 相对自身路径去找 Windows 沙箱助手；经联接启动时那个目录不存在，沙箱命令会报 "program not found"。
- **但 argv[0] 分派型的 shim 不能解析**（例如 mise 的 `codex.exe` → `mise.exe`）：目标二进制按被调用的文件名选择行为，直接启动解析后的路径会丢掉工具身份。
- **桌面协议可用性必须显式检查**。ShellExecute 对任何 URI 都能调用，未注册的 scheme 只会在用户点了之后才失败，所以要先查注册的处理器。注意**打包应用（MSIX/Store）只在 scheme 键下写一个 `URL Protocol` 值**，激活走包清单，没有 `shell\open\command`——所以查处理器命令的那条路对它们一律查不到，得单独判断 scheme 是否已注册。**Claude 桌面版和 Codex 桌面版现在都是这种包**，光查处理器命令会把装好的桌面应用报成没装。
- **Codex 桌面版必须走 deep link，不能走 `codex app [PATH]`**。Windows 上 `codex app` 只是用 PowerShell 找到 MSIX 包的开始菜单 AppID 再 `Start-Process` 它，**不带任何参数**：应用起来了，但停在自己的首页，路径被丢掉。打开工作区的唯一办法是 `codex://threads/new?path=<工作区>`，它在应用没运行时也会把应用拉起来。桌面应用没装时才回退到 `codex app`——那条路会打开应用安装器。
- **提权运行时 Codex CLI 要关掉共享 daemon**。新版 Codex 默认自动拉起共享的 app-server daemon，但拒绝从管理员进程启动它（"start the Windows daemon from a non-elevated terminal"），直接退出。JRM 提权运行时（包括关闭 UAC 的机器——那里所有进程都是提权的，根本没有非提权终端可用）就给 Codex 加 `-c features.daemon_auto_start=false`。不用报错里建议的 `--no-daemon`：旧版 Codex 不认识这个参数会拒绝启动，而未知的 feature 键只会被忽略。非提权时不加，保留 daemon 的会话共享。
- **Grok Build 桌面版**在 Windows 上优先探测 `Grok Build.exe`，并兼容当前官方安装包沿用的 `Cursor.exe` 路径与协议处理器（仅在目标可执行文件实际存在时才认可，防止卸载残留注册表误报）。

探测结果**短暂缓存**：一次探测要走遍 PATH 上所有支持的工具外加注册表，是几百次同步查找，而且原先每次打开面板都在 UI 线程上跑两遍。缓存时间的选择原则是：长到让打开一个 AI 面板期间的多次调用共享一次探测，但**远短于用户跑去下载页或外部控制台安装一趟的时间**——那样装好的 agent 必须在用户回来时就出现，不需要重启应用。探测在锁外进行（几百次文件系统和注册表查找，持锁会把其他调用方全堵在后面）；两个调用方同时探测就都探测，谁的快照胜出都一样新。

`AgentCliInstaller` 跑各家官方的一行安装命令；官方推荐图形安装器的就打开下载页。安装跑在**可见的外部 PowerShell 窗口**里而不是把输出重定向进应用，让用户能直接跟提示、进度和错误互动。

### DeepSeek Harness

- CLI 需要 Node.js ≥ 24.9.0，安装命令为 `npm install -g @deepseek-ai/dsh`。探测 PATH 和 Node 包管理器常用目录中的 `dsh.exe`、`dsh.cmd`。没有内置 TUI，嵌入或外部终端以 `dsh web --port 0` 托管服务，由客户端打开浏览器。
- `Launch.CordisPatchTarget` 引用启用的项目目标 ID，默认 `deepseek-harness`。仅当对应文件（默认 `.dsh/mcp.patch.yml`）包含所需受管块、全部受管块的标记、校验和与生成格式均正确，且外部内容通过检查、无可执行 `!!js` 标签时追加 `--patch`。校验无法证明仓库可信。Desktop 通过 `dsh://open` 唤起，用户手动选择工作区，无法指定新会话。
- `CordisPatch` 为每个 stdio 服务器插入一个 `@deepseek-ai/dsh-mcp-client` 块。名称限 32 个 ASCII 字母、数字、下划线或短横线，改写时附加原名的哈希前缀。沿用客户端审批与工作区指令文件。全局目标使用 `dsh-home`，也可直接配置 `%DSH_HOME%/cordis.patch.yml`。
- 合并通过 YamlDotNet 事件读取 UTF-8 块序列，顶层和 `insert` 序列的元素须为块映射。保留原文、注释和换行。拒绝损坏标记、同名外部条目、带标签的键、显式或重复键、锚点、别名、非空流式集合及非单行简单标量的 `id` / `serverName`。允许外部映射中除 `id`、`serverName`、`insert` 外的 `!!js` 标量值（如 `GITHUB_TOKEN: !!js process.env.GITHUB_TOKEN`），仅保留原文，不执行。此类文件仍可列出和撤销链接，自动启动跳过整个补丁。撤销保留全局父目录。

### T3 Code

T3 Code（Electron，`%LOCALAPPDATA%\Programs\t3code\T3 Code (<渠道>).exe`）是 agent 宿主，底下跑 Claude / Codex 等，所以它**只有 Desktop 一个 surface**，打开的就是同一个工作区。验证过的现状（对应 0.1.0 beta）：

- **`t3code:` 链接带不了本地文件夹**。`t3code://new?...` 只认 `prompt` / `repo`（GitHub `owner/name`）/ `pr` / `provider` / `model`，`t3code://threads/...` 打开已有线程。
- 唯一公开的入口是应用自带的 **`t3 app [PATH]`**：桌面应用启动时把 `t3.cmd` 写进 `%T3CODE_HOME%\bin`（默认 `~\.t3\bin`），它经应用的本地控制管道发 `open-workspace`，应用建项目（已有就复用）并打开线程。**只探测这个位置**，PATH 上裸 `t3` 名字太泛，不认。
- **`t3 app` 只能找正在运行的桌面应用**，应用没开时半秒内报 "Could not reach the T3 Code desktop app"。所以 `T3CodeDesktop` 先试一次，失败就启动桌面 exe（已在运行时第二实例只会把窗口带到前台），再每秒重试到 45 秒。CLI 的报错措辞不是契约，所以**任何失败都走启动+重试**，不按文字判断。从没开过的安装此时还没有 `t3.cmd`，重试时再找。
- **路径不放命令行**：`t3 app` 不带参数时打开当前目录，所以把工作区设为子进程工作目录。`t3.cmd` 是批处理，连接名里的 `&`、`%` 过不了 cmd 的参数解析。
- 启动桌面应用时**工作目录不能是工作区**：长期进程的当前目录会让这个文件夹无法改名或删除。
- 冷启动可能要等十几秒。切换 agent、停止或关闭面板时，`AgentSessionController` 的 `StartAsync`、`StopAsync` 和 `DisposeAsync` 都会在等待进入串行区之前通过 `Advance` **取消待决启动**，避免等到冷启动超时。
- T3 Code 不会给 Claude 传 `--allowedTools`，所以工作区的 `.claude/settings.local.json` 里同时写了 `permissions.allow: ["mcp__jrm-remote"]`——只放行我们这一个服务器，Claude Desktop 同样受益。
- T3 Code 启动 Antigravity 时会按 provider 实例单独设置 `GEMINI_HOME` 到 `%T3CODE_HOME%\userdata\providers\antigravity\<sha256(instanceId)>`，不读 `~/.gemini/config/mcp_config.json`；因此在全局 MCP 目录中单独提供 `Antigravity (T3 Code)` 目标，支持多实例目录同步写入与摘除。
- **T3 Code 兼容衍生宿主与可选 Provider 隐藏**：其他基于 T3 Code 改造的桌面宿主只需在配置中声明 `Probe.Strategy: "t3-code-app"`（`Paths` 中列出私有 `.cmd` 启动器和桌面 `.exe`，`Schemes` 提供协议回退）与 `Launch.Strategy: "t3-code-app"`，即可复用 `T3CodeDesktop` 的冷启动与重试流程，并通过 `t3code_open_check` 的 `provider` 参数验证。私有或可选 Provider 可配置 `HideWhenUnavailable: true`，未检测到时不在 AI 面板显示；关联的全局 MCP 目标可配置 `RequiresProvider`，未检测到对应 Provider 时不在全局 MCP 对话框中显示（已写入过配置的条目仍会显示以便摘除）。

## 远程命令执行

远程命令统一使用 `terminal_run` 和 `terminal_run_batch`。JRM 不检查命令内容、不分类风险，也不弹出命令确认对话框；批量执行保持并发上限和逐连接结果。没有单独的危险命令工具、自动同意设置或生成提示词。

AI 面板不提供“自动执行”开关。生成的 MCP 配置和 CLI 启动参数固定为自动许可 JRM 远程工具；Pi 扩展直接转发调用，不再增加确认。客户端不支持按 MCP 服务器授权时（如 Antigravity、DeepSeek Harness），仍由客户端自身决定是否询问。

### 静默死掉的通道

堡垒机到目标那一跳断了，却不关闭我们这条 SSH channel 时（齐治就会这样，同一条传输上的其他 channel 照常工作），标签页仍显示已连接，但发进去的东西再没有任何回音。命令执行器写下握手后等 10 秒拿不到就绪标记，原本只报 "did not acknowledge"，`terminal_interrupt` 也救不回来，于是每次调用都失败，一直持续到有人手动重连。

所以握手**连一个字节都没换回来**时，再发一次 Ctrl+C，给 5 秒：活着的 shell、菜单或前台程序都会有反应（readline 重绘提示符，菜单重画）；还是一片沉默，就判定通道已死（`TerminalChannelUnresponsiveException`），终端自动重连（堡垒机传输从池里借回来，只开新 channel，通常不需要再过 2FA），然后把这条命令重试一次。重试是安全的：握手没完成，命令本体从来没发出去。每条命令最多重连一次；登录卡在 `#input` 或失败时直接返回原因，不等待。

判据刻意定得很窄：
- 前台程序还开着回显时，打进去的握手文字会被回显，算"有回应"，不会挨 Ctrl+C；只有回显关着（卡住的 heredoc、密码提示）的活 shell 才会走到 Ctrl+C 这一步，而这类状态 Ctrl+C 本来就是正确的恢复手段。它恢复后只报原来的错误，不重连。
- 握手前已在路上的一个包（例如上一条命令结束后的提示符重绘）会让这一次判为"有回应"，只是把识别推迟到下一条命令，不会误判。

`terminal_status` 的 `unresponsive_reconnect_count` 统计自动重连次数；Debug MCP `terminal_unresponsive_channel_check` 在真实连接上用 `SilenceChannelForDebug`（丢弃当前世代通道的所有输出）复现。

## 面板生命周期

- 面板打开时自动启动选中的 agent，不需要用户手动点 Start。
- 每次启动/停止请求都会**递增一个 generation token**，被取代的启动会释放自己的进程。切 ComboBox 切得再快，最后只剩下最后一个。
- 切换到一个装不起来的 agent 时，**旧的会被停掉**并报告为"被替换"而不是"用户停止"。留着旧会话会让另一个 agent 的终端顶在这个 agent 的状态文字下面，而且它的运行态会压掉用户真正需要看到的安装提示。
- 重建运行模式选择器时，**先加入要用的模式再移除旧的**：清空集合会让 ComboBox 的选中项变 null，从而以错误的模式启动。
- 桌面、IDE 和外部终端打开的是用户自己拥有的长期窗口，不是我们管理的会话：它可能已经在跑（此时只是新开一个窗口，我们启动的进程立刻退出），停止面板也**不会**关掉它。
- CLI 提前退出时，先等 ConPTY 送完最后几行错误，再把纯文本错误显示在终端和状态栏——很多 CLI 在 `DataReceived` 接好之前就死了，所以 `ConPtySession` 的最近输出环形缓冲在这里派上用场。
