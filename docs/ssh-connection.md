# SSH 连接、认证与传输复用

涉及 `Services/SshConnectionFactory.cs`、`SshHostKey.cs`、`KnownHostsStore.cs`、`SharedSshClient.cs`、`PublicKeyInstaller.cs`、`ConnectionLauncher.cs`、`VncViewer.cs`、`WslDistroService.cs`。

## 认证：一条路径，两个调用方

交互式终端和非交互式脚本执行器共用 `SshConnectionFactory.Build`，目的是不让两条认证路径产生行为差异。凭据用主密码解密后以编程方式提交，用户平时不用输任何东西。

### 尝试顺序

1. **显式私钥**（带可选口令）。
2. **存储的密码**。很多 sshd 只通过 PAM/keyboard-interactive 暴露密码认证，所以 KI 方法总是挂在后面。
3. **没有密码时**才回退到 ssh-agent / Pageant 身份，再到 `~/.ssh` 下的默认密钥名——照 OpenSSH 客户端的约定。

第 3 条为什么要用"没有密码"来把门：一个确实使用密码的连接如果被额外撒一堆密钥尝试，可能撞上服务器的 `MaxAuthTries`。

**私钥配置错误必须报出来**，即使另一种方法能把连接带起来。默默回退到密码或 agent 密钥，意味着一条坏掉的密钥路径会一直藏着，直到某天它是唯一剩下的凭据，然后在连接时失败且没有任何历史记录。

ssh-agent 查询跑在有超时的工作线程上：agent 缺失或无响应不能拖住整个连接，而且必须在超时内**物化**结果，不能等到后面 `AddRange` 时才真正做 IPC。

### keyboard-interactive 的安全规则

这是整个认证里最需要小心的部分。匹配英文单词 "password" 只是启发式——非英文 locale 的服务器会问"密码"或"Passwort"，提示文本完全取决于 PAM 怎么配。关键词是强线索。未选择自动 TOTP 的连接还允许用密码回答单个未标注的隐藏提示。

但有两类提示**永远不用密码回答**：

- **回显的提示**。那是在问用户名或 OTP，把密码送过去等于写进服务器日志。
- **任何读起来像第二因子的东西**。MFA 第二轮通常就是一个隐藏的 "Verification code:"，形状和"未标注密码挑战"一模一样。把密码当验证码提交会认证失败并消耗一次锁定计数。所以二次因子措辞被直接拒绝，并且**一旦本次会话里已经提交过密码，未标注隐藏提示的兜底逻辑就失效**——密码已经发出去了，后面再来的隐藏提示是下一个因子，不是第一个的重试。

二次因子的措辞列表是**刻意具体**的：自动 TOTP 只匹配明确的验证码/OTP 措辞，而 `"passcode"` 等模糊的第二因子措辞会拒绝自动填充密码并交由用户手工输入，避免既把普通密码误填进验证码框、也避免误把非 TOTP 提示当成 TOTP 自动提交。

### 共享 TOTP 配置

点击连接面板标题栏中「更多操作」左侧的「SSH 二次验证配置」图标维护名称和设置密钥，在各 SSH 连接的「SSH 二次验证」下拉框选择配置。多个连接可以引用同一个配置 ID，改名和替换密钥无需改写连接。复制连接会保留这个引用。连接与每一级跳板机分别使用自己选定的配置；已有认证传输继续复用，验证码在下一次新拨号时生成。

接受 Base32 设置密钥和 `otpauth://totp/` 链接。[RFC 6238](https://www.rfc-editor.org/rfc/rfc6238.html) 的默认值是 SHA-1 和 30 秒步长，纯 Base32 使用 6 位验证码。链接可指定 SHA-1、SHA-256、SHA-512、6 或 8 位以及生成周期。[设置链接格式](https://github.com/google/google-authenticator/wiki/Key-Uri-Format)

管理窗口显示所选配置的当前验证码和刷新倒计时。双击配置条目或点击「复制」时，按当时的验证码周期重新生成并写入剪贴板。点击「编辑」可修改选中的配置。

添加或编辑配置时可以打开二维码图片，也可以直接粘贴截图。应用在本地识别单账号的设置二维码和 Google Authenticator 的迁移二维码。添加时遇到含多个 TOTP 账号的二维码，可以勾选任意几项并一次导入。编辑已有配置时，从二维码中选择一个账号更新该配置的密钥。分成多张的导出可逐张打开，每张包含的账号可独立导入。HOTP 条目会从选择列表中略过。[Google Authenticator 账号转移说明](https://support.google.com/accounts/answer/1066447)

「验证码输入时机」默认为「自动识别常见提示」，无需额外配置即可自动应答 SSH 认证和终端中的常见 TOTP 提示（包括 `Verification code`、`2nd Password`、`OTP`、`验证码`、`动态口令`、`二次密码` 等；终端自动匹配要求剥离控制序列后的最后一条非空行以 `:`/`：`/`?`/`？` 结尾，避免把含 `2fa`/`mfa` 的主机名提示符或横幅误判为验证提示）。当默认识别不覆盖某台特殊主机时，可直接在编辑框中改为「匹配自定义提示文本」（不区分大小写的字面子串匹配，用于 SSH 认证提示或终端最后一条非空行）或「SSH 终端打开后立即输入」（新拨号的 shell 打开后直接提交验证码和回车）。若本次目标 SSH 认证已经提交 TOTP，终端阶段无需再次输入。复用已认证传输的附加通道按其原有的登录命令执行。

匹配到终端提示后，等待输出安静 300 毫秒，再生成并提交当时有效的验证码。终端提交验证码后，登录序列等待远端回应再继续。单独回显的星号不算回应。若远端再次显示验证提示，流程停在手动输入，等用户提交后再检查回应；后续登录命令继续等待。默认自动识别模式下登录命令为空时，会短暂等待初始终端输出稳定：若出现常见验证提示则自动提交并等待远端确认，若是普通 shell 提示符则直接就绪而不卡在等待输入。

同一实例的多个终端共享配置的提交记录。某期验证码已经由终端自动提交时，快速关闭标签页并重新连接会等待下一期再自动输入。终端显示等待提示，并允许手动输入。应用只在内存里记录周期的到期时间。

使用终端二次验证的新 TCP 连接在完成验证后可进入[会话池](bastion-login.md#会话池)。后续打开优先借用已有容量的传输。只有实际出现匹配的终端提示时，复用通道才会自动应答。

未知或回显的 SSH 认证提示、明确的短信／邮件／推送／恢复码提示、同一轮的多个候选，以及服务器在 SSH 认证时再次询问的验证码都交给 GUI。配置缺失、读取失败或密钥无法解密时也可手动输入。已选择配置的连接只对明确的密码提示自动填密码，避免把主凭据发给措辞不明的二次验证提示。

未自动应答的提示通过调用方传入的 `SshDialOptions.PromptUser` 交给 GUI 对话框。**必须抛异常而不是返回 null 的 Response**，否则 SSH.NET 会冒出一个无法阅读的 `ArgumentNullException`。Debug MCP 的 `ssh_mfa_check` 使用隔离编辑器和可选的回环 SSH 夹具验证共享配置及认证流程。

## 主机密钥信任

SSH.NET 没有内置的 host key 校验，默认信任所有主机。`KnownHostsStore` 补上 TOFU（首次见到即信任并保存）+ 后续不匹配检测，等价于 OpenSSH 的 `known_hosts`。

- 存在**机器本地**设置文件旁边——主机信任是每台机器自己的决定。应用用 `KnownHostsStore.Default`；它是按文件的实例，测试和探针在临时文件上建自己的实例，不再去改运行中应用正在用的路径。
- 首次见到的密钥自动信任并保存；已记住的密钥发生变化时，必须由 `onMismatch` 回调（GUI 对话框）确认才替换。
- `Forget(host, port)` 等价于 `ssh-keygen -R`：下次连接按新主机处理，而不是继续报不匹配。
- **每一条自己拨号的传输都要挂 `SshHostKey.Attach`**，不只是终端。文件浏览器的 `SftpSession` 另开一条连接，漏挂就等于对那条连接关掉了校验，凭据会交给任何冒名应答的主机。后台拨号遇到不匹配直接拒绝，不弹替换对话框——替换是终端连接的事。回归检查是 Debug MCP 的 `sftp_host_key_check`（默认打本机 WSL sshd 测试环境）。
- **记住密钥族，并在协商时优先提供它。** 服务器通常同时持有 ed25519 / ecdsa / rsa 几把密钥，出示哪把取决于客户端的算法排序。排序一变（SSH.NET 升级、服务器删了某个算法），服务器出示的是另一把**合法**的密钥，指纹对不上就会误报"密钥已变更"。所以和 OpenSSH 一样，`SshHostKey.Attach` 在拨号前把该主机记住的密钥族（`rsa-sha2-256/512` 归为 `ssh-rsa`，证书算法归到它认证的那个族）挪到 `HostKeyAlgorithms` 最前面。
- **不匹配的判定仍然与密钥族无关。** 换了一族的密钥绝不静默信任——冒名者自己决定出示什么，按族分别 TOFU 等于给它开了后门。
- 密钥族存成旁边的 `host:port#type` 条目，而不是改写 `host:port` 的值：这个文件是机器本地的，同一台机器上的旧版 Release 也在读它，旧版只查 `host:port`，看到的指纹不变。旧条目在下一次匹配时补记密钥族。
- **损坏的文件先挪走再按空处理**（`known_hosts.json.corrupt-<时间戳>`，并记警告日志）。原先直接按空处理，下一次 `Trust` 会把整个文件覆盖掉，用户信任过的主机全部静默丢失。读文件本身失败（I/O 错误）则抛异常让这次连接失败，而不是拿空表继续——那同样会覆盖真实文件。

## 拨号：SshDialer、跳板机与端口转发

涉及 `Services/SshDialer.cs`、`SshPortForwarding.cs`。

**所有自己拨号的地方都走 `SshDialer.Connect`**：终端的新连接、文件浏览器的 SFTP、公钥安装。它负责组装凭据、按需经过跳板机、挂上主机密钥校验再连接，所以任何一条路径都不会漏掉校验或忽略跳板机。

**跳板机（ProxyJump）。** `Connection.JumpHostConnectionId` 保存另一个 SSH 连接已有的稳定 `ConnectionId`，不保存名称或路径。改名、移动连接或其父文件夹不会改变引用；复制生成新 ID，不会接管原连接的引用。SSH.NET 不能在另一个会话的通道上跑会话，所以做法是：先连跳板机，开一个 `ForwardedPortLocal("127.0.0.1", 0 → 目标 host:port)`，再连本机那个临时端口。要点：

- **主机密钥按真实目标校验**，不是按 127.0.0.1——否则所有经跳板的主机都会共用一条 `127.0.0.1:随机端口` 记录。`Build(connection, dialHost, dialPort)` 只改实际连接的地址，提示框和 known_hosts 用的仍是真实主机名。
- **替换密钥的回调必须携带本次受检主机的 host/port。** 同一组 `SshDialOptions` 会先用于跳板、再用于目标，终端和公钥安装不能在回调里捕获最终目标地址，否则跳板密钥变化时会以目标的名字请求用户批准。`host_key_trust_check` 检查回调收到的地址。
- **拨号时按 ID 解析跳板机**（窗口注入 `ConnectionStore.TryLoadById`），改了跳板机下次连接就生效，不缓存连接对象。当前文件树中缺失该 ID、出现重复 ID 或对应节点不再是 SSH 时明确失败，绝不按旧路径或同名节点寻找替代。解析器在 UI 线程上捕获 store，因为它在拨号的工作线程上被调用，那里读窗口的 `DataContext` 会抛跨线程异常。
- **逐级跟随跳板机自己的 `JumpHostConnectionId`**，先连最外层，再向目标推进。整条链在拨号前解析完成，缺失连接、非 SSH 节点、自引用/间接循环或超过 32 跳都明确失败。循环按稳定 ID 识别，解析器每次加载新对象也不会绕过检查。
- 每一跳只用于 SSH 转发，不执行它的 `LoginCommands` 或额外 `PortForwards`；交互式菜单堡垒机仍使用登录命令机制。每个目标地址在前一跳一侧解析，每层主机密钥仍按真实 host/port 校验。
- 连接编辑器的 SSH/VNC 跳板字段通过**从左侧连接树拖入单个 SSH 连接**设置，写入 ID，并从当前树动态显示完整路径和端点；“清除／直连”移除引用。校验使用已加载的内存快照，不读盘或解密。自身、非 SSH 节点、多选和循环引用都拒绝，原有值保留。删除的引用显示 ID 并报错，不能静默直连。产品 MCP 的 `jump_host` 参数接受树路径以方便选择，在写入前立即解析成 ID；返回的 `jumpHost` 是当前显示路径，`jumpHostConnectionId` 是实际存储值。旧的路径配置字段不兼容、不迁移。
- 隧道的生命周期挂在目标连接上：终端里通过 `SharedSshClient.AddOwnedResource`，SFTP 在 `DisposeClient` 里一起释放。多跳隧道从内到外释放；中途失败也必须释放已建立的所有层，VNC 查看器退出同理。

**端口转发。** `Connection.PortForwards` 每行一条：`L 8080 db:5432`（或 ssh -L 的 `L 8080:db:5432`）、`R 9000 localhost:3000`、`D 1080`（SOCKS）。

- **监听默认只绑 127.0.0.1**，包括远端转发在服务器上的那一端；要对外暴露必须显式写绑定地址。不用 `localhost`：SSH.NET 会自己解析，可能拿到 `::1`，服务器上的 IPv4 客户端就连不上。
- **转发属于这个标签页拨出的传输**，作为 owned resource 挂在 `SharedSshClient` 上：复制出来的标签页共享它们，最后一个持有者释放传输时一起停掉。借用的堡垒机池传输不会再启动一遍。
- **一条失败不影响其它条，也不影响会话**：端口被占用、服务器禁止远端转发，都只在终端里打一行黄色提示。格式错误在编辑器里就提示；通过产品 MCP 写入时直接报错。
- 校验也接受输入中的中间状态（如 `-`、`--`）：必须返回带行号的格式错误，不能在判断长度前索引空字符串。Debug MCP 的 `ssh_port_forward_validate` 暴露同一校验入口。

编辑器回归检查是 `jump_host_editor_check`；`ssh_jump_chain_check` 在真实测试 sshd 上验证两跳 SSH/SFTP、真实主机密钥地址及监听端口释放，并使用临时 known_hosts 文件。路由解析和循环检测由 `JumpHostTests` 覆盖。端口转发回归检查是 Debug MCP 的 `ssh_jump_forward_check`（经跳板执行命令，L/D/R 三种转发各真实传一次数据，释放后端口关闭）。

## 后台回环转发

`BackgroundPortForwards.cs`、`ProductMcpServer.PortForwards.cs`、`BackgroundPortForwardWindow.cs` 共用独立于标签页的转发注册表。
产品 MCP 的 `port_forward_ensure/status/close` 使用独立 `SshDialer` 传输和
`ForwardedPortLocal("127.0.0.1", 0, "127.0.0.1", port)`，不打开 session channel、PTY、shell，
不执行 `LoginCommands` 或保存连接中的 `PortForwards`。关闭终端不影响后台转发，后台关闭不释放任何终端传输。

后台拨号对目标及每一级跳板设置 `RequireKnownHost`：只接受已保存且匹配的主机密钥，
首次信任和变更确认由用户在正常 GUI 连接路径完成；后台不 TOFU、不替换密钥。
凭据继续经已有主密码保护和 `SshConnectionFactory`。可匹配的已配置 TOTP 提示由工厂应答，其余二次验证由 JRM GUI 输入。
关闭或租约过期会取消该转发的认证对话框；晚到的连接不得复活已关闭的监听。

相同 owner GUID、稳定连接 ID、目标 host 和远端端口共用同一后台转发；不同 owner/目标各有独立资源。
saved host 必须等于 `expected_host`，连接必须使用 `connection_list` 的完整树路径；
活动转发的 SSH 路由身份变化时要求先关闭旧转发，不能悄悄复用到另一目标。
每次 ensure/status 续 120 秒租约，客户端建议每 30 秒 status；停止续租后最多额外 5 秒清理。
close 幂等且只关闭匹配 owner 的 ID，关闭记录保留至原租约结束后十分钟。
应用退出/重启释放全部后台监听，ID 不跨进程持久化。

连接面板「更多操作 → 后台 SSH 端口转发」实时显示转发状态、来源和两端地址，可以复制可用的本地地址。
选择已保存的 SSH 连接并填写远端回环端口即可开启手动转发。本地端口留空则自动分配，也可指定 1 至 65535 的端口。
同一连接、远端端口和本地端口选项共用一条手动转发记录。转发随应用进程运行，关闭管理窗口时继续运行。
重新开启时沿用原本的本地端口设置。指定端口不可用时显示错误并等待重试，自动分配的端口则可能变化。
在窗口关闭 MCP 转发后，原 owner 的 ensure/status 仍续租并返回 `closed/stopped_by_user`。
手动停止记录保留到应用退出。窗口重新开启该转发时恢复原 ID 和租约机制。
重新开启所选转发会核对原连接身份和 SSH 路由。需要使用已修改的路由时，应从保存的连接重新开启手动转发。

`ready` 表示当前 SSH 已连接且本地转发监听已启动，并不保证远端 HTTP 服务可用。
断线/监听停止变为 `failed`；status 不重连，客户端需再次 ensure，恢复时本地端口可能改变。
`awaiting_user` 的 `error` 区分 `ssh_connecting`（拨号尚未完成）、
`complete_authentication_in_jrm` 和 `host_key_requires_user`。
只有 ready 的 endpoint 可用；JRM 只转发字节，绝不解释或重放 HTTP 写请求。
API Bearer、业务授权、lease 和 request_id 均由调用方/daemon 保持。

Debug MCP `background_port_forward_snapshot` 只读实际状态且不续租；
`background_port_forward_check` 用隔离的本地监听夹具检查幂等、隔离、冲突、断线和释放，
不拨生产 SSH、不创建终端。单元测试还覆盖认证期间关闭的竞态和严格主机密钥策略。
`background_port_forward_manager_check` 从连接面板菜单打开窗口，并用隔离的本地监听夹具验证界面操作。

## 传输复用：SharedSshClient

SSH 在一条已认证连接上多路复用多个 session channel。所以"复制标签页"应该在同一个传输上开一条新的 shell 通道，而不是重新拨号 + 重新认证（对堡垒机来说还意味着重新过一遍 2FA）。

`SharedSshClient` 是引用计数包装：最后一个持有者 `Release` 时才断开并释放。

### 通道容量学习

`SshConnectionFactory.Build` 把 SSH.NET 的 `ConnectionInfo.MaxSessions` 调高到安全的上限（`MaxSessionsPerTransport = 100`），避免客户端默认 10 条的本地信号量把允许更多会话的服务器提前卡死。真实的单连接上限交给服务端与动态探测共同决定。

堡垒机常有"每连接最多 N 条通道"的限制，而 SSH.NET 的同步开通道调用在撞到限制时会**无限期等待**。所以 `CreateShellStreamAsync` 带 5 秒硬超时（`ShellOpenTimeoutSeconds = 5`），并且超时后完成的通道会被立即释放而不是泄漏。

`ShellChannelCapacityTracker` 记录学到的上限，但对两种信号的处理不同：

- **服务器明确拒绝** → 直接记下这个上限。
- **开通道超时** → 这只是推断，不是答案。只有当这个传输**已经成功开过通道**时，超时才意味着"没有通道了"。一条通道都没开过时，更可能是链路慢或半死，此时记下 0 上限会永久性地把一条健康的传输判死刑。

`IsShellChannelExhausted`（上限为 0）表示服务器连第一条通道都拒了，这种传输放进池子只是浪费槽位。

## 公钥安装

`PublicKeyInstaller` 是 `ssh-copy-id` 的等价物，走一条新开的交互式 SSH shell，**幂等**：已存在的密钥被识别出来而不是重复追加。选哪把公钥：优先连接自己私钥的 `.pub` 同名文件，否则 `~/.ssh` 下第一个找到的默认密钥。

`Build`（可能通过 IPC 查 ssh-agent）和 `Connect` 都跑在后台线程——这两个调用会阻塞，绝不能在 UI 线程上跑。

## RDP、VNC 与 WSL

**RDP** 不走应用内终端，通过系统的 `mstsc.exe` 启动。要点：

- 生成的 `.rdp` 文件里的密码用 DPAPI 加密成 mstsc 期望的确切格式（见 [凭据保护](secrets.md)），并在 mstsc 读取后**尽快删除**，不让加密 blob 留在磁盘上。
- mstsc 用 `.rdp` 文件名当窗口标题，所以文件按连接名命名，并放进独立子目录避免多个连接同时启动时撞名。
- 文件写 UTF-16 LE——Windows 自己就是这么写的。

**VNC** 同样不走应用内终端，交给外部的 TigerVNC 查看器（`vncviewer.exe`）。要点：

- **不自带、不自己下载查看器。** Windows 没有 VNC 客户端；找不到时在 GUI 里确认后用 `winget install -e --id TigerVNC.TigerVNC --source winget` 安装，命令跑在可见的控制台里（进度、UAC、错误都在用户眼前，失败时停住等回车）。不打包是因为 23 MB 的 GPL 程序会让每个用户、每次更新都背上它；不自己下载是为了不在应用里维护下载源和校验。`--source winget` 避开 msstore 源另外的协议确认。
- **定位只认 TigerVNC。** 顺序是卸载注册表项的 `InstallLocation`、`Program Files\TigerVNC`，最后才是 PATH。别家（RealVNC、UltraVNC）的查看器也叫 `vncviewer.exe` 但参数不同，所以 PATH 上的只有路径或版本信息带 TigerVNC 才算。
- **密码走子进程的 `VNC_PASSWORD` / `VNC_USERNAME` 环境变量**，TigerVNC 会在弹认证框前先读它们。不放命令行（任何进程都能读到），也不写 `-passwd` 文件（那只是固定 DES 密钥的混淆，等于明文落盘）。本进程继承来的这两个变量一律先清掉，免得替别的连接应答。经典 VNC 认证只用密码的前 8 个字符，编辑器里有提示。
- **每个选项都显式传**（`-FullScreen=0/1`、`-ViewOnly`、`-Shared`）：TigerVNC 会把上次的选项存进注册表，不传就沿用上一个连接的。服务器参数一律写成 `host::port`——单冒号是显示号（5900+N）；IPv6 加方括号。`Shared` 默认开，免得连上去就把别人的查看器挤掉。
- **SSH 隧道复用 `JumpHostConnectionId`。** VNC 通常不加密，实际用法多半是经 SSH 访问。填了跳板机就用 `SshJumpTunnel` 开一个 `127.0.0.1:0 → host:port` 的本地转发，查看器连这个本地端口；目标主机在跳板机那一侧解析，所以 `localhost` 指跳板机本身。隧道的生命周期跟着查看器进程：进程退出就关掉。这依赖 TigerVNC 一个窗口一个进程。
- 产品 MCP 的 `session_open` 对 RDP/VNC 不开终端标签页，而是启动外部查看器，返回 `launched`；查看器缺失时返回 `awaiting_user`，安装与否由用户在窗口里决定。回归检查是 Debug MCP 的 `vnc_launch_check`。

**WSL** 通过 `wsl.exe` 在 ConPTY 里开发行版 shell。两个坑：

- `WslDistroService` 优先直接读 Lxss 注册表键（快、不用起进程、而且知道哪个是默认发行版），只有键存在但没读出东西时才回退到 `wsl.exe --list --quiet`。键不存在意味着从没注册过发行版，起进程也没意义。
- 从无控制台的窗口应用调用 `wsl.exe` 时，**必须重定向全部三个标准流**。stdin/stderr 没有有效句柄时 `wsl.exe` 每次调用会卡约 60 秒。而且要异步排空两个管道，否则 `WaitForExit` 的超时形同虚设，满的 stderr 管道还能把子进程卡死。重定向后 `wsl.exe` 输出的是 UTF-16LE。
`SharedSshClient` 的堡垒机会话池引用只用于连接仍被终端或监控使用的期间。最后一个外部引用释放后，池会移除该条目并断开传输，避免下一次连接复用无人使用的旧路由。
