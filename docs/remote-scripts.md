# 远程脚本与批量执行

涉及 `Models/RemoteScript.cs`、`Services/RemoteScriptStore.cs`、`RemoteScriptLauncher.cs`、`InteractiveShellPayload.cs`、`ViewModels/BatchScriptPanelViewModel.cs`、`TerminalScriptSession.cs`。

## 形态

一个"脚本套件"是一个目录：`params.conf` 声明参数，若干 `.sh` 文件是脚本。参数有名字、类型（string / number / secret / bool / enum）、默认值、枚举选项。连接可以为套件保存**参数绑定**（`ConnectionScriptBinding`），secret 类型的值用和连接密码一样的 `jrm1` 信封保护。

有两个根：应用内置的套件和用户自己的套件。

## Reality 内置套件

`bin/Data/Scripts` 中同时提供 `sing-box reality server/client` 和 `xray reality server/client`，目录名就是套件及参数绑定的身份。运行时文件直接在这里维护，不从源目录复制。

Xray 套件面向 Linux + systemd + root，使用 [Xray 官方安装器](https://github.com/XTLS/Xray-install) 的 `/usr/local/bin/xray`、`/usr/local/etc/xray/config.json` 和 `xray.service`。server 的参数是 `PORT`（默认 443）与 `SNI`；安装时生成 VLESS + Vision + REALITY 配置和分享链接，`show-link.sh` 可再次读取链接，BBR 尽力启用。重复安装会备份旧配置并重新生成身份，因此需要更新客户端链接。

client 接受 `SERVER_LINK_1` 至 `SERVER_LINK_9` 中填写的 tcp/raw REALITY 链接，包括 sing-box server 输出的链接；空行跳过，按填写顺序从 `LISTEN_PORT`（默认 1080）连续分配 SOCKS/HTTP 代理端口，每个端口对应一个上游。`ALLOW_EXTERNAL` 默认关闭，`UPDATE_XRAY` 默认开启。内网地址直连，其他流量按入站路由到对应上游；该套件不配置 TUN 或系统路由。链接字段先限制字符和范围，生成配置通过 `xray run -test` 后才替换正式配置，私钥配置只允许 root 和服务组读取。

同一台机器上的 Xray server/client 共用一个服务和配置，二者是替代部署方式；sing-box 使用独立服务与配置，但监听端口仍不可冲突。卸载备份配置、移除 Xray 二进制、默认服务及官方安装器创建的 `xray@.service` 模板和单配置覆盖文件，保留备份、geodata、日志和 BBR 设置。已有自定义 Xray 多配置部署不属于这些套件的管理范围。

Debug MCP 的 `builtin_scripts_snapshot` 读取当前程序实际发布目录中的内置套件名称、参数名称/类型、脚本列表和解析错误，不读取用户绑定值，也不运行远程脚本。

## 在交互式 shell 里跑非交互式脚本

这是本机制最微妙的部分。脚本必须在**已经登录好的交互式 shell** 上跑（堡垒机场景下没有别的通道能到达目标），但交互式 shell 会回显命令、打印提示符、还可能启动分页器——这些噪音会混进脚本输出，也会让"退出标记"的检测失效。

`InteractiveShellPayloadRunner.Build` 的解决办法：

- **准备工作放在 `prepareCommand` 里**，它的噪音出现在 BEGIN 标记之前，永远不会被显示。
- **整个收尾部分——状态捕获、hook 加载、恢复 echo、退出标记——和 heredoc 管道共享同一个逻辑行**。这样 shell 读到的是单条命令，脚本自己的输出之后不会再有提示符或回显。
- **禁用交互式分页器**。否则 `git`/`systemctl`/`man` 会打开 `less`，打印 `(END)` 然后永远到不了 EXIT 标记，AI 随后就会去调 `terminal_interrupt`。

`InteractiveShellPayloadMonitor` 负责从字节流里找标记并过滤显示内容：

- 完整输出保存在 **char 缓冲区**而不是 `StringBuilder` 里，因为每次标记扫描要在"新追加的那一段"的 span 上跑。每来一个包就把整个缓冲区物化一次，会让大输出的命令在拷贝和扫描上都退化成 O(n²)。
- 只扫描新追加的区域，**按标记长度重叠**，这样跨包切断的标记仍能找到；找到后就停。记住"最后见到的标记"使增量扫描与全量 `LastIndexOf` 等价。
- 尾部换行**扣住不发**，attach 到下一块有实际内容的数据前面。退出标记的 `printf` 总会注入一个换行，调用方的完成行自己也带换行；不扣住的话，退出状态行前面会出现空行。
- 退出结果**不能在 `Append` 里就释放**。调用方拿到完成通知后会直接往终端写 `[script exit N]`，而这一包的显示字节还排在输出帧缓冲里。渲染流的调用方用 `DeferExitCompletion` + `ReleasePendingExit()` 把释放推迟到字节入队之后，细节见 [终端通道与输出管线](terminal-pipeline.md)。

## 批量运行

`BatchScriptPanelViewModel` 在编辑器标签页里接管界面，把一个套件同时跑在树上多选的若干连接上。每个目标在**自己的终端标签页**里跑，面板只聚合各服务器的状态。编排逻辑在主 ViewModel 上，面板通过构造时传入的委托访问。

参数行有"统一"复选框：不勾，每台服务器用自己保存的值；勾上，编辑的值应用到全部目标并写回它们的绑定。**统一值在一次运行开始时快照一份**，这样运行途中的编辑不会产生跨目标混合的结果。

批量运行会打开很多终端标签页而用户在看聚合面板，所以有一个"确保终端存在但不切到前台"的变体。
