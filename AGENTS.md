## Design docs

`docs/` holds the design intent and constraints of each mechanism (terminal pipeline, SSH/bastion, MCP surfaces, secrets, storage, AI agents, build/release, debug tooling). Read the relevant one before changing a mechanism, and update it when the intent or a constraint changes. Index: `docs/README.md`.

## Rules

- After finishing a feature or fixing a bug
  - Add any interface it needs for testing to the debug MCP interface.
  - Automatically build and launch the program **as Debug (IL)** (e.g. `Run.cmd` or `dotnet build -p:PublishAot=false`). Only Debug builds get a per-worktree instance id; a Release build shares the bare pipe name and single-instance mutex with the user's installed copy.
    - `Build.cmd` and `Run.cmd` are local IL debug/development scripts (`-p:PublishAot=false`). Official Native AOT release builds use `Publish.cmd` (or CI `BuildAndRelease.yml`).
    - If the program from the current worktree is already running, kill only the process whose executable path matches this worktree, then run it again. Leave Debug instances from other worktrees running.
    - Kill it before **any** build that reaches this project, including `dotnet run` on `Tests\SmokeTest` — that rebuilds `JeekRemoteManager`, and the running app locks files under `bin\`.
    - After stopping the app, also kill leftover `JeekRemoteManagerMcp.exe` adapters. Each holds a named-pipe instance, and once they accumulate the app logs "All pipe instances are busy" and further MCP calls time out.
  - Use the current worktree's Debug MCP (`JeekRemoteManagerDebugMcp.cmd` at the repo root, which starts the fixed per-user `JeekRemoteManagerMcp.exe` with `--surface debug --app <this worktree\bin\JeekRemoteManager.exe>` and forwards stdio to this worktree's named pipe) to test the feature or bug, if anything wrong, try to fix it and test again, until all done.
  - Once verified, automatically commit and push the changes (commit and push `JeekTools.NET` first if it was modified).
- When reading code, logs and the Debug MCP are not enough to locate a problem, use a debugger:
  - Use netcoredbg on the Debug build to set breakpoints, step, and inspect variables; feed it a command script via stdin, and drive the program to the breakpoint through the Debug MCP.
  - Use dotnet-dump to analyze hangs and crashes.
  - Only attach to the current worktree's process, run the session with a timeout, and always detach when done.
- Always use rebase and fast-forward for Git, never merge.
- Use English for commit messages, keeping them to a brief sentence or two stating the purpose without elaborating on implementation details.
- `JeekTools.NET` is a submodule: commit and push it before the parent commit that moves its pointer.
- Do not copy runtime files from the source directory; keep and version-control them directly under the bin directory.

## MCP

Agents talk to a running instance over a Windows named pipe, never a TCP port. There is no loopback HTTP listener, so nothing to allocate or collide over.

- **Stable adapter path.** Agents launch `%LocalAppData%\JeekRemoteManager\Mcp\JeekRemoteManagerMcp.exe` (product configs) or this worktree's root `JeekRemoteManagerDebugMcp.cmd` (not under `bin\`), not `bin\JeekRemoteManagerMcp.exe`. The file under `bin\` is only the build output the app copies to the fixed path on startup; a running agent must not lock it, or rebuilds fail. Do not install the fixed adapter during the build step.
- **Single unified pipe.** Every build listens on a single named pipe (`JeekRemoteManager.Mcp` in Release; suffixed with the worktree instance id in Debug) serving the unified tool registry (`ProductMcpServer` + `DebugMcpServer`, `DebugMcpContract.BuildUnifiedToolList`). Reflection-based `ObjectGraph` tools (`get_value`/`set_value`/`invoke`/`list_members`) were removed for Native AOT compatibility.
- **Debug routing.** `JeekRemoteManagerDebugMcp.cmd` passes `--surface debug --app <this worktree\bin\JeekRemoteManager.exe>` (disabling auto-launch and routing to the worktree's instance id so parallel Debug worktrees never answer for each other). Plain `--surface debug` with no `--app` reaches the installed Release instance on the bare `JeekRemoteManager.Mcp` pipe for diagnosing a user's install. On a Release instance prefer read-only tools (`read_logs`, `visual_tree`, `screenshot`, snapshots); `*_check` probes were written for test instances and may open tabs or change state.
- **Register a tool in two places.** Product: handler in `ProductMcpServer`, schema in `ProductMcpContract`. Debug: handler in `DebugMcpServer`, schema in `DebugMcpContract`. A tool missing from the contract is invisible to clients.
- **Secrets are write-only.** No tool returns a password, a passphrase, or an encrypted blob — only `hasPassword`-style booleans. Build responses from an explicit field whitelist, never by serializing a model, so a field added later cannot leak.
- **Anything that needs the user happens in the GUI.** Secrets the user must type (master password, two-factor) are entered there, never as tool arguments; destructive actions are confirmed there (tree-node deletes are exempt: they go to the Recycle Bin). Activate the window and return a status the agent can poll (`awaiting_user`) rather than blocking a tool call indefinitely.
- Tool work that touches UI state runs on the UI thread through the host's invoker.
