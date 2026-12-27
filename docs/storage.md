# 存储、设置与导入

涉及 `Services/ConnectionStore.cs`、`SettingsService.cs`、`RemoteScriptStore.cs`、`Models/AppSettings.cs`、三个导入器，以及 JeekTools 的 `SettingsStorage.cs`、`JsonSettingsFile.cs`。

## 连接树

一个连接一个文件，用文件夹树组织，根在活动存储位置的 `Config\Connections` 下。选这个形态而不是单一数据库，是为了让连接可以被单独拷贝、同步、版本控制。

因此有几条约束：

- **文件名是权威的。** `Load` 之后会把内存里的 `Name` 与文件名对齐。
- `Name` 经 `SanitizeName` 过滤掉 Windows 非法字符。这个过滤在每次重命名、保存、复制、文件夹操作里都会跑，所以非法字符集合被提升成查找表而不是逐次扫描 41 元素数组；大多数名字本来就是干净的，此时不构造新字符串。
- 重命名撞上已有的**不同**文件时自动加后缀消歧。
- 文件夹仅改大小写也必须更新磁盘名称，不能用不区分大小写的路径比较判为无操作。Windows 下通过同目录临时名称中转，第二步失败则还原原路径；整个过程属于同一次自身写入。连接文件的原子替换同样保留请求的大小写。
- **`ConnectionId` 是稳定身份**，用于关联机器本地的状态（如 AI 会话历史）。重命名和移动保留它，**复制会生成新的**。老文件在首次加载时补写一个 id。
- 跳板引用仅存 `JumpHostConnectionId`，复用这个稳定身份；显示路径由当前连接树动态解析。改名、移动无需改写依赖它的文件，删除后同名重建不会接管引用。重复 ID 明确报错，不能任选一个节点。跳板旧路径字段不兼容、不迁移。
- SSH MFA 的共享配置放在活动存储的 `Config\SshMfaProfiles` 下，每个稳定 ID 对应一个含名称、加密密钥和验证码输入设置的文件。旧配置里的输入设置缺省时使用标准 SSH 认证提示。连接文件仅保存 `SshMfaProfileId`，随连接复制保留；整体迁移 Config 时配置文件随目录迁移。移除配置后原引用仍保留，编辑器提示配置不可用，同名新配置会获得新 ID。
- 批量导入 SSH MFA 账号会在配置目录的写锁内为每项分配新 ID 和名称。同名项按不区分大小写的规则添加数字后缀。写入失败时清理本批已写入的文件。
- `ReadTree()` 一次性读完整棵树，且**设计成可以在工作线程上调用**。原先逐个文件内联加载意味着每次重建都在 UI 线程上读取并反序列化每个连接——目录放在网络盘或同步盘上时非常明显。
- **同步重建靠缓存变便宜，而不是改成异步。** 重命名、移动、粘贴、保存之后要立刻选中新节点，所以这些用户动作仍在 UI 线程上同步 `ReloadTree`。代价在于原先每次都要重读、重新解析全部连接文件。现在 `ConnectionStore` 按"路径 + 大小 + 修改时间"缓存每个文件的**文本**：目录枚举本身就带回大小和时间，没变的文件不再打开，只读变了的那几个。缓存的是文本而不是解析后的对象——编辑器会就地修改 `Connection`，每次读取都必须发出新实例。回归检查是 Debug MCP 的 `connection_tree_read_cache_check`。
- 不可读/格式错误的文件被跳过，不中断整棵树。
- **删除进回收站。** `DeleteFile`/`DeleteFolder` 经 `RecycleBin`（`SHFileOperation` + `FOF_ALLOWUNDO`，不带任何 shell UI）移入回收站，手工删除和 MCP 删除走同一条路。可恢复是 MCP 删除不需要确认的前提；不支持回收站的位置（部分网络盘）上 Windows 会直接删除。
- **区分"自己的写"和"外部改动"靠已读取的指纹，不靠时间窗。** `KnownSignature` 是"树当前反映的磁盘状态"的指纹（根下每个文件的相对路径 + 大小 + 修改时间、每个文件夹的相对路径，只读元数据）。`ReadTree` 前后各算一次，一致且期间没有自身写入才采用；`OwnWrite` 在写入开始和结束时使指纹失效，不能认领整个写后目录，因为外部修改也可能落在写入期间。只有真正读取了树才能再次确认同步。监视器的防抖到期时在后台比较实时指纹；用户动作或 MCP 已显式重建树时，监听器仍跳过重复重载。
  - 原先的做法是"自己写盘后 1 秒内的事件全部丢弃"。连接目录在 Syncthing 同步盘上，落在这 1 秒里的外部改动会被一起丢掉，树一直停在旧状态。回归检查是 Debug MCP 的 `connection_external_change_check`。
  - 批量写（改主密码后的重新加密）用 `RunBatch` 包起来，写入期间不扫描指纹，结束后由下一次树读取确认磁盘状态。`connection_external_change_check` 也检查批量写入中途的外部文件最终出现在树中。
  - 便携模式下漫游设置文件同理按**内容**判断（`RoamingFileMatchesLastSave`），不按时间。
  - **自动保存例外。** 编辑器写回的是树里已就地更新的那个 `Connection`，走 `SaveEdit`：写前指纹等于 `KnownSignature`（树此前已同步），且写后与写前的差异只落在本次写的那个文件上，才采用写后指纹，监视器到期比对一致即跳过重载。改名、或写入前后出现任何其他差异，仍置空走重读。多选批量编辑走 `SaveEdits`，遵循同一约束：仅当差异全部落在本次写入的这批文件上时才采纳写后指纹，从而保留树的多选状态。跳过重载后"最近使用"里的独立副本由 `RefreshRecentCopiesOf`（或批量刷新）单独重建，否则从那里启动会用旧数据。
  - 仍会发生的重建（改名、外部改动）若重新选中的是同一文件且内容与正在编辑的一致（`ConnectionStore.ContentEquals`），编辑器只改挂到新节点上，不重建；重建期间 TreeView 短暂回推的 null 选中也被忽略。否则用户正在输入的框会失去焦点。回归检查是 Debug MCP 的 `editor_reload_focus_check`。

## 本机与漫游数据清单

`SettingsService` 复用 `JeekTools` 的 `SettingsStorage` 与 `JsonSettingsFile`：

- **机器本地数据**（`%LOCALAPPDATA%\JeekRemoteManager\Config` 及同级目录）：面板布局尺寸、编辑器路径、AI 运行模式、生成的 `AgentWorkspaces`、连接本地历史等。
- **可漫游数据**（活动 `Config` 目录）：通用偏好、`Connections\` 连接树、`SshMfaProfiles\`、用户脚本套件与可选的 `Agents.json`。

### AI Agent 覆盖配置

AI Agent 的 ACP / CLI 配置默认由 `JeekTools.Agents` 统一管理并存放在跨应用共享目录 `%APPDATA%\JeekTools\Agents\`（可通过环境变量 `JEEKTOOLS_AGENTS_DIR` 重定向），每个 Agent 独立保存为 `<id>.json`（可选 `_settings.json` 存全局开关与 MCP 目标），仅改写内容变化的文件并忽略 `.sync-conflict-*` 冲突副本，便于在多台设备间同步（如 Syncthing）以及多款 JeekTools 应用并发读写；活动配置根下的可选 [`Agents.json`](ai-agents.md#配置与扩展) 仍作为应用级顶层覆盖层生效并随 Config 目录迁移。界面编辑只写入相对默认值的差量与自定义 Provider，恢复默认时自动删除对应文件。文件能指定本地程序、环境变量、安装命令和全局写入位置，只应使用可信来源。生成的 AgentWorkspaces 始终保留在机器本地。

### 三方合并与迁移注意点

- **`baseline` 必须克隆**：`Settings` 会从合并结果重建，未克隆的 `baseline` 会与它共享 `List`/`Dictionary` 实例，导致下次保存比较不出差异而静默丢弃修改。
- **一次性单向迁移**：部分旧键从漫游文件搬到机器本地文件；启动时对机器文件尚未定义的已迁移键从漫游文件单向采纳，且 `baseline` 保持迁移前盘上状态，确保紧接着的保存把采纳值合并写盘。
- **目录迁移保留身份**：跨存储模式迁移（`SettingsService.MoveConfigRoot`）完整保留连接文件中的 `ConnectionId`（与普通复制连接生成新 ID 不同）。

## 远程脚本存储

脚本套件是目录：一个 `params.conf` 声明参数（名字、类型、默认值、枚举选项），若干 `.sh` 脚本文件。有两个根：应用内置的和用户的。

`SaveSuite` 的合并语义是刻意的：**参数在提供时整体替换套件定义，脚本按文件名合并**——调用方（尤其是 MCP 工具）可以只更新一个文件而不用把整套重发一遍。

## 导入器

三个导入器（FinalShell、SecureCRT、Xshell）共享同一个形状：递归遍历源目录，保留相对文件夹布局，同名文件夹合并进已有文件夹，重名连接由 `ConnectionStore.Save` 自动加后缀。

各自的存储格式差异和密码处理见 [凭据保护](secrets.md)。
