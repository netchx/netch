# Run the shipped file operations under Windows PowerShell, without starting WinUI or a real updater.
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot '..\Netch.App\Services\InstallUpdate.ps1'
$parseErrors = $null
$tree = [Management.Automation.Language.Parser]::ParseFile($installer, [ref]$null, [ref]$parseErrors)
if ($parseErrors) { throw $parseErrors[0] }

# Exercise the real error handler, history and cleanup. Only the UI and process launch are simulated.
function Show-Stage($Text, $Count, $Total) {
    $label.Text = $Text
    if ($Total -and $Count -eq $Total - 1 -and $scenario -eq 'late-lock') {
        $script:lock = [IO.File]::Open($exe, 'Open', 'Read', 'Read')
    }
}

function Show-Failure($Problem) { $script:failure = $Problem }

function Start-Process($FilePath, $WorkingDirectory) {
    $script:started = $true
    if ($scenario -eq 'rollback-lock') {
        $script:lock = [IO.File]::Open($helper, 'Open', 'Read', 'Read')
    }
    if ($scenario -ne 'success') { throw 'Failed to launch' }
}

function Assert-Content($File, $Expected) {
    if ([IO.File]::ReadAllText($File) -ne $Expected) { throw "Unexpected content in $File" }
}

foreach ($scenario in 'success', 'late-lock', 'partial-replace', 'restart-failure', 'rollback-lock') {
    foreach ($statement in $tree.EndBlock.Statements) {
        if ($statement -isnot [Management.Automation.Language.FunctionDefinitionAst] -or
            $statement.Name -in 'Show-Stage','Show-Failure') { continue }
        $code = $statement.Extent.Text
        if ($scenario -eq 'partial-replace' -and $statement.Name -eq 'Publish-UpdateFiles') {
            # Simulate ERROR_UNABLE_TO_MOVE_REPLACEMENT_2 after the original has been renamed.
            $call = '[IO.File]::Replace($file.FullName, $target, $backup)'
            $code = $code.Replace($call, 'if ($target -eq $exe) { [IO.File]::Move($target, $backup); throw "1177" } else { ' + $call + ' }')
        }
        . ([scriptblock]::Create($code))
    }
    $temp = [IO.Path]::GetTempPath()
    $root = Join-Path $temp ("netch-install-" + [Guid]::NewGuid().ToString("N"))
    $destination = Join-Path $root 'app'
    $staging = Join-Path $destination ('.netch-stage-' + [Guid]::NewGuid().ToString('N'))
    $source = $staging
    $exe = Join-Path $destination 'Netch.App.exe'
    $helper = Join-Path $destination 'bin\WDSocks.exe'
    $driverFiles = @('bin\WDSocks.exe', 'bin\WinDivert.dll', 'bin\WinDivert64.sys', 'bin\RouteHelper.bin', 'licenses\WDSocks.json')
    $added = Join-Path $destination 'new.txt'
    $historyPath = Join-Path $destination 'data\downloads.json'
    $errorLog = Join-Path $destination 'data\update-error.log'
    $label = @{ Text = '' }
    $previous = [int]::MaxValue
    $appName = 'Netch'
    $version = '2.0.0'
    $preservedCoreFiles = 'bin\custom.exe'
    $script:lock = $null
    $script:started = $false
    $script:failure = ''
    try {
        foreach ($relative in $driverFiles + @('bin\custom.exe', 'data\settings.json', 'mode\game.json', 'Netch.App.exe')) {
            foreach ($folder in $source, $destination) {
                $path = Join-Path $folder $relative
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
                [IO.File]::WriteAllText($path, $(if ($folder -eq $source) { 'new' } else { 'old' }))
            }
        }
        [IO.File]::WriteAllText((Join-Path $source 'new.txt'), 'new')
        $oldName = [string][char]0x8282 + [char]0x70b9
        [IO.File]::WriteAllText($historyPath, '[{"Name":"' + $oldName + '"}]')
        $ok = Invoke-Update
        if ($ok -ne ($scenario -eq 'success') -or $script:started -ne ($scenario -notin 'late-lock','partial-replace')) {
            throw "Unexpected install result in $scenario ($script:failure)"
        }
        $history = [IO.File]::ReadAllText($historyPath) | ConvertFrom-Json
        if ($history.Count -ne 2 -or $history[0].Success -ne $ok -or $history[1].Name -cne $oldName) {
            throw "Incorrect download history in $scenario"
        }
        Assert-Content (Join-Path $destination 'data\settings.json') 'old'
        Assert-Content (Join-Path $destination 'mode\game.json') 'old'
        Assert-Content (Join-Path $destination 'bin\custom.exe') 'old'
        $incomplete = $scenario -eq 'rollback-lock'
        if ([IO.Directory]::Exists($staging) -ne $incomplete) { throw "Incorrect staging cleanup in $scenario" }
        if ($incomplete) {
            $backup = (Get-ChildItem -LiteralPath $staging -Directory -Force -Filter '.rollback-*').FullName
            Assert-Content (Join-Path $backup 'bin\WDSocks.exe') 'old'
            if (!$script:failure.Contains($backup)) { throw 'Backup location missing' }
        }
        if ($scenario -eq 'partial-replace' -and !$script:failure.Contains('1177')) { throw 'Expected partial failure' }
        Assert-Content $exe $(if ($ok) { 'new' } else { 'old' })
        foreach ($file in $driverFiles) {
            $target = Join-Path $destination $file
            Assert-Content $target $(if ($ok -or ($incomplete -and $target -eq $helper)) { 'new' } else { 'old' })
        }
        if ([IO.File]::Exists($added) -ne $ok) { throw "Incorrect new file state in $scenario" }
        Write-Output "Passed: $scenario"
    } finally {
        if ($script:lock) { $script:lock.Dispose() }
        $full = [IO.Path]::GetFullPath($root)
        if ([IO.Path]::GetDirectoryName($full) -eq $temp.TrimEnd('\') -and
            [IO.Path]::GetFileName($full) -match '^netch-install-[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $full -Recurse -Force
        }
    }
}
Write-Output 'Installer publish and rollback tests passed.'
