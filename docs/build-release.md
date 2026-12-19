# 构建、发布与自动更新

涉及 `Build.cmd`、`Run.cmd`、`Publish.cmd`、`Launch.ps1`、`install.cmd`、`.github/workflows/BuildAndRelease.yml`、`.github/workflows/installer.yml`、`JeekRemoteManager.csproj`、`Services/AutoUpdateService.cs`，以及 `Tests/InstallCopyTest.ps1`。

## 三个构建/发布脚本的分工

日常开发与调试一律用 **IL 版本**（`-p:PublishAot=false`，快编且保留 PDB/调试信息）；**正式发布版本必须使用 Native AOT**（`-p:PublishAot=true`，自包含免装 .NET 运行时）。

| 脚本 | 形态 | 用途与行为 |
| --- | --- | --- |
| `Build.cmd [Debug\|Release]` | **IL**（默认 `Debug`） | 停掉本 worktree 运行中的实例，清理 `bin\` 下的陈旧 DLL/JSON，以 `-p:PublishAot=false` 编译到 `bin\` 并附带发布 `JeekRemoteManagerMcp.exe` |
| `Run.cmd [Debug\|Release]` | **IL**（默认 `Debug`） | 停掉本 worktree 实例，以 `-p:PublishAot=false` 编译到 `bin\`，通过 `Launch.cmd` 启动 |
| `Publish.cmd [version]` | **Native AOT**（必须 Release） | 以 `-c Release -r win-x64 -p:PublishAot=true` 发布到 `publish\`，复制 `bin\Data`，剔除 `*.pdb`/`*.lib`，产出与 CI 一致的正式发布目录 |

- 给 agent 做功能测试时始终用 Debug IL 构建（`Run.cmd`）——只有 Debug 构建带按 worktree 区分的实例 id；Release 构建和用户已安装的实例共用裸管道名与单实例互斥体。
- `Build.cmd` / `Run.cmd` 只按完整路径结束本 worktree 进程并等待退出，保留其他 worktree 的 Debug 实例用于并排验证。
- 任何触及本工程的构建前都必须先停掉本 worktree 运行中的应用，包括 `dotnet run` 跑 `Tests\SmokeTest`（会重新构建主工程并触及 `bin\`）。
- `Launch.ps1` 通过 WMI 的 `Win32_Process.Create` 启动，用于跳出 kill-on-close job object。

## MCP 适配器随构建发布

- `JeekRemoteManager.csproj` 通过 `PublishJeekRemoteManagerMcpAfterBuild` 与 `PublishJeekRemoteManagerMcpAfterPublish` 将 `Tools/JeekRemoteManagerMcp` 发布到同一输出目录（IL 构建发单文件，Native AOT 发布同样以 AOT 发布）；CI 与 `Publish.cmd` 显式校验 `JeekRemoteManagerMcp.exe` 存在，缺失直接失败。
- 覆盖前先把已有 exe 改名并尽力清理 `.old`，避免残留适配器进程锁死构建输出。

## 发布流程（CI）

`.github/workflows/BuildAndRelease.yml`：

1. 测试作业以 `-c Release -p:PublishAot=false` 运行单元测试、`SmokeTest` 与基于 `install.cmd` 的 `Tests\InstallCopyTest.ps1`；测试与 AOT 打包作业分开缓存 NuGet 包。
2. 打包作业执行 Native AOT 发布（`dotnet publish -c Release -r win-x64 -p:PublishAot=true -o publish`），校验 `publish\JeekRemoteManagerMcp.exe` 存在，复制 `bin\Data`，剔除 `*.pdb` / `*.lib`，打包 `JeekRemoteManager-win-x64.zip`。
3. 推送到 `main` 且双作业通过后，发布 `JeekRemoteManager-win-x64.zip`、`latest.json`、`install.cmd` 到固定 `latest` Release 并同步 CNB 镜像；`.github/workflows/installer.yml` 单独校验 `install.cmd` 并在变动时同步。

## 自动更新

基于 `JeekTools.Update` 接入，本仓库特有约定：

- 替换时仅镜像程序文件，保留根目录的 `Config`、`Connections`、`Scripts`、`Logs`，同步内置 `Data/Scripts` 并清理旧版运行时残留。
- 暂存目录为 `%LOCALAPPDATA%\JeekRemoteManager\Update`，首选源缓存为 `%LOCALAPPDATA%\JeekRemoteManager\update-source.json`；同一会话内推迟安装时，若 `_stagedExePath` 与 `_stagedVersion` 匹配远端版本则直接复用。
- Debug MCP 探针：`auto_update_mirror_check` 报告 CNB 与 GitHub 采样字节数、超时与吞吐；`auto_update_stage_check` 在隔离目录走完整 manifest → 下载 → 校验 → 解压流程。
- 排查“命令行下载快、程序内慢”时核对代理的进程规则，应用不修改用户代理配置。

## 安装

`install.cmd` 为单文件安装器（纯 ASCII 批处理头 + UTF-8 无 BOM 内嵌 PowerShell，`.editorconfig` 为其单独指定 `charset = utf-8`）：

- 安装到 `%LOCALAPPDATA%\Programs\JeekRemoteManager` 并创建开始菜单与桌面快捷方式，不写注册表；卸载只需退出应用并删除目录与快捷方式。
- 正式版为 Native AOT 自包含，无需 `.NET 10` 引导脚本（旧 `install.ps1`、`bin/Setup.cmd`、`bin/dotnet-install.ps1` 已移除）。
- 安装与升级时保留根目录 `Config`、`Connections`、`Scripts`、`Logs`，同步更新 `Data\Scripts` 并清理已移除的旧内置脚本套件，同时清理旧版非 AOT 遗留的顶层 DLL/JSON 及 `Libs`/`runtimes`/`Runtime`/`lib`/`ref` 目录；`Tests\InstallCopyTest.ps1` 直接提取并验证 `install.cmd` 中的这段真实逻辑。
