param([Parameter(Mandatory)][string]$Name)
$ErrorActionPreference = 'Stop'
$candidate = node Other/updates/cli.mjs probe $Name | ConvertFrom-Json
if ($LASTEXITCODE -or !$candidate) { throw 'Cannot verify upstream release' }
$work = New-Item -ItemType Directory -Path (Join-Path $env:RUNNER_TEMP ([Guid]::NewGuid()))
$archive = Join-Path $work 'core.zip'
Invoke-WebRequest -Uri $candidate.address -OutFile $archive -MaximumRetryCount 2
if ((Get-Item $archive).Length -ne $candidate.size -or (Get-FileHash $archive).Hash -ne $candidate.sha256) {
    throw 'Archive mismatch'
}

$entry = switch ($Name) {
    'Mihomo' { 'mihomo-windows-amd64-v1.exe' }
    'sing-box' { 'sing-box.exe' }
    'Xray-core' { 'xray.exe' }
    'tun2socks' { 'tun2socks-windows-amd64.exe' }
    'pcap2socks' { 'pcap2socks.exe' }
    'WinTUN' { 'wintun/bin/amd64/wintun.dll' }
}
$dir = if ($Name -eq 'sing-box') { 'Storage/sing_box' } else { 'Other/release' }
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$file = if ($Name -eq 'Mihomo') { 'mihomo.exe' } else { Split-Path $entry -Leaf }
$target = Join-Path $dir $file
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $hits = @($zip.Entries | Where-Object { if ($Name -eq 'WinTUN') { $_.FullName -ceq $entry } else { $_.Name -ceq $entry } })
    if ($hits.Count -ne 1) { throw 'Missing or ambiguous archive entry' }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($hits[0], $target, $true)
    if ($Name -eq 'sing-box') {
        $dll = $zip.GetEntry($hits[0].FullName.Replace('sing-box.exe','libcronet.dll'))
        if (!$dll -or !$dll.Length) { throw 'Missing matching libcronet.dll' }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($dll, (Join-Path $dir 'libcronet.dll'), $true)
    }
} finally { $zip.Dispose() }

if ($Name -in 'Mihomo','sing-box','Xray-core') {
    dotnet test Tests/Tests.csproj -c Release -p:Platform=x64 --filter FullyQualifiedName~GeneratedConfigsPassCoreSchemaChecksWhenBinariesExist --logger 'trx;LogFileName=compat.trx'
    if ($LASTEXITCODE) { throw 'Generated configuration failed' }
    [xml]$results = Get-Content Tests/TestResults/compat.trx -Raw -Encoding utf8
    if ($results.TestRun.ResultSummary.Counters.passed -ne '1') { throw 'No schema test ran' }
}
if ($Name -eq 'WinTUN') {
    if ((Get-Item $target).VersionInfo.FileVersion -ne $candidate.version) { throw 'WinTUN version mismatch' }
    $module = [Runtime.InteropServices.NativeLibrary]::Load((Resolve-Path $target).Path)
    try {
        foreach ($symbol in 'WintunCreateAdapter','WintunStartSession','WintunEndSession','WintunCloseAdapter') {
            [Runtime.InteropServices.NativeLibrary]::GetExport($module,$symbol) | Out-Null
        }
    } finally { [Runtime.InteropServices.NativeLibrary]::Free($module) }
} elseif ($Name -eq 'pcap2socks') {
    # Npcap is not installed on hosted runners. Only the previously reviewed binary is eligible.
    if ((Get-FileHash $target).Hash -ne (Import-PowerShellDataFile Other/cores.psd1).pcap2socks.BinarySha256) {
        throw 'New pcap2socks needs validation on a runner with Npcap before approval'
    }
} else {
    $arg = switch ($Name) { 'Mihomo' { '-v' } 'tun2socks' { '--version' } default { 'version' } }
    $out = & $target $arg 2>&1 | Out-String
    if ($LASTEXITCODE -or $out -notmatch ('(?<!\d)' + [regex]::Escape($candidate.version) + '(?![\d.-])')) { throw 'Version mismatch' }
    if ($Name -eq 'tun2socks') {
        $help = & $target --help 2>&1 | Out-String
        if ($help -notmatch '-device' -or $help -notmatch '-proxy') { throw 'Incompatible command line' }
    }
}
"sha256=$($candidate.sha256)" | Out-File -Encoding utf8 -Append $env:GITHUB_OUTPUT
