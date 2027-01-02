param([Parameter(Mandatory)][string]$Package)

$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot)
$bin = Join-Path $repo 'Netch.App\bin\x64\Release'
$obj = Join-Path $repo 'Netch.App\obj\x64\Release'
$linked = Join-Path $obj 'linked'
$run = [IO.Directory]::CreateTempSubdirectory('netch-trim-').FullName
try {
    # Compile separately so none of the smoke tests can influence what the linker retained.
    $hostDir = Join-Path $run 'host'
    dotnet build "$PSScriptRoot\Netch.TrimSmoke.csproj" -c Release -o $hostDir --nologo
    if ($LASTEXITCODE) { throw 'Failed to build trim smoke host.' }
    Copy-Item -LiteralPath "$hostDir\Netch.TrimSmoke.exe", "$hostDir\Netch.TrimSmoke.dll" -Destination $run
    Get-ChildItem -LiteralPath $linked -File -Filter '*.dll' | Copy-Item -Destination $run
    Copy-Item -LiteralPath "$bin\Netch.App.runtimeconfig.json" -Destination "$run\Netch.TrimSmoke.runtimeconfig.json"

    # The single-file host carries its own native runtime. Restore only that native list for the
    # standalone test host. All managed assemblies and their dependency graph come from ILLink.
    $build = Get-Content -LiteralPath "$bin\Netch.App.deps.json" -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
    $publish = Get-Content -LiteralPath "$obj\Netch.App.deps.json" -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
    $target = $publish.targets[$publish.runtimeTarget.name]
    $runtime = $target.Keys | Where-Object { $_ -like 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/*' }
    $native = $build.targets[$build.runtimeTarget.name][$runtime].native
    if (!$native.Contains('coreclr.dll')) { throw 'Missing native .NET runtime.' }
    $target[$runtime].native = $native
    # The WinUI module initializer also loads Windows App SDK native DLLs.
    foreach ($file in Get-ChildItem -LiteralPath $bin -File -Filter '*.dll') {
        if (Test-Path -LiteralPath (Join-Path $run $file.Name)) { continue }
        try { $null = [Reflection.AssemblyName]::GetAssemblyName($file.FullName) }
        catch [BadImageFormatException] { Copy-Item -LiteralPath $file.FullName -Destination $run }
    }
    $publish | ConvertTo-Json -Depth 64 | Set-Content -LiteralPath "$run\Netch.TrimSmoke.deps.json" -Encoding UTF8

    Copy-Item -LiteralPath "$Package\mode" -Destination "$run\mode" -Recurse
    New-Item -ItemType Directory -Path "$run\bin" -Force | Out-Null
    Copy-Item -LiteralPath "$Package\bin\RouteHelper.bin" -Destination "$run\bin"
    Copy-Item -LiteralPath "$repo\Tests\UpdateVector.json" -Destination $run
    $modes = @(Get-ChildItem -LiteralPath "$repo\Storage\mode-v2" -Recurse -File -Filter '*.json').Count
    # The smoke host locks these files on first read, then verifies that retry loads the original data.
    New-Item -ItemType Directory -Path "$run\data\pac" -Force | Out-Null
    '[null,{"Time":"2026-01-01T00:00:00Z","Name":"Netch","Version":"sample","Success":true}]' |
        Set-Content -LiteralPath "$run\data\downloads.json" -Encoding UTF8
    '{"SynchronizedAt":"2026-01-01T00:00:00Z"}' |
        Set-Content -LiteralPath "$run\data\pac\.manifest.json" -Encoding UTF8

    Push-Location -LiteralPath $run
    try {
        & .\Netch.TrimSmoke.exe $modes
        if ($LASTEXITCODE) { throw "Trim smoke failed with exit code $LASTEXITCODE." }
        Get-Content -LiteralPath 'passed.txt' -Encoding UTF8
    } finally {
        Pop-Location
    }
} finally {
    $path = (Resolve-Path -LiteralPath $run).Path
    if ([IO.Path]::GetDirectoryName($path) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        [IO.Path]::GetFileName($path) -match '^netch-trim-[a-z0-9.]+$') {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
