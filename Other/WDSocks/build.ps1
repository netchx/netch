# Build, test and verify the in-repo WDSocks helper and pinned WinDivert 2.2.2-A x64 SDK.
[CmdletBinding()]
param(
    [Parameter()]
    [ValidateSet('Debug', 'Release')]
    [string]
    $Configuration = 'Release',

    [Parameter()]
    [string]
    $OutputPath = (Join-Path $PSScriptRoot 'bin'),

    [Parameter()]
    [string]
    $RouteHelperPath = '',

    [Parameter()]
    [switch]
    $TestOnly,

    [Parameter()]
    [switch]
    $VerifyOnly
)

$ErrorActionPreference = 'Stop'

if ($TestOnly -and $VerifyOnly) {
    throw 'Cannot combine -TestOnly and -VerifyOnly.'
}

$script:RequiredComponents = @('WDSocks.exe', 'WinDivert.dll', 'WinDivert64.sys')
$script:SdkComponents = @('WinDivert.dll', 'WinDivert64.sys')

function Read-ComponentPins {
    param([Parameter(Mandatory)][string]$ManifestPath)

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "WDSocks component manifest not found: $ManifestPath"
    }

    $raw = [IO.File]::ReadAllText($ManifestPath, [Text.UTF8Encoding]::new($false))
    $json = $raw | ConvertFrom-Json
    $pins = @{}
    foreach ($prop in $json.PSObject.Properties) {
        $pins[$prop.Name] = [string]$prop.Value
    }

    foreach ($name in $script:RequiredComponents) {
        if (-not $pins.ContainsKey($name) -or $pins[$name] -notmatch '^[0-9A-Fa-f]{64}$') {
            throw "Component manifest '$ManifestPath' is missing a valid SHA-256 entry for $name."
        }
        $pins[$name] = $pins[$name].ToUpperInvariant()
    }

    return $pins
}

function Assert-PinnedFiles {
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][hashtable]$Pins,
        [Parameter(Mandatory)][string[]]$Files,
        [switch]$RunExeVerify
    )

    foreach ($name in $Files) {
        $path = Join-Path $Directory $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Missing WDSocks component '$name' in '$Directory'."
        }

        $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToUpperInvariant()
        $expected = $Pins[$name]
        if ($actual -ne $expected) {
            throw "SHA-256 mismatch for $name in '$Directory'. Expected $expected, got $actual. Verify the WDSocks source, Go toolchain and SDK."
        }
    }

    if ($Files -contains 'WinDivert64.sys') {
        $driver = Join-Path $Directory 'WinDivert64.sys'
        $sig = Get-AuthenticodeSignature -LiteralPath $driver
        if ($sig.Status -ne 'Valid') {
            throw "WinDivert64.sys signature verification failed ($($sig.Status): $($sig.StatusMessage))."
        }
    }

    if ($RunExeVerify) {
        $exe = Join-Path $Directory 'WDSocks.exe'
        & $exe verify
        if ($LASTEXITCODE -ne 0) {
            throw "WDSocks SDK verification failed with exit code $LASTEXITCODE."
        }
    }
}

function Assert-LfLineEndings {
    param([Parameter(Mandatory)][string]$SourceDir)

    $files = @(
        Get-Item -LiteralPath (Join-Path $SourceDir 'go.mod'), (Join-Path $SourceDir 'go.sum') -ErrorAction Stop
    ) + @(
        Get-ChildItem -LiteralPath $SourceDir -File -Filter '*.go' | Sort-Object Name
    )
    if ($files.Count -le 2) {
        throw "No Go source files found in '$SourceDir'."
    }

    foreach ($file in $files) {
        $bytes = [IO.File]::ReadAllBytes($file.FullName)
        if ([Array]::IndexOf($bytes, [byte]13) -ge 0) {
            throw "Expected LF line endings in '$($file.Name)'. Check Git line endings (Other/WDSocks/.gitattributes) before building."
        }
    }
}

function Get-ExpectedGoVersion {
    param([Parameter(Mandatory)][string]$GoModPath)

    $content = [IO.File]::ReadAllText($GoModPath, [Text.UTF8Encoding]::new($false))
    $match = [regex]::Match($content, '(?m)^go\s+([0-9]+\.[0-9]+(?:\.[0-9]+)?)\s*$')
    if (-not $match.Success) {
        throw "Could not parse Go version from '$GoModPath'."
    }
    return $match.Groups[1].Value
}

function Resolve-NormalizedPath {
    param([Parameter(Mandatory)][string]$Path)

    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    return $resolved.TrimEnd('\', '/')
}

$manifestPath = Join-Path $PSScriptRoot 'components.json'
$pins = Read-ComponentPins -ManifestPath $manifestPath

if ($VerifyOnly) {
    $targetDir = Resolve-NormalizedPath -Path $OutputPath
    if (-not (Test-Path -LiteralPath $targetDir -PathType Container)) {
        throw "Verification directory not found: $targetDir"
    }
    Assert-PinnedFiles -Directory $targetDir -Pins $pins -Files $script:RequiredComponents -RunExeVerify
    exit 0
}

$sdkDir = Join-Path $PSScriptRoot 'sdk'
$licensesDir = Join-Path $PSScriptRoot 'licenses'
Assert-PinnedFiles -Directory $sdkDir -Pins $pins -Files $script:SdkComponents
Assert-LfLineEndings -SourceDir $PSScriptRoot

$repoRoot = Resolve-NormalizedPath -Path (Join-Path $PSScriptRoot '..\..')
$sourceDir = Resolve-NormalizedPath -Path $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($RouteHelperPath)) {
    $resolvedRouteHelper = Resolve-NormalizedPath -Path (Join-Path $repoRoot "RouteHelper\bin\$Configuration\RouteHelper.bin")
}
else {
    $resolvedRouteHelper = Resolve-NormalizedPath -Path $RouteHelperPath
}
if (-not (Test-Path -LiteralPath $resolvedRouteHelper -PathType Leaf)) {
    throw "RouteHelper.bin not found at '$resolvedRouteHelper'. Build RouteHelper ($Configuration x64) first."
}

$resolvedOutput = ''
if (-not $TestOnly) {
    $resolvedOutput = Resolve-NormalizedPath -Path $OutputPath
    $disallowed = @(
        $repoRoot,
        $sourceDir,
        (Resolve-NormalizedPath -Path $sdkDir),
        (Resolve-NormalizedPath -Path $licensesDir),
        (Join-Path $repoRoot '.git')
    )
    foreach ($blocked in $disallowed) {
        if ($resolvedOutput.Equals($blocked, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Choose a dedicated output directory outside tracked WDSocks source files: $resolvedOutput"
        }
    }
}

$goCmd = Get-Command 'go' -ErrorAction SilentlyContinue
if (-not $goCmd) {
    throw 'Go toolchain not found on PATH. Install Go 1.27.5 (windows/amd64).'
}
$goExe = $goCmd.Source
$expectedGoVersion = Get-ExpectedGoVersion -GoModPath (Join-Path $PSScriptRoot 'go.mod')

$envOverrides = [ordered]@{
    CGO_ENABLED  = '0'
    GOOS         = 'windows'
    GOARCH       = 'amd64'
    GOAMD64      = 'v1'
    GOTOOLCHAIN  = 'local'
    GOFLAGS      = $null
    GOEXPERIMENT = $null
}
$savedEnv = @{}
$tempRoot = [IO.Path]::GetTempPath().TrimEnd('\', '/')
$work = Join-Path $tempRoot ('netch-wdsocks-' + [Guid]::NewGuid().ToString('N'))

try {
    foreach ($key in $envOverrides.Keys) {
        $savedEnv[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $envOverrides[$key], 'Process')
    }

    $actualGoVersion = (& $goExe env GOVERSION).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to query Go toolchain version from '$goExe'."
    }
    if ($actualGoVersion -ne "go$expectedGoVersion") {
        throw "Expected Go go$expectedGoVersion (from Other/WDSocks/go.mod), found '$actualGoVersion' at '$goExe'."
    }

    New-Item -ItemType Directory -Path $work -Force | Out-Null
    Copy-Item -LiteralPath `
        $resolvedRouteHelper, `
        (Join-Path $sdkDir 'WinDivert.dll'), `
        (Join-Path $sdkDir 'WinDivert64.sys') `
        -Destination $work -Force

    # Compile and execute driver-independent unit tests in the isolated staging directory
    # so RouteHelper.bin and WinDivert.dll are resolved without polluting Other/WDSocks.
    $testBinary = Join-Path $work 'wdsocks.test.exe'
    Push-Location -LiteralPath $PSScriptRoot
    try {
        & $goExe test -mod=readonly -c -o $testBinary .
        if ($LASTEXITCODE -ne 0) {
            throw "WDSocks test compilation failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }

    Push-Location -LiteralPath $work
    try {
        & $testBinary '-test.v'
        if ($LASTEXITCODE -ne 0) {
            throw "WDSocks tests failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }

    if ($TestOnly) {
        exit 0
    }

    $exePath = Join-Path $work 'WDSocks.exe'
    Push-Location -LiteralPath $PSScriptRoot
    try {
        & $goExe build -mod=readonly -trimpath -buildvcs=false -o $exePath .
        if ($LASTEXITCODE -ne 0) {
            throw "WDSocks build failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }

    & $exePath verify
    if ($LASTEXITCODE -ne 0) {
        throw "WDSocks SDK verification failed with exit code $LASTEXITCODE."
    }

    Assert-PinnedFiles -Directory $work -Pins $pins -Files $script:RequiredComponents

    New-Item -ItemType Directory -Path $resolvedOutput -Force | Out-Null
    Copy-Item -LiteralPath `
        (Join-Path $work 'WDSocks.exe'), `
        (Join-Path $work 'WinDivert.dll'), `
        (Join-Path $work 'WinDivert64.sys') `
        -Destination $resolvedOutput -Force
}
finally {
    foreach ($key in $savedEnv.Keys) {
        [Environment]::SetEnvironmentVariable($key, $savedEnv[$key], 'Process')
    }
    if (Test-Path -LiteralPath $work -PathType Container) {
        $parent = [IO.Path]::GetDirectoryName($work).TrimEnd('\', '/')
        if ($parent.Equals($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $work -Recurse -Force
        }
    }
}

exit 0
