param (
	[Parameter()]
	[ValidateSet('Debug', 'Release')]
	[string]
	$Configuration = 'Release',

	[Parameter()]
	[ValidateNotNullOrEmpty()]
	[string]
	$OutputPath = 'release',

	[Parameter()]
	[bool]
	$SelfContained = $True,

	[Parameter()]
	[bool]
	$PublishSingleFile = $True,

	[Parameter()]
	[bool]
	$PublishReadyToRun = $False,

	# Reuse existing publish and native outputs
	# instead of building them. CI restores those folders from a cache keyed by
	# the source hash; local builds should always compile so a stale binary is
	# never packaged.
	[Parameter()]
	[switch]
	$UseCache,

	[Parameter()]
	[string]
	$Version = '',

	# Share successful downloads between the two packages built in one CI step.
	[Parameter()]
	[hashtable]
	$DownloadedAssets = @{}
)

$ErrorActionPreference = 'Stop'

function Invoke-Native {
	param (
		[Parameter(Mandatory)]
		[scriptblock]
		$Command,

		[Parameter(Mandatory)]
		[string]
		$Name
	)

	& $Command
	if ($LASTEXITCODE -ne 0) {
		throw "$Name failed with exit code $LASTEXITCODE"
	}
}

function Resolve-MSBuild {
	# Prefer msbuild from PATH (Developer PowerShell); otherwise locate the
	# Visual Studio installation with vswhere so a plain PowerShell works too.
	$command = Get-Command 'msbuild' -ErrorAction SilentlyContinue
	if ($command) {
		return $command.Source
	}

	$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
	if (Test-Path $vswhere) {
		$found = & $vswhere -latest -prerelease -products * `
			-requires Microsoft.Component.MSBuild Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
			-find 'MSBuild\**\Bin\amd64\MSBuild.exe' | Select-Object -First 1
		if (-Not $found) {
			$found = & $vswhere -latest -prerelease -products * -requires Microsoft.Component.MSBuild `
				-find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
		}
		if ($found) {
			return $found
		}
	}

	throw 'MSBuild not found. Install Visual Studio 2026 with "Desktop development with C++", or run from Developer PowerShell for VS.'
}

function Copy-BundledData {
	param ([string] $File, [string[]] $Urls)

	$target = Join-Path $OutputPath "bin\$File"
	$previous = $DownloadedAssets[$File]
	if ($previous -and (Test-Path -LiteralPath $previous -PathType Leaf)) {
		Copy-Item -LiteralPath $previous -Destination $target -Force
		return
	}

	foreach ($url in $Urls) {
		try {
			Invoke-WebRequest -Uri $url -OutFile $target
			$DownloadedAssets[$File] = $target
			return
		}
		catch {
			Write-Warning "Download $File from $url failed: $_"
		}
	}

	$fallback = Join-Path $storagePath $File
	if (Test-Path -LiteralPath $fallback -PathType Leaf) {
		Write-Warning "Using local fallback $fallback"
		Copy-Item -LiteralPath $fallback -Destination $target -Force
	}
	else {
		# Do not package a partial response if a transfer was interrupted.
		[IO.File]::Delete($target)
		Write-Warning "No local copy of $File exists."
	}
}

function Copy-BundledModes {
	param ([string] $ModeRoot, [string] $BinRoot)

	$source = Join-Path $PSScriptRoot 'Storage\mode-v2'
	Copy-Item -LiteralPath $source -Destination $ModeRoot -Recurse -Force
	$modes = @(Get-ChildItem -LiteralPath $source -File -Recurse -Filter '*.json' | Sort-Object FullName)
	if ($modes.Count -eq 0) {
		throw 'No bundled JSON modes were found.'
	}
	# Hash the source through Git's text filters, as it is stored in the remote tree.
	$sourcePaths = $modes | ForEach-Object { [IO.Path]::GetRelativePath($PSScriptRoot, $_.FullName).Replace('\', '/') }
	$ids = @($sourcePaths | git -C $PSScriptRoot hash-object --stdin-paths)
	if ($LASTEXITCODE -ne 0 -or $modes.Count -ne $ids.Count) {
		throw 'Mode manifest generation failed.'
	}
	$blobs = [ordered]@{}
	for ($i = 0; $i -lt $modes.Count; $i++) {
		$blobs[[IO.Path]::GetRelativePath($source, $modes[$i].FullName)] = $ids[$i]
	}

	$legacyRoot = Join-Path $PSScriptRoot 'Storage\mode'
	$paths = [ordered]@{}
	foreach ($legacy in Get-ChildItem -LiteralPath $legacyRoot -File -Recurse -Filter '*.txt' | Sort-Object FullName) {
		$old = [IO.Path]::GetRelativePath($legacyRoot, $legacy.FullName)
		$paths[$old] = [IO.Path]::ChangeExtension($old, '.json')
	}

	$manifest = @{ Source = 'netchx/netch/v2/Storage/mode-v2'; Blobs = $blobs }
	$manifest | ConvertTo-Json -Depth 4 |
		Set-Content -LiteralPath (Join-Path $ModeRoot '.manifest.json') -Encoding utf8
	@{ Manifest = $manifest; Paths = $paths } | ConvertTo-Json -Depth 5 |
		Set-Content -LiteralPath (Join-Path $BinRoot 'mode-v2-upgrade.json') -Encoding utf8
}

function Test-ShouldBuild {
	param ([string[]] $Files)

	return (-Not $UseCache) -or ((Test-Path -LiteralPath $Files -PathType Leaf) -contains $false)
}

Push-Location -LiteralPath $PSScriptRoot
try {
	if (-not $PublishSingleFile) {
		throw 'WinUI portable builds require PublishSingleFile.'
	}

	$OutputPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($OutputPath, $PSScriptRoot))
	$repoRoot = $PSScriptRoot.TrimEnd('\') + '\'
	$outputRoot = $OutputPath.TrimEnd('\') + '\'
	$relativeOutput = [IO.Path]::GetRelativePath($PSScriptRoot, $OutputPath)
	if ($OutputPath -eq [IO.Path]::GetPathRoot($OutputPath) -or
		$repoRoot.StartsWith($outputRoot, [StringComparison]::OrdinalIgnoreCase) -or
		$relativeOutput -eq 'artifacts' -or $relativeOutput -match '^\.git(?:\\|$)') {
		throw "Choose a dedicated build output directory, such as 'artifacts/test-win-x64'."
	}
	if (Test-Path -LiteralPath $OutputPath) {
		if (-not (Test-Path -LiteralPath $OutputPath -PathType Container)) {
			throw "The build output '$OutputPath' must be a directory."
		}
		if ($outputRoot.StartsWith($repoRoot, [StringComparison]::OrdinalIgnoreCase)) {
			$trackedFiles = @(git --literal-pathspecs ls-files -- $relativeOutput)
			if ($LASTEXITCODE -ne 0 -or $trackedFiles.Count -gt 0) {
				throw "Cannot replace '$relativeOutput'. Choose a build output directory outside the tracked source files."
			}
		}
		Remove-Item -LiteralPath $OutputPath -Recurse -Force
	}
	New-Item -ItemType Directory -Path $OutputPath | Out-Null

	$storagePath = Join-Path $PSScriptRoot 'Storage'
	Push-Location -LiteralPath $OutputPath
	try {
		New-Item -ItemType Directory -Name 'bin' | Out-Null
		Copy-BundledModes (Join-Path $PWD 'mode') (Join-Path $PWD 'bin')
		Copy-Item -LiteralPath "$storagePath\stun.txt", "$storagePath\nfdriver.sys", "$storagePath\aiodns.conf" -Destination 'bin' -Force

		New-Item -ItemType Directory -Name 'pac' -Path 'bin' -Force | Out-Null
		foreach ($pacName in 'proxy-list.txt', 'gfw.txt', 'direct-list.txt') {
			Copy-BundledData "pac\$pacName" @(
				"https://raw.githubusercontent.com/Loyalsoldier/v2ray-rules-dat/release/$pacName",
				"https://cdn.jsdelivr.net/gh/Loyalsoldier/v2ray-rules-dat@release/$pacName"
			)
		}
	}
	finally {
		Pop-Location
	}

	$otherCores = Import-PowerShellDataFile (Join-Path $PSScriptRoot 'Other\cores.psd1')
	# Xray remains in the manifest for the offline protocol tests.
	foreach ($name in $otherCores.Keys | Where-Object { $_ -ne 'xray' } | Sort-Object) {
		$core = $otherCores[$name]
		$binary = Join-Path $PSScriptRoot "Other\release\$($core.File)"
		if (-not (Test-Path -LiteralPath $binary -PathType Leaf) -or
			($core.BinarySha256 -and (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash -ne $core.BinarySha256)) {
			Unblock-File -LiteralPath '.\Other\build.ps1'
			& .\Other\build.ps1 -Core $name
			if ($LASTEXITCODE -ne 0) {
				throw "Building $name failed with exit code $LASTEXITCODE"
			}
		}
		Copy-Item -LiteralPath $binary -Destination "$OutputPath\bin" -Force
	}

	$executable = 'Netch.App.exe'
	$project = '.\Netch.App\Netch.App.csproj'
	$deploymentMode = if ($SelfContained) { 'self-contained' } else { 'framework-dependent' }
	$selfContainedProp = if ($SelfContained) { 'true' } else { 'false' }
	$netchPublishPath = ".\Netch.App\bin\publish-single\$Configuration\$deploymentMode"
	if (Test-Path -LiteralPath $netchPublishPath) {
		Remove-Item -Recurse -Force -LiteralPath $netchPublishPath
	}
	Write-Host
	Write-Host "Building Netch (WinUI, $deploymentMode)"

	$publishArgs = @(
		'-c', $Configuration
		'-r', 'win-x64'
		"-p:Platform=x64"
		"-p:SelfContained=$selfContainedProp"
		"-p:PublishSingleFile=true"
		"-p:PublishReadyToRun=$PublishReadyToRun"
		"-p:PublishReadyToRunShowWarnings=$PublishReadyToRun"
		"-p:IncludeNativeLibrariesForSelfExtract=true"
		"-p:IncludeAllContentForSelfExtract=true"
		"-p:EnableCompressionInSingleFile=$selfContainedProp"
		'-o', $netchPublishPath
	)
	if (-not [string]::IsNullOrWhiteSpace($Version)) {
		$normalizedVersion = $Version.Trim().TrimStart('v', 'V')
		if ($normalizedVersion -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*)?$') {
			throw "Invalid Version '$Version'. Expected SemVer (for example: 2.0.0 or 2.0.0-beta1)."
		}
		$publishArgs += "-p:Version=$normalizedVersion"
	}
	$publishArgs += $project

	Invoke-Native -Name 'dotnet publish' -Command {
		dotnet publish @publishArgs
	}
	Copy-Item -Force "$netchPublishPath\$executable" $OutputPath
	$looseFiles = Get-ChildItem -LiteralPath $netchPublishPath -Recurse -File |
		Where-Object { $_.Name -ne $executable -and $_.Extension -ne '.pdb' }
	if ($looseFiles) {
		throw "WinUI publish left files outside the EXE: $($looseFiles.Name -join ', ')"
	}
	foreach ($directory in 'data', 'logging', 'licenses') {
		New-Item -ItemType Directory -Path (Join-Path $OutputPath $directory) | Out-Null
	}
	$licensePath = Join-Path $OutputPath 'licenses'
	Copy-Item -Force '.\LICENSE', '.\NOTICE.txt' $licensePath
	Copy-Item -LiteralPath "$storagePath\sing_box\LICENSE" -Destination (Join-Path $licensePath 'sing-box.txt') -Force
	Copy-Item -LiteralPath "$storagePath\README.md" -Destination (Join-Path $licensePath 'Components.md') -Force
	Copy-Item -LiteralPath '.\Other\WDSocks\components.json' -Destination (Join-Path $licensePath 'WDSocks.json')
	Copy-Item -LiteralPath (Join-Path (& go env GOROOT) 'LICENSE') -Destination (Join-Path $licensePath 'LICENSE-Go.txt')
	foreach ($wdsocksLicense in 'LICENSE-WinDivert.txt', 'LICENSE-netipx.txt', 'LICENSE-wf.txt', 'LICENSE-x-sys.txt') {
		$sourceLicense = Join-Path $PSScriptRoot "Other\WDSocks\licenses\$wdsocksLicense"
		if (-not (Test-Path -LiteralPath $sourceLicense -PathType Leaf)) {
			throw "Missing WDSocks license file: $sourceLicense"
		}
		Copy-Item -LiteralPath $sourceLicense -Destination (Join-Path $licensePath $wdsocksLicense) -Force
	}
	foreach ($path in 'bin\xray.exe', 'bin\sing_box') {
		if (Test-Path -LiteralPath (Join-Path $OutputPath $path)) {
			throw "Optional core unexpectedly bundled: $path"
		}
	}

	$redirectorPath = ".\Redirector\bin\$Configuration"
	$buildRedirector = Test-ShouldBuild "$redirectorPath\Redirector.bin", "$redirectorPath\nfapi.dll", "$redirectorPath\Redirector.pdb"
	$buildRouteHelper = Test-ShouldBuild ".\RouteHelper\bin\$Configuration\RouteHelper.bin"
	if ($buildRedirector -or $buildRouteHelper) {
		$msbuild = Resolve-MSBuild
		Write-Host "Using MSBuild: $msbuild"
	}

	if ($buildRedirector) {
		Write-Host
		Write-Host 'Building Redirector'

		Invoke-Native -Name 'msbuild Redirector' -Command {
			& $msbuild `
				-nologo `
				-property:Configuration=$Configuration `
				-property:Platform=x64 `
				'.\Redirector\Redirector.vcxproj'
		}
	}
	Copy-Item -Force "$redirectorPath\nfapi.dll"      "$OutputPath\bin"
	Copy-Item -Force "$redirectorPath\Redirector.bin" "$OutputPath\bin"

	if ($buildRouteHelper) {
		Write-Host
		Write-Host 'Building RouteHelper'

		Invoke-Native -Name 'msbuild RouteHelper' -Command {
			& $msbuild `
				-nologo `
				-property:Configuration=$Configuration `
				-property:Platform=x64 `
				'.\RouteHelper\RouteHelper.vcxproj'
		}
	}
	Copy-Item -Force ".\RouteHelper\bin\$Configuration\RouteHelper.bin" "$OutputPath\bin"

	$routeHelperBinary = Join-Path $PSScriptRoot "RouteHelper\bin\$Configuration\RouteHelper.bin"
	$wdsocksBinPath = Join-Path $PSScriptRoot 'Other\WDSocks\bin'
	$buildWDSocks = $true
	if ($UseCache) {
		$cachedTrio = @(
			(Join-Path $wdsocksBinPath 'WDSocks.exe'),
			(Join-Path $wdsocksBinPath 'WinDivert.dll'),
			(Join-Path $wdsocksBinPath 'WinDivert64.sys')
		)
		if (-not ((Test-Path -LiteralPath $cachedTrio -PathType Leaf) -contains $false)) {
			try {
				& .\Other\WDSocks\build.ps1 -VerifyOnly -OutputPath $wdsocksBinPath
				if ($LASTEXITCODE -eq 0) {
					$buildWDSocks = $false
				}
			}
			catch {
				Write-Warning "Cached WDSocks outputs failed verification; rebuilding: $_"
			}
		}
	}

	if ($buildWDSocks) {
		Write-Host
		Write-Host 'Building WDSocks'

		Invoke-Native -Name 'WDSocks build' -Command {
			& .\Other\WDSocks\build.ps1 `
				-Configuration $Configuration `
				-OutputPath $wdsocksBinPath `
				-RouteHelperPath $routeHelperBinary
		}
	}
	Copy-Item -LiteralPath `
		(Join-Path $wdsocksBinPath 'WDSocks.exe'), `
		(Join-Path $wdsocksBinPath 'WinDivert.dll'), `
		(Join-Path $wdsocksBinPath 'WinDivert64.sys') `
		-Destination "$OutputPath\bin" -Force

	# Always verify the packaged WinDivert trio and required process-mode / license files,
	# even when -UseCache reused prebuilt outputs.
	Invoke-Native -Name 'WDSocks package verification' -Command {
		& .\Other\WDSocks\build.ps1 -VerifyOnly -OutputPath (Join-Path $OutputPath 'bin')
	}

	foreach ($requiredFile in @(
		'bin\nfdriver.sys',
		'bin\nfapi.dll',
		'bin\Redirector.bin',
		'bin\RouteHelper.bin',
		'bin\WDSocks.exe',
		'bin\WinDivert.dll',
		'bin\WinDivert64.sys',
		'licenses\LICENSE',
		'licenses\NOTICE.txt',
		'licenses\sing-box.txt',
		'licenses\Components.md',
		'licenses\WDSocks.json',
		'licenses\LICENSE-Go.txt',
		'licenses\LICENSE-WinDivert.txt',
		'licenses\LICENSE-netipx.txt',
		'licenses\LICENSE-wf.txt',
		'licenses\LICENSE-x-sys.txt'
	)) {
		if (-not (Test-Path -LiteralPath (Join-Path $OutputPath $requiredFile) -PathType Leaf)) {
			throw "Required packaged file is missing: $requiredFile"
		}
	}
}
catch {
	Write-Host "Build failed: $_" -ForegroundColor Red
	exit 1
}
finally {
	Pop-Location
}

exit 0
