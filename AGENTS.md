## Design docs

`docs/` holds the design intent and constraints of each mechanism (terminal pipeline, SSH/bastion, MCP surfaces, secrets, storage, AI agents, build/release, debug tooling). Read the relevant one before changing a mechanism, and update it when the intent or a constraint changes. Index: `docs/README.md`.

## Project Conventions

- **Build & publish scripts**: `Build.cmd` and `Run.cmd` are local IL dev/debug scripts (`-p:PublishAot=false`); official Native AOT release builds use `Publish.cmd` (or CI `BuildAndRelease.yml`). Always use Debug IL (`Run.cmd`) for feature testing so the process uses a per-worktree instance id instead of colliding with an installed Release instance.
- **Pre-build cleanup**: Kill this worktree's running `JeekRemoteManager.exe` before any build that touches the main project, including `dotnet run` on `Tests\SmokeTest` and `dotnet test Tests\JeekRemoteManager.Tests` (they rebuild into `bin\`). Leave other worktrees running.
- **Adapter cleanup**: After stopping the app, also kill leftover `JeekRemoteManagerMcp.exe` processes so stale pipe instances do not trigger "All pipe instances are busy" timeouts.
- **MCP routing & Release diagnostics**: Test this worktree through root `JeekRemoteManagerDebugMcp.cmd` (`--surface debug --app <this worktree\bin\JeekRemoteManager.exe>`). To diagnose an installed Release instance, invoke the fixed adapter with `--surface debug` (no `--app`) to hit the bare `JeekRemoteManager.Mcp` pipe, and stick to read-only tools (`read_logs`, `visual_tree`, `screenshot`, `*_snapshot`) rather than state-mutating `*_check` probes.
- **MCP registration & exemptions**: Product tools live in `ProductMcpServer` + `ProductMcpContract`; debug tools live in `DebugMcpServer` + `DebugMcpContract` (merged by `DebugMcpContract.BuildUnifiedToolList` on the single unified pipe). Tree-node deletions (`connection_delete` / `folder_delete`) move items to the Recycle Bin and are exempt from GUI confirmation; `terminal_run` / `terminal_run_batch` execute directly without confirmation.
- **Submodule & runtime files**: `JeekTools.NET` is a submodule; runtime files live directly under `bin\` and are version-controlled rather than copied from source directories.
