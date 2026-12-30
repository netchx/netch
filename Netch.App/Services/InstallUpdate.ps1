param([int]$Previous, [string]$Source, [string]$Staging, [string]$Destination,
      [string]$Version, [string]$HistoryPath, [string]$AppName,
      [string]$Title, [string]$Waiting, [string]$Installing,
      [string]$Restarting, [string]$Failure, [string]$ExitTimeout, [string]$PreservedCoreFiles = '')
$ErrorActionPreference = 'Stop'
$exe = Join-Path $Destination 'Netch.App.exe'
$errorLog = Join-Path $Destination 'data\update-error.log'
Add-Type -AssemblyName System.Windows.Forms
[Windows.Forms.Application]::EnableVisualStyles()
$form = [Windows.Forms.Form]::new()
$form.Text = $Title
$form.Width = 460
$form.Height = 112
$form.StartPosition = 'CenterScreen'
$form.FormBorderStyle = 'FixedDialog'
$form.ControlBox = $false
$label = [Windows.Forms.Label]::new()
$label.SetBounds(16, 12, 412, 20)
$label.AutoEllipsis = $true
$progress = [Windows.Forms.ProgressBar]::new()
$progress.SetBounds(16, 38, 412, 12)
$form.Controls.Add($label)
$form.Controls.Add($progress)

function Show-Stage([string]$Text, [int]$Completed = 0, [int]$Total = 0) {
    $label.Text = $Text
    if ($Total -gt 0) {
        $progress.Style = 'Continuous'
        $progress.Maximum = $Total
        $progress.Value = $Completed
    } else {
        $progress.Style = 'Marquee'
    }
    [Windows.Forms.Application]::DoEvents()
}

function Show-Failure($Problem) {
    $message = $label.Text + [Environment]::NewLine + $Problem
    New-Item -ItemType Directory -Force -Path (Split-Path $errorLog) -ErrorAction SilentlyContinue | Out-Null
    Add-Content -LiteralPath $errorLog -Encoding UTF8 -Value $message -ErrorAction Continue
    $null = [Windows.Forms.MessageBox]::Show($form, $message, $Failure, 'OK', 'Error')
}

function Save-UpdateResult([bool]$Success, [string]$Message, [bool]$ReplaceLatest = $false) {
    $temporary = $HistoryPath + '.tmp'
    try {
        $history = @()
        if ([IO.File]::Exists($HistoryPath)) {
            $history = [IO.File]::ReadAllText($HistoryPath) | ConvertFrom-Json
        }
        if ($ReplaceLatest) { $history = @($history | Select-Object -Skip 1) }
        $item = [ordered]@{
            Time = [DateTime]::Now.ToString('o')
            Name = $AppName
            Version = $Version
            Success = $Success
            Message = $Message
        }
        $items = @($item) + @($history | Select-Object -First 99)
        [IO.Directory]::CreateDirectory((Split-Path $HistoryPath)) | Out-Null
        [IO.File]::WriteAllText($temporary, (ConvertTo-Json -InputObject $items -Depth 4))
        if ([IO.File]::Exists($HistoryPath)) {
            [IO.File]::Replace($temporary, $HistoryPath, [NullString]::Value)
        } else {
            [IO.File]::Move($temporary, $HistoryPath)
        }
        return $true
    } catch {
        Add-Content -LiteralPath $errorLog -Encoding UTF8 -Value $_ -ErrorAction Continue
        return $false
    } finally {
        Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue
    }
}

function Publish-UpdateFiles($Changes) {
    $completed = 0
    $preserved = $PreservedCoreFiles -split '\|'
    $files = @(Get-ChildItem -LiteralPath $Source -File -Recurse -Force | Where-Object {
        $relative = $_.FullName.Substring($Source.Length + 1)
        $_.Name -ne 'install.ps1' -and $relative -notmatch '^(data|logging|mode)\\' -and $relative -notin $preserved
    })
    # Probe all destinations before replacing any file. Publish the launcher last.
    foreach ($file in $files) {
        $target = Join-Path $Destination $file.FullName.Substring($Source.Length + 1)
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        if ([IO.File]::Exists($target)) {
            [IO.File]::Open($target, 'Open', 'ReadWrite', 'None').Dispose()
        }
    }
    foreach ($file in ($files | Sort-Object { $_.Name -eq 'Netch.App.exe' })) {
        $relative = $file.FullName.Substring($Source.Length + 1)
        Show-Stage "$Installing $($completed)/$($files.Count)  $relative" $completed $files.Count
        $target = Join-Path $Destination $relative
        if ([IO.File]::Exists($target)) {
            $backup = Join-Path $Rollback $relative
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($backup)) | Out-Null
            # ReplaceFile can move the original to its backup and then fail (Win32 1177).
            try {
                [IO.File]::Replace($file.FullName, $target, $backup)
            } finally {
                if ([IO.File]::Exists($backup)) {
                    $Changes.Push(@{ Target = $target; Backup = $backup })
                }
            }
        } else {
            [IO.File]::Move($file.FullName, $target)
            $Changes.Push(@{ Target = $target; Backup = $null })
        }
        $completed++
    }
    Show-Stage "$Installing $($completed)/$($files.Count)" $completed $files.Count
}

function Undo-UpdateFiles($Changes) {
    $errors = @()
    while ($Changes.Count) {
        $change = $Changes.Pop()
        try {
            if (!$change.Backup) {
                [IO.File]::Delete($change.Target)
            } elseif ([IO.File]::Exists($change.Target)) {
                [IO.File]::Replace($change.Backup, $change.Target, [NullString]::Value)
            } else {
                [IO.File]::Move($change.Backup, $change.Target)
            }
        } catch {
            $errors += "$($change.Target): $_"
        }
    }
    if ($errors.Count) { throw ($errors -join [Environment]::NewLine) }
}

function Invoke-Update {
    $changes = [Collections.Stack]::new()
    $rollback = Join-Path $Staging ('.rollback-' + [Guid]::NewGuid().ToString('N'))
    $keepStaging = $false
    $resultSaved = $false
    $failed = $false
    try {
        Show-Stage $Waiting
        $previousProcess = Get-Process -Id $Previous -ErrorAction SilentlyContinue
        if ($previousProcess) {
            $wait = [Diagnostics.Stopwatch]::StartNew()
            while (-not $previousProcess.WaitForExit(100)) {
                if ($wait.ElapsedMilliseconds -ge 30000) { throw $ExitTimeout }
                [Windows.Forms.Application]::DoEvents()
            }
        }
        Show-Stage $Installing
        Publish-UpdateFiles $changes
        Show-Stage $Restarting
        $resultSaved = Save-UpdateResult $true ''
        Start-Process -FilePath $exe -WorkingDirectory $Destination
    }
    catch {
        $failed = $true
        $problem = $_.ToString()
        try {
            Undo-UpdateFiles $changes
        } catch {
            $keepStaging = $true
            $problem += [Environment]::NewLine + "Rollback incomplete. Backups: $rollback" + [Environment]::NewLine + $_
        }
        $failedStage = $label.Text
        $null = Save-UpdateResult $false ($failedStage + [Environment]::NewLine + $problem) $resultSaved
        Show-Failure $problem
    }
    $path = [IO.Path]::GetFullPath($Staging)
    if (!$keepStaging -and [IO.Path]::GetDirectoryName($path).TrimEnd('\') -eq [IO.Path]::GetFullPath($Destination).TrimEnd('\') -and
        [IO.Path]::GetFileName($path) -match '^\.netch-stage-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue
    }
    return !$failed
}

$form.Show()
$success = Invoke-Update
$form.Dispose()
if (!$success) { exit 1 }
