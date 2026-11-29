using System.Diagnostics;
using System.Text;
using Netch.Controllers;
using Netch.Services;
using Netch.Utils;

namespace Netch.App.Services;

internal static class AppUpdate
{
    public static async Task RestartAsync(string archive, DownloadTransfer transfer, string version, string historyPath)
    {
        string? staging = null;
        try
        {
            Downloads.ReportProgress(transfer, new TransferProgress(TransferStage.Extracting));
            staging = Directory.CreateTempSubdirectory("netch-update-").FullName;
            await Task.Run(() => UpdateArchiveExtractor.ExtractToDirectory(archive, staging,
                Downloads.ExtractionProgress(transfer), transfer.Token), transfer.Token);
            Downloads.ReportProgress(transfer, new TransferProgress(TransferStage.Verifying));
            var source = File.Exists(Path.Combine(staging, "Netch.App.exe")) ? staging : Path.Combine(staging, "Netch");
            foreach (var relative in new[] { "Netch.App.exe", @"bin\nfdriver.sys", @"bin\Redirector.bin" })
                if (!File.Exists(Path.Combine(source, relative)))
                    throw new InvalidDataException($"The update archive is missing {relative}.");

            var script = Path.Combine(staging, "install.ps1");
            await File.WriteAllTextAsync(script, Installer, new UTF8Encoding(true), transfer.Token);
            if (App.IsExiting)
                throw new InvalidOperationException(i18N.Translate("Netch is closing. Restart Netch to update."));
            transfer.BeginInstall();
            Downloads.ReportProgress(transfer, new TransferProgress(TransferStage.LaunchingUpdater));
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var info = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            foreach (var arg in new[] { "-NoProfile", "-STA", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-Previous", Environment.ProcessId.ToString(), "-Source", source, "-Staging", staging,
                         "-Destination", Global.NetchDir, "-Version", version, "-HistoryPath", historyPath,
                         "-AppName", UpdateChecker.Name, "-Title", i18N.Translate("Netch update"),
                         "-Waiting", i18N.Translate("Waiting for Netch to close…"),
                         "-Installing", i18N.Translate("Installing update…"),
                         "-Restoring", i18N.Translate("Restoring previous files…"),
                         "-Restarting", i18N.Translate("Restarting Netch…"),
                         "-Failure", i18N.Translate("Update failed"),
                         "-ExitTimeout", i18N.Translate("Netch did not shut down within 30 seconds.") })
                info.ArgumentList.Add(arg);
            using var worker = Process.Start(info) ?? throw new InvalidOperationException("The updater could not start.");
        }
        catch
        {
            try { if (staging != null) Directory.Delete(staging, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning(e, "Could not remove update staging directory");
            }
            throw;
        }
        finally
        {
            Downloads.DeleteUpdateFile(archive);
        }
        Downloads.ReportProgress(transfer, new TransferProgress(TransferStage.Restarting));
        await App.ExitAsync();
    }

    private const string Installer = """
        param([int]$Previous, [string]$Source, [string]$Staging, [string]$Destination,
              [string]$Version, [string]$HistoryPath, [string]$AppName,
              [string]$Title, [string]$Waiting, [string]$Installing, [string]$Restoring,
              [string]$Restarting, [string]$Failure, [string]$ExitTimeout)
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
            Add-Content -LiteralPath $errorLog -Value $message -ErrorAction Continue
            $null = [Windows.Forms.MessageBox]::Show($form, $message, $Failure, 'OK', 'Error')
        }

        function Save-UpdateResult([bool]$Success, [string]$Message, [bool]$ReplaceLatest = $false) {
            $temporary = $HistoryPath + '.tmp'
            try {
                $history = @()
                if ([IO.File]::Exists($HistoryPath)) {
                    $history = Get-Content -LiteralPath $HistoryPath -Raw | ConvertFrom-Json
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
                Add-Content -LiteralPath $errorLog -Value $_ -ErrorAction Continue
                return $false
            } finally {
                Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue
            }
        }

        $backup = Join-Path $Destination ('.netch-update-' + [Guid]::NewGuid().ToString('N'))
        $changed = [System.Collections.Generic.List[string]]::new()
        $staged = $null
        $restored = $true
        $hadApp = [IO.File]::Exists($exe)
        $resultSaved = $false
        $failed = $false
        $form.Show()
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
        } catch {
            Show-Failure $_
            $form.Dispose()
            exit 1
        }
        try {
            Show-Stage $Installing
            $files = @(Get-ChildItem -LiteralPath $Source -File -Recurse -Force | Where-Object {
                $_.Name -ne 'install.ps1' -and $_.FullName.Substring($Source.Length + 1) -notmatch '^(data|logging|mode)\\'
            })
            foreach ($file in $files) {
                $relative = $file.FullName.Substring($Source.Length + 1)
                Show-Stage "$Installing $($changed.Count)/$($files.Count)  $relative" $changed.Count $files.Count
                $target = Join-Path $Destination $relative
                $original = Join-Path $backup $relative
                New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
                $staged = $target + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
                [IO.File]::Copy($file.FullName, $staged)
                if ([IO.File]::Exists($target)) {
                    New-Item -ItemType Directory -Force -Path (Split-Path $original) | Out-Null
                    [IO.File]::Replace($staged, $target, $original)
                } else {
                    [IO.File]::Move($staged, $target)
                }
                $changed.Add($relative)
                $staged = $null
            }
            Show-Stage "$Installing $($changed.Count)/$($files.Count)" $changed.Count $files.Count
            Show-Stage $Restarting
            $resultSaved = Save-UpdateResult $true ''
            Start-Process -FilePath $exe -WorkingDirectory $Destination
        }
        catch {
            $failed = $true
            $problem = $_
            $failedStage = $label.Text
            Show-Stage $Restoring
            for ($i = $changed.Count - 1; $i -ge 0; $i--) {
                $relative = $changed[$i]
                $target = Join-Path $Destination $relative
                $original = Join-Path $backup $relative
                try {
                    if ([IO.File]::Exists($original)) { [IO.File]::Replace($original, $target, [NullString]::Value) }
                    else { [IO.File]::Delete($target) }
                } catch {
                    $restored = $false
                    Add-Content -LiteralPath $errorLog -Value $_ -ErrorAction Continue
                }
            }
            $label.Text = $failedStage
            $null = Save-UpdateResult $false ($failedStage + [Environment]::NewLine + $problem) $resultSaved
            Show-Failure $problem
        }
        if ($staged) { Remove-Item -LiteralPath $staged -Force -ErrorAction SilentlyContinue }
        if (-not $restored) {
            $form.Dispose()
            exit 1
        }
        foreach ($candidate in @($backup, $Staging)) {
            $path = [IO.Path]::GetFullPath($candidate)
            if ($path.StartsWith([IO.Path]::GetFullPath($Destination).TrimEnd('\') + '\.netch-update-', [StringComparison]::OrdinalIgnoreCase) -or
                $path.StartsWith([IO.Path]::GetTempPath().TrimEnd('\') + '\netch-update-', [StringComparison]::OrdinalIgnoreCase)) {
                Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        if ($failed -and $hadApp) {
            Show-Stage $Restarting
            try { Start-Process -FilePath $exe -WorkingDirectory $Destination }
            catch { Show-Failure $_ }
        }
        $form.Dispose()
        if ($failed) { exit 1 }
        """;
}
