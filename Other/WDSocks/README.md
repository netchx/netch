# WDSocks · Netch 进程模式

## 本地构建

在 Windows x64 上安装项目要求的 .NET、MSVC、PowerShell 7 和 Go 1.27.5。从仓库根目录构建到新目录。两个包均保留 NF 和 WinDivert。

```powershell
./build.ps1 -Configuration Release -OutputPath artifacts/netch-local
./build.ps1 -Configuration Release -OutputPath artifacts/netch-local-fd -SelfContained $false
```

Go 源码和固定的 WinDivert 2.2.2-A x64 SDK 位于本目录，无需外部源码树。构建先生成 `RouteHelper.bin`，然后离线测试和编译 WDSocks。脚本校验驱动签名和[三文件哈希](components.json)。修改 Go 源码后，使用 `CGO_ENABLED=0`、`GOOS=windows`、`GOARCH=amd64`、`GOAMD64=v1`，从本目录执行 `go build -mod=readonly -trimpath -buildvcs=false -o <临时路径> .`，核对结果后更新清单中的 `WDSocks.exe` 哈希，再执行完整构建。

完整解压，以管理员权限打开 `Netch.App.exe`。在「设置 → 网络 → 进程模式」选择 WinDivert。「设置 → 维护」提供组件和驱动诊断。使用同一包的 `WDSocks.exe`、`WinDivert.dll`、`WinDivert64.sys` 和 `RouteHelper.bin`。升级时先断开并等待保护结束，使用完整客户端更新。

## 规则与连接

- 进程规则在完整路径上做不区分大小写的 C++ 正则搜索。`Discord` 匹配关键字，`\\steamapps\\` 匹配目录，`\\game\.exe$` 精确匹配文件名。同一级先排除后代理。开启子进程匹配后，自身未命中才检查最多六级父进程。
- 目标 IP 留空表示按进程匹配。按场景顺序检查命中的各组网段。命中排除项直接绕过，未进入允许范围才继续下一组。TCP、UDP 可独立开关，出口可代理或直连。处理局域网和处理回环由模式设置控制。ICMP 延迟是模拟的回显时间。
- DNS 劫持仅处理 UDP 53，先于普通目标 IP 规则。可以限制到命中进程或包含未命中进程，可直连指定 DNS 或走独立代理出口。关闭 DNS 劫持时 UDP 53 直连。TCP 53 使用普通 TCP 规则。
- 程序已经运行也可连接。旧 TCP 流不会迁移。可确认归属的既有 UDP 套接字按当前规则处理。共享端口或事件缺失导致不能确认归属时，可能需要代理的包会被阻断。无法确认的直连字节显示为不可用。
- 「连接」页支持查看实际出口、命中规则、日志、速率和收发量，关闭转发连接以及添加、撤销、保存临时规则。已建立 TCP 流保留原出口，受影响的 UDP 关联在规则变更后重建。
- 停止或转发进程意外退出后，保护程序可继续阻止受保护应用直连。重新打开同一目录下的 Netch 可以找回保护。可重新连接 WinDivert，或关闭受保护应用。全局 DNS 也可能命中长期运行的后台程序。如果明确希望恢复直连，可在「设置 → 网络」确认解除当前会话的保护。不要强行结束保护进程。

## Development build

Use the commands above in PowerShell 7 on Windows x64 with the project .NET and MSVC toolchains and Go 1.27.5. This directory contains the Go source and pinned WinDivert 2.2.2-A SDK. The root build tests WDSocks against the newly built `RouteHelper.bin`. It checks the driver signature and the three [component hashes](components.json) in both portable builds. Keep the matching files together. Disconnect and finish protection before installing a full client update.

- Run as administrator and choose **Settings → Network → Process mode → WinDivert**. Use **Settings → Maintenance** to check components. No NF installation is required.
- Existing rules use case-insensitive C++ regex search on full paths. Exclusions win at each level. A child with no match can inherit from up to six ancestors. Leave destination IPs blank to match by program alone. Each process group keeps its own IP lists, direct routes and TCP/UDP exits.
- DNS interception applies to UDP port 53 before regular IP rules, supports direct and proxied DNS and can include unmatched programs. TCP port 53 follows normal TCP rules. ICMP echo delay is simulated.
- Running programs can open new connections. Established TCP streams keep their current path. UDP recovery requires evidence of socket ownership. Ambiguous traffic that might require a proxy can be blocked.
- **Connections** shows flows, rates, rules, exits and logs. You can close forwarded connections and apply, undo or save live rules. Direct byte counts require a matching Windows ETW sample.
- After stop or unexpected exit, protection may stay active. Global DNS rules may match long-running background processes. Reopen Netch from the same folder to recover active protection. Reconnect with WinDivert, close the protected programs or explicitly end protection in **Settings → Network** to permit direct traffic. Do not kill the watcher.

## Session contract

The parent starts one forwarder with private inherited input/output pipes. Credentials are passed only through its environment. The two loopback listeners prefer TCP 39179 and use a free port on conflict. No inbound Windows Firewall permission for WDSocks is required. Readiness requires the watcher, matching configuration and listener ownership. Live edits are acknowledged only after a complete replacement is compiled and accepted by the watcher. The watcher retains capture handles on failure until the per-program protection filters commit. A confirmed handoff is scoped to the original session.

## 验收与限制 · Validation and limits

在 Windows 10 LTSC 19044 x64 的隔离来宾中，NF 和 WinDivert 都通过了双栈连接轮换、半关闭、双向传输、UDP 多目标和进程 ID 复用测试。WinDivert 的 TCP 回环转发只合并同一批次内、同一连接、同方向且接口一致的连续数据段。Windows 重发 SYN 时若附带 System 事件，只有原程序的连接事件与系统 TCP 表中的唯一待连接记录一致时，才使用该程序的规则。共享端口仍可能导致阻断。

The Windows 10 LTSC 19044 x64 lab covered dual-stack connection turnover, TCP half-close, full duplex, multi-destination UDP and PID reuse with both drivers. The loopback path coalesces compatible, contiguous segments from the same flow, direction, interface and receive batch. If a SYN retry has conflicting System metadata, WDSocks checks the original app connection event against a unique pending OS TCP entry. Ambiguous shared sockets can still be blocked. Local echo throughput does not predict performance in a particular game.

[WinDivert 2.2.2-A binaries and source](https://reqrypt.org/windivert.html) · [Upstream license](https://github.com/basil00/WinDivert/blob/v2.2.2/LICENSE)
