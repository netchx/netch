# Netch 构建与打包

- 所有正式 Git Tag Release（包括预发行版）均由 GitHub Actions 的 `Netch Release CI` 构建、打包并发布。推送 Tag 后跟踪对应 CI；未自动触发时使用具备 Actions 执行权限的授权账号对该 Tag 手动触发 Release CI，失败时通过 Actions 修复或重跑。不得在本地构建正式发行包、手动创建 Release 或上传发行附件；本地构建仅用于测试。确认 CI 成功、Release 可见及两种附件完整后再报告发布完成。
- Release 的“下载与启动 / Download & Launch”说明保持简洁双语：区分自带框架版和系统框架版的运行时要求，说明完整解压、管理员启动及必要的旧版升级注意事项，不重复组件清单。

- Windows x64 的 WinUI 本地测试包和 CI 发布包统一从仓库根目录运行 `./build.ps1 -Configuration Release -OutputPath release` 构建（默认 `-SelfContained $true`，自带 `.NET 10` 与 Windows App SDK 运行时）；若构建使用系统 `.NET 10 Runtime (x64)` 的精简包，传入 `-SelfContained $false` 并输出至独立目录（例如 `./build.ps1 -Configuration Release -OutputPath release-framework-dependent -SelfContained $false`）。两种打包方式均保持单文件 `PublishSingleFile` 打包，根目录的启动文件为 `Netch.App.exe`（均内置应用程序集、Windows App SDK 运行时及界面资源）。
- 在 EXE 旁保留 `bin/`（代理内核、驱动和辅助程序）、`mode/`（规则与模式）、`logging/`（日志）、`data/`（用户配置）和 `licenses/`（许可证与组件说明）。内置词典随 EXE 发布，用户可在同级 `i18n/` 放置自定义词典。发测试包时归档整个构建输出目录，保留空目录。
- 外置目录以 `Environment.ProcessPath` 指向的 EXE 为基准。WinUI 单文件解包后的 `AppContext.BaseDirectory` 用于读取内置界面资源。
- 构建会重建输出目录。用新目录构建，打包前检查根目录入口和外置目录，确认随包提供 Mihomo、各模式组件及规则，排除按需安装的 Xray 和 sing-box。安装 sing-box 时须同时校验同目录的 `libcronet.dll`。首次使用完整解压后启动 `Netch.App.exe`；运行 `-SelfContained $false` 版本时，目标系统需已安装 `.NET 10 Runtime (x64)`。
