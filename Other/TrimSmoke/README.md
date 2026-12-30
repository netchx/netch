# 自带运行时的裁剪检查

在 Windows x64 的仓库根目录用 PowerShell 7 执行。先运行自带框架版的检查，再构建系统框架版。两个版本共用中间目录，后一次构建会覆盖前一次的文件。

```powershell
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_UI_LANGUAGE = 'en-US'
$env:TrimmerSingleWarn = 'false'
$output = "artifacts/trim-check-$([guid]::NewGuid().ToString('N'))"
$log = [IO.Path]::GetTempFileName()
./build.ps1 -Configuration Release -OutputPath $output | Tee-Object -FilePath $log
./Other/TrimSmoke/Warnings.ps1 -LogPath $log
./Other/TrimSmoke/Run.ps1 -Package $output
```

`Warnings.ps1` 对照 `warnings.txt` 检查依赖和运行时的详细警告。每行记录允许次数、警告编号和来源方法。`->` 后面是目标方法。新增位置、目标变化和次数增加都需要审查。Netch 自身的警告和未展开的汇总警告不能加入基线。若增量构建跳过链接步骤导致日志为空，先执行 `dotnet clean Netch.App/Netch.App.csproj -c Release -p:Platform=x64`，再重新构建。

升级依赖后，检查新增警告在 Netch 中的调用路径。优先修复项目代码，或升级到已修复的依赖。仅将已经审查过的外部警告纳入基线，删除不再触发的条目。

`Run.ps1` 在临时目录中用独立宿主运行发布时的托管程序集和裁剪后的 .NET 运行时。宿主在发布之后编译，测试引用不会影响裁剪结果。它用本地样本检查节点、配置、规则、更新、核心配置和 Windows 组件，不启动 WinUI、不连接代理服务器、不修改系统网络配置。
