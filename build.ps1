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
	$Version = ''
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

function Test-OtherCoresCurrent {
	$expectedHashes = @{
		'.\Other\release\pcap2socks.exe'                  = 'de84f4a32c8c9d4888197345d52ba793e4bdf510614852e76f336f627e43def3'
		'.\Other\release\tun2socks-windows-amd64.exe'     = '076b3c3d6a372bae3f49f2b415a4105f70c30a3ed3caaed7979390e649892559'
		'.\Other\release\wintun.dll'                      = 'e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce'
		'.\Other\release\xray.exe'                        = '1ca7a2cf61ba2c5d20b21a80d405b57933939751081cb289f07bd8ddf7cc3185'
		'.\Other\release\mihomo.exe'                      = $null
	}

	foreach ($entry in $expectedHashes.GetEnumerator()) {
		if (-Not (Test-Path $entry.Key)) {
			return $false
		}
		if ($entry.Value) {
			$actual = (Get-FileHash $entry.Key -Algorithm SHA256).Hash.ToLowerInvariant()
			if ($actual -ne $entry.Value) {
				return $false
			}
		}
	}

	return $true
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
		Copy-Item -LiteralPath "$storagePath\sing_box" -Destination 'bin' -Recurse -Force

		# The GeoIP database is only used to show the exit country. A network
		# hiccup should not fail the whole build when a local copy is available.
		$geoIpTarget = 'bin\GeoLite2-Country.mmdb'
		$geoIpFallback = Join-Path $storagePath 'GeoLite2-Country.mmdb'
		try {
			Invoke-WebRequest -Uri 'https://raw.githubusercontent.com/Loyalsoldier/geoip/release/Country.mmdb' -OutFile $geoIpTarget
		}
		catch {
			if (Test-Path -LiteralPath $geoIpFallback) {
				Write-Warning "Download GeoIP database failed, using $geoIpFallback"
				Copy-Item -LiteralPath $geoIpFallback -Destination $geoIpTarget -Force
			}
			else {
				Write-Warning "Download GeoIP database failed and no local copy exists: $_"
			}
		}

		New-Item -ItemType Directory -Name 'pac' -Path 'bin' -Force | Out-Null
		foreach ($pacName in @('proxy-list.txt', 'gfw.txt', 'direct-list.txt')) {
			$pacTarget = "bin\pac\$pacName"
			$pacFallback = Join-Path $storagePath "pac\$pacName"
			$downloaded = $false
			foreach ($pacUrl in @(
				"https://raw.githubusercontent.com/Loyalsoldier/v2ray-rules-dat/release/$pacName",
				"https://cdn.jsdelivr.net/gh/Loyalsoldier/v2ray-rules-dat@release/$pacName"
			)) {
				try {
					Invoke-WebRequest -Uri $pacUrl -OutFile $pacTarget
					$downloaded = $true
					break
				}
				catch {
					Write-Warning "Download PAC rule $pacName from $pacUrl failed: $_"
				}
			}
			if (-not $downloaded) {
				if (Test-Path -LiteralPath $pacFallback) {
					Write-Warning "Using local fallback $pacFallback for PAC rule $pacName"
					Copy-Item -LiteralPath $pacFallback -Destination $pacTarget -Force
				}
				else {
					Write-Warning "Download PAC rule $pacName failed and no local copy exists."
				}
			}
		}
	}
	finally {
		Pop-Location
	}

	if (-Not (Test-OtherCoresCurrent)) {
		# Scripts extracted from a downloaded archive carry the "downloaded from
		# the internet" mark, which a RemoteSigned execution policy refuses to
		# run. They are part of this source tree, so clear the mark first.
		Get-ChildItem -Path '.\Other' -Filter '*.ps1' -Recurse | Unblock-File

		# The core build scripts handle their own errors; do not let the strict
		# preference of this script turn their non-fatal messages into failures.
		$previousPreference = $ErrorActionPreference
		$ErrorActionPreference = 'Continue'
		try {
			& .\Other\build.ps1
		}
		finally {
			$ErrorActionPreference = $previousPreference
		}
		if ($LASTEXITCODE -ne 0) {
			throw "Building proxy cores failed with exit code $LASTEXITCODE"
		}
	}
	if (Test-Path '.\Other\release\*.bin') {
		Copy-Item -Force '.\Other\release\*.bin' "$OutputPath\bin"
	}
	Copy-Item -Force '.\Other\release\*.dll' "$OutputPath\bin"
	Copy-Item -Force '.\Other\release\*.exe' "$OutputPath\bin" -Exclude 'v2ray-sn.exe', 'tun2socks-windows-amd64-v3.exe'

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
	Copy-Item -LiteralPath "$storagePath\README.md" -Destination (Join-Path $licensePath 'Components.md') -Force
	if (-not (Test-Path -LiteralPath (Join-Path $OutputPath 'bin\sing_box\libcronet.dll') -PathType Leaf)) {
		throw 'Missing bin\sing_box\libcronet.dll in build output.'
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

	if ( $Configuration.Equals('Release') ) {
		Remove-Item -Force "$OutputPath\*.pdb" -ErrorAction SilentlyContinue
		Remove-Item -Force "$OutputPath\*.xml" -ErrorAction SilentlyContinue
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
