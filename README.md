# Jeek Remote Manager

English | [简体中文](README.zh.md)

A **Windows remote connection & AI-native ops workstation**: manage SSH, RDP, VNC, and local WSL connections in one clean folder tree, with a tabbed SSH terminal, SFTP remote editing, live server monitoring, bastion/TOTP automation, and deep AI Agent / MCP integration.

**Download**: [Windows Installer (install.cmd)](https://github.com/tifish/JeekRemoteManager/releases/download/latest/install.cmd) | [Windows Portable (zip)](https://github.com/tifish/JeekRemoteManager/releases/download/latest/JeekRemoteManager-win-x64.zip)

## Key Features

### Unified SSH, RDP, VNC & WSL Workspace
- **Folder-Tree Connection Hub**: Organize SSH, RDP, VNC (via TigerVNC, auto-installed through winget on first use and tunnelable over SSH), and local WSL distros side by side — with one-click import from **FinalShell**, **SecureCRT**, and **Xshell**.
- **Built-in Tabbed SSH Terminal**: Multi-tab terminal with drag-to-reorder, session logging, ZMODEM (`rz`/`sz`) file transfers, and one-click SSH public key deployment.
- **SFTP Browser & Live Server Monitor**: Browse remote and WSL files, edit remote files in your local editor with automatic upload-back, and watch live CPU, memory, disk, and network stats over SSH.

### Advanced Networking, Bastion & MFA Automation
- **Jump Hosts & Managed Port Forwarding**: Native SSH jump hosts plus local, remote, dynamic (SOCKS), and standalone background loopback port forwards.
- **Bastion Templates & Auto-TOTP MFA**: Reusable bastion login templates with automatic session reuse, plus shared SSH MFA profiles (import Google Authenticator QR codes and auto-fill TOTP codes).
- **Parameterized Remote Scripts**: Define reusable shell scripts with typed parameters and run them across connections in one click.

### Deep AI Agent & Native MCP Integration
- **Operate Terminals & Fleet with Your Favorite AI**: Integrates directly with **Antigravity, Claude, Codex, DeepSeek Harness, GitHub Copilot, Grok, OpenCode, Pi, and T3 Code** — operate the active SSH terminal or launch a global AI Agent across multiple connections, opening prepared workspaces straight in supported desktop apps and IDEs.
- **Built-in Product MCP Surface**: Ships with `JeekRemoteManagerMcp.exe` over Windows named pipes with strict secret isolation (passwords and keys are write-only, never exposed to agents).

### Security, Portable AOT & Dual-Mirror Updates
- **Master-Key Credential Encryption**: Encrypts stored passwords locally with a master key; zero cloud accounts or telemetry.
- **Self-Contained Native AOT**: No .NET installation required, preserves `Config/`, `Connections/`, `Scripts/`, and `Logs/` across in-place upgrades, with automatic CNB/GitHub mirror selection.

## Development

Built with .NET 10 + Avalonia (Windows only). See [docs/README.md](docs/README.md) and [AGENTS.md](AGENTS.md). Run `Run.cmd` for Debug development.

License: [Apache-2.0](LICENSE)
