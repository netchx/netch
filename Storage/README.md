# 打包组件

| 路径 | 用途与来源 |
| --- | --- |
| bin/mihomo.exe | 默认代理内核。https://github.com/MetaCubeX/mihomo |
| bin/xray.exe | 按需安装正式版，支持由 Xray 处理的 XHTTP 节点。https://github.com/XTLS/Xray-core |
| bin/sing_box/sing-box.exe、libcronet.dll | 按需安装正式版 sing-box 及 NaiveProxy 运行时。两者位于同一目录。https://github.com/SagerNet/sing-box |
| bin/pcap2socks.exe | 共享模式。https://github.com/zhxie/pcap2socks |
| bin/tun2socks-windows-amd64.exe、wintun.dll | TUN 转发与虚拟网卡。https://github.com/xjasonlyu/tun2socks · https://www.wintun.net |
| bin/nfdriver.sys、nfapi.dll、Redirector.bin | 进程模式驱动与转发组件。Redirector 由本仓库构建。 |
| bin/RouteHelper.bin | 本仓库构建的路由辅助组件，也提供独立于 NF 的进程规则匹配接口。 |
| bin/WDSocks.exe、WinDivert.dll、WinDivert64.sys | WinDivert 进程模式。WDSocks 由本仓库的 Go 源码构建，配合本包的 RouteHelper.bin 使用。驱动与运行库来自 WinDivert 2.2.2-A。 |
| bin/aiodns.conf | 内置 AioDNS 域名分流规则。 |
| bin/pac/proxy-list.txt、gfw.txt、direct-list.txt | 网页代理 PAC 域名规则表。https://github.com/Loyalsoldier/v2ray-rules-dat |
| bin/stun.txt | NAT 测试服务器列表。 |

许可证与归属声明随包提供，见本目录的 `LICENSE`、`NOTICE.txt`、`sing-box.txt` 和 `LICENSE-*.txt`。`WDSocks.json` 是本包的辅助程序和驱动文件校验清单。
