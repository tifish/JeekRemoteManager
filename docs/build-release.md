# 构建、发布与自动更新

涉及 `Build.cmd`、`Run.cmd`、`Publish.cmd`、`Launch.ps1`、`install.cmd`、`.github/workflows/BuildAndRelease.yml`、`.github/workflows/installer.yml`、`JeekRemoteManager.csproj`、`Services/AutoUpdateService.cs`，以及 `JeekTools.NET/Update/`（`AppUpdateClient.cs`、`SelfUpdateApplier.cs`、`SourceSpeedSelector.cs`、`PackageDownloader.cs`）。

## 版本号 = 提交数

CI 和 `Publish.cmd` 用 `git rev-list --count HEAD` 算出提交数，作为程序集主版本号烤进 Release 构建（`-p:Version=<count>.0.0`），同时由 `write-update-manifest.py` 写进随发布上传的 `latest.json`。开发构建默认是 `0.0.0.0`，且 Debug 构建默认跳过自更新。

## 三个构建/发布脚本的分工

日常开发与调试一律用 **IL 版本**（`-p:PublishAot=false`，快编且保留 PDB/调试信息）；**正式发布版本必须使用 Native AOT**（`-p:PublishAot=true`，自包含免装 .NET 运行时）。

| 脚本 | 形态 | 用途与行为 |
| --- | --- | --- |
| `Build.cmd [Debug\|Release]` | **IL**（默认 `Debug`） | 停掉本 worktree 运行中的实例，清理 `bin\` 下的陈旧 DLL/JSON，以 `-p:PublishAot=false` 编译到 `bin\` 并附带发布 `JeekRemoteManagerMcp.exe` |
| `Run.cmd [Debug\|Release]` | **IL**（默认 `Debug`） | 停掉本 worktree 实例，以 `-p:PublishAot=false` 编译到 `bin\`，通过 `Launch.cmd` 启动 |
| `Publish.cmd [version]` | **Native AOT**（必须 Release） | 以 `-c Release -r win-x64 -p:PublishAot=true` 发布到 `publish\`，复制 `bin\Data`，剔除 `*.pdb`/`*.lib`，产出与 CI 一致的正式发布目录 |

**给 agent 做功能测试时始终用 Debug IL 构建（`Run.cmd`）**——只有 Debug 构建带按 worktree 区分的实例 id；Release 构建和用户已安装的实例共用裸管道名与单实例互斥体。

`Build.cmd` / `Run.cmd` 只杀"由本 worktree 构建出来的那个进程"（比较可执行文件完整路径）并等待其退出，其它 worktree 的 Debug 实例**故意保留**，用于并排验证。

**任何触及本工程的构建之前都必须先停掉本 worktree 运行中的应用**，包括 `dotnet run` 跑 `Tests\SmokeTest`——那会重新构建 `JeekRemoteManager`，而运行中的应用会锁住 `bin\` 下的文件。

`Launch.ps1` 通过 WMI 的 `Win32_Process.Create` 启动，**目的是跳出 Grok Build 的 kill-on-close job object**（只有 Grok 有这个问题，但这条路径对所有 agent 都能用）。

## MCP 适配器随构建发布

`JeekRemoteManager.csproj` 里有两个 target（`PublishJeekRemoteManagerMcpAfterBuild` 和 `PublishJeekRemoteManagerMcpAfterPublish`），把 `Tools/JeekRemoteManagerMcp` 发布到同一输出目录（IL 构建发单文件，Native AOT 发布同样以 AOT 发布），**保证任何打包都不会漏掉它**（CI 和 `Publish.cmd` 都有显式检查：缺少 `JeekRemoteManagerMcp.exe` 直接失败）。

覆盖之前先把已存在的 exe **改名**（Windows 允许重命名正在运行的映像），这样残留的适配器进程不会让主工程构建失败。改名后的 `.old` 文件尽力删除。

再次强调：`bin\JeekRemoteManagerMcp.exe` 只是构建产物，**应用启动时才把它安装到固定的每用户路径 `%LOCALAPPDATA%\JeekRemoteManager\Mcp\JeekRemoteManagerMcp.exe`**，构建步骤里不安装。

## 发布流程（CI）

`.github/workflows/BuildAndRelease.yml` 的执行流程如下。

1. 两个 Windows 作业从同一提交的完整历史计算版本号，优先使用预装的稳定版 .NET 10 SDK，缺失时安装。测试和 AOT 分开缓存 NuGet 包。
2. 测试作业以 `-c Release -p:PublishAot=false` 跑**单元测试**、**SmokeTest**，以及基于 `install.cmd` 的 **`Tests\InstallCopyTest.ps1`**。
3. 并行的打包作业执行 **Native AOT 发布**（`dotnet publish -c Release -r win-x64 -p:PublishAot=true -o publish`），校验 `publish\JeekRemoteManagerMcp.exe` 存在，复制 `bin\Data`，剔除 `*.pdb` / `*.lib`，打包 `JeekRemoteManager-win-x64.zip`。
4. PR 只测试和打包。推送到 `main` 或手动运行 `main` 时，两个作业都成功后，发布作业下载打包作业生成的原始 ZIP，由 `JeekTools.NET/Update/scripts/write-update-manifest.py` 生成含 SHA-256 与变更日志的 `latest.json`，发布到 GitHub 固定标签 `latest`（资产为 `JeekRemoteManager-win-x64.zip`、`latest.json`、`install.cmd`），并同步到腾讯 CNB 镜像（`sync-cnb-release.py`）。`.github/workflows/installer.yml` 单独校验 `install.cmd` 编码规范并在变动时同步。

用固定标签 `latest` 而不是版本号标签，是为了让下载地址永远稳定，安装脚本和自动更新都能写死。

## 自动更新

自动更新通过 `JeekTools.Update`（`AppUpdateClient` + `SourceSpeedSelector` + `PackageDownloader` + `SelfUpdateApplier`）实现：**先检查 `latest.json`、测速选源、下载并校验 SHA-256、解压暂存到 `%LOCALAPPDATA%\JeekRemoteManager\Update`，最后拉起暂存包里的 `JeekRemoteManager.exe --apply-update` 完成文件替换与重启**。失败的下载永远不会破坏现有安装。

几个设计点：

- **Debug 实例默认不自更新。**
- 替换时只镜像程序文件，保留根目录的 `Config`、`Connections`、`Scripts`、`Logs`，仍同步内置的 `Data/Scripts` 并清理旧版运行时残留。
- 暂存目录放在 `%LOCALAPPDATA%\JeekRemoteManager\Update` 而非系统 temp；同一次应用会话内如果用户推迟安装，`_stagedExePath` 与 `_stagedVersion` 匹配远端版本时直接复用已暂存的包；下次启动时 `AutoUpdateService.CleanUp()` 会清理已完成或遗留的暂存文件。
- 双源下载（腾讯 CNB + GitHub）：首次并行测速（默认采样 64 KB～1 MB，超时仍计入已收字节），下载校验成功后记录首选源缓存到 `%LOCALAPPDATA%\JeekRemoteManager\update-source.json`；失败或持续低速时自动切到备用源。
- Debug MCP 的 `auto_update_mirror_check` 报告 CNB 与 GitHub 各源的采样字节数、超时与吞吐；`auto_update_stage_check` 在隔离目录走真实 manifest → 下载 → 校验 → 解压流程，不触发 Debug 应用自更新。
- 排查“命令行下载快、程序内慢”时要核对代理的进程规则，应用不擅自改用户的代理配置。

## 安装

`install.cmd` 是独立的单文件安装器（纯 ASCII 批处理头 + UTF-8 无 BOM 内嵌 PowerShell，`.editorconfig` 为其单独指定 `charset = utf-8`）：

- 自动并行读取腾讯 CNB 和 GitHub 的 `latest.json`，测速选择较快镜像下载 `JeekRemoteManager-win-x64.zip` 并校验大小与 SHA-256。
- 安装到 `%LOCALAPPDATA%\Programs\JeekRemoteManager` 并创建开始菜单与桌面快捷方式，**不写任何注册表项**。卸载 = 退出应用 + 删目录 + 删快捷方式。
- 因为正式版是自包含 Native AOT，不再需要 `.NET 10` 安装引导脚本（旧 `install.ps1`、`bin/Setup.cmd`、`bin/dotnet-install.ps1` 已移除）。
- 安装与升级时保留根目录 `Config`、`Connections`、`Scripts`、`Logs`，同步更新 `Data\Scripts` 并清理已移除的旧内置脚本套件，同时清理旧版非 AOT 遗留的顶层 DLL/JSON 及 `Libs`/`runtimes`/`Runtime`/`lib`/`ref` 目录。`Tests\InstallCopyTest.ps1` 直接提取并验证 `install.cmd` 的这段真实逻辑。

## 子模块

`JeekTools.NET` 是 submodule。**先提交并推送它，再提交父仓库里移动指针的那次提交。**

## 其它约定

- Git 一律 rebase + fast-forward，不用 merge。
- 提交信息用英文，一两句话说明目的，不展开实现细节。
- 运行时文件不从源目录拷贝，直接放在 `bin` 目录下并纳入版本控制。
