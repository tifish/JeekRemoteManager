# Jeek Remote Manager

[English](README.md) | 简体中文

面向 Windows 的 **一站式远程连接与 AI 原生运维工作台**：在一个清晰的目录树里集中管理 SSH、RDP、VNC 与本地 WSL，内置多标签 SSH 终端、SFTP 远程直编、实时服务器监控、堡垒机/TOTP 自动登录，并深度集成主流 AI Agent 与 MCP 接口。

**下载**：[Windows 一键安装 (install.cmd)](https://cnb.cool/tifish-dev/JeekRemoteManager/-/releases/download/latest/install.cmd) | [Windows 便携版 (zip)](https://cnb.cool/tifish-dev/JeekRemoteManager/-/releases/download/latest/JeekRemoteManager-win-x64.zip)

## 核心特色

### SSH / RDP / VNC / WSL 一体化管理
- **目录树集中管理与无缝迁移**：统一组织 SSH、RDP、VNC（首次使用通过 winget 自动安装 TigerVNC，支持走 SSH 隧道）和本地 WSL 发行版；支持直接从 **FinalShell、SecureCRT、Xshell** 导入连接。
- **内置多标签 SSH 终端**：支持标签拖拽排序、会话日志记录、ZMODEM（`rz`/`sz`）文件传输以及一键向远端部署 SSH 公钥。
- **SFTP 远程直编与实时监控**：浏览远端或 WSL 文件并调用本地编辑器直接编辑、保存自动回传；内置基于 SSH 的实时服务器资源监控面板（CPU、内存、磁盘、网络）。

### 跳板机、端口转发与堡垒机/二次验证自动化
- **灵活的网络隧道**：完整支持 SSH 跳板机、本地/远程/动态端口转发，以及独立托管的后台环回端口转发。
- **堡垒机模板与自动 TOTP**：支持共享堡垒机登录模板与自动会话复用，并可维护共享 SSH 二次验证配置（导入 Google Authenticator 二维码，登录自动填写 TOTP 验证码）。
- **参数化远程脚本**：定义带参数的可复用脚本，在目标连接上一键批量执行。

### 深度集成主流 AI Agent 与原生 MCP
- **让 AI 直接协助运维**：内置接入 **Antigravity、Claude、Codex、DeepSeek Harness、GitHub Copilot、Grok、OpenCode、Pi、T3 Code**，既可操作当前 SSH 终端，也可通过全局 AI Agent 管理软件并跨多个连接协同作业；支持直接拉起桌面应用或 IDE 打开准备好的工作区。
- **安全隔离的 MCP 接口**：随包提供 `JeekRemoteManagerMcp.exe`（命名管道通信），严格遵循凭据只写原则，绝不向 Agent 暴露密码或私钥。

### 本地加密、Native AOT 与自动更新
- **主密钥本地加密**：使用主密钥加密保存连接凭据，无云账号、无追踪。
- **免装运行库、升级保数据**：Native AOT 独立发布，免装 .NET 运行时，覆盖更新严格保留 `Config/`、`Connections/`、`Scripts/`、`Logs/` 用户目录，内置腾讯 CNB / GitHub 双源测速自更新。

## 开发

基于 .NET 10 + Avalonia 开发（仅支持 Windows），设计文档见 [docs/README.md](docs/README.md)，开发规范见 [AGENTS.md](AGENTS.md)。运行 `Run.cmd` 启动 Debug 版。

许可证：[Apache-2.0](LICENSE)
