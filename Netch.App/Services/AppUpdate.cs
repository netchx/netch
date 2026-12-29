using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Netch.App.Helpers;
using Netch.Controllers;
using Netch.Models.GitHubRelease;
using Netch.Services;
using Netch.Utils;

namespace Netch.App.Services;

internal static class AppUpdate
{
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string path, out ulong available, IntPtr total, IntPtr free);

    private const string StagePrefix = ".netch-stage-";
    private const string ExtractionMarker = ".extracting";

    internal static void CleanInterruptedExtraction()
    {
        try
        {
            foreach (var dir in new DirectoryInfo(Global.NetchDir).EnumerateDirectories(StagePrefix + "*"))
            {
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    !Guid.TryParseExact(dir.Name.AsSpan(StagePrefix.Length), "N", out _) ||
                    !File.Exists(Path.Combine(dir.FullName, ExtractionMarker)))
                    continue;
                // Only unfinished extractions belong to the app. The installer owns the
                // directory once the marker is removed, including during the next launch.
                dir.Delete(recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Could not clean an interrupted app extraction");
        }
    }

    private static void CheckSpace(string directory, long required)
    {
        if (!GetDiskFreeSpaceEx(directory + Path.DirectorySeparatorChar, out var available, IntPtr.Zero, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if ((ulong)required > available)
            throw new IOException(i18N.Translate("Not enough disk space to stage the update."));
    }

    public static async Task RestartAsync(string archive, DownloadTransfer transfer, string version, string historyPath)
    {
        string? staging = null;
        try
        {
            Downloads.ReportProgress(transfer, new TransferProgress(TransferStage.Extracting));
            // Extract on the installation volume. All new files, including the launcher, must
            // fit before the updater exits Netch. Publishing only moves staged files.
            staging = Directory.CreateDirectory(Path.Combine(Global.NetchDir, $"{StagePrefix}{Guid.NewGuid():N}")).FullName;
            var marker = Path.Combine(staging, ExtractionMarker);
            File.WriteAllBytes(marker, []);
            await Task.Run(() => UpdateArchiveExtractor.ExtractToDirectory(archive, staging,
                Downloads.ExtractionProgress(transfer), transfer.Token, size => CheckSpace(staging, size)), transfer.Token);
            Downloads.ReportProgress(transfer, new TransferProgress(TransferStage.Verifying));
            var source = File.Exists(Path.Combine(staging, "Netch.App.exe")) ? staging : Path.Combine(staging, "Netch");
            foreach (var relative in new[] { "Netch.App.exe", @"bin\nfdriver.sys", @"bin\Redirector.bin" })
                if (!File.Exists(Path.Combine(source, relative)))
                    throw new InvalidDataException($"The update archive is missing {relative}.");

            var product = FileVersionInfo.GetVersionInfo(Path.Combine(source, "Netch.App.exe")).ProductVersion;
            if (product?.Split('+')[0] != version)
                throw new InvalidDataException("Netch.App.exe version mismatch.");
            var (preservedFiles, unknownVersions) = await SelectCoreFilesAsync(source, Bootstrap.BinDirectory, transfer.Token);
            if (unknownVersions.Count > 0 && !await Ui.ShowAsync(App.MainWindow?.Content?.XamlRoot,
                    i18N.Translate("Core versions could not be compared"),
                    Ui.Text(i18N.TranslateFormat("Continuing will install the bundled versions for: {0}.",
                        string.Join(", ", unknownVersions))),
                    i18N.Translate("Update and restart")).WaitAsync(transfer.Token))
            {
                transfer.Cancel();
                transfer.Token.ThrowIfCancellationRequested();
            }

            var script = Path.Combine(staging, "install.ps1");
            await File.WriteAllTextAsync(script, Installer, new UTF8Encoding(true), transfer.Token);
            if (App.IsExiting)
                throw new InvalidOperationException(i18N.Translate("Netch is closing. Restart Netch to update."));
            transfer.BeginInstall();
            File.Delete(marker);
            Downloads.ReportProgress(transfer, new TransferProgress(TransferStage.LaunchingUpdater));
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var info = new ProcessStartInfo(powershell) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            foreach (var arg in new[] { "-NoProfile", "-STA", "-ExecutionPolicy", "Bypass", "-File", script,
                         "-Previous", Environment.ProcessId.ToString(), "-Source", source, "-Staging", staging,
                         "-Destination", Global.NetchDir, "-Version", version, "-HistoryPath", historyPath,
                         "-AppName", UpdateChecker.Name, "-Title", i18N.Translate("Netch update"),
                         "-Waiting", i18N.Translate("Waiting for Netch to close…"),
                         "-Installing", i18N.Translate("Installing update…"),
                         "-Restarting", i18N.Translate("Restarting Netch…"),
                         "-Failure", i18N.Translate("Update failed"),
                         "-ExitTimeout", i18N.Translate("Netch did not shut down within 30 seconds.") })
                info.ArgumentList.Add(arg);
            if (preservedFiles.Count > 0)
            {
                info.ArgumentList.Add("-PreservedCoreFiles");
                info.ArgumentList.Add(string.Join("|", preservedFiles));
            }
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

    private static async Task<(List<string> PreservedFiles, List<string> UnknownVersions)> SelectCoreFilesAsync(
        string source, string installedBin, CancellationToken cancellationToken)
    {
        var packageBin = Path.Combine(source, "bin");
        var preservedFiles = new List<string>();
        var unknownVersions = new List<string>();
        foreach (var core in Downloads.Cores)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var packagedFiles = Downloads.CoreFiles(core, packageBin);
            if (!packagedFiles.Any(File.Exists))
                continue;
            if (Array.Find(packagedFiles, path => !File.Exists(path)) is { } missing)
                throw new InvalidDataException($"The update archive is missing {Path.GetRelativePath(source, missing)}.");

            if (packagedFiles.Length > 1 && !EnvironmentChecker.HasLibcronet(packagedFiles[1]))
                throw new InvalidDataException(i18N.Translate("Invalid libcronet.dll. Install a sing-box ZIP with the matching x64 DLL."));

            var installedFiles = Downloads.CoreFiles(core, installedBin);
            var versions = await Task.WhenAll(
                Downloads.ReadVersionAsync(core, installedFiles[0], cancellationToken),
                Downloads.ReadVersionAsync(core, packagedFiles[0], cancellationToken));
            if (core == Downloads.Pcap2Socks && Downloads.PcapDependencyIssues.Count > 0)
            {
                if (installedFiles.All(File.Exists))
                    preservedFiles.Add(Path.GetRelativePath(source, packagedFiles[0]));
                continue;
            }

            if (!CoreVersion.IsStable(versions[1]))
                throw new InvalidDataException(i18N.TranslateFormat(CoreVersion.StableRequirement, core.Name));
            if (!Downloads.CompleteCore(installedFiles))
                continue;
            if (versions[0].Length == 0)
                unknownVersions.Add(core.Name);
            else if (CoreVersion.IsStable(versions[0]) && Version.Parse(versions[0]) > Version.Parse(versions[1]))
                preservedFiles.AddRange(packagedFiles.Select(path => Path.GetRelativePath(source, path)));
        }
        return (preservedFiles, unknownVersions);
    }

    private const string Installer = """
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

        $completed = 0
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
            Show-Stage $Installing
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
                    [IO.File]::Replace($file.FullName, $target, [NullString]::Value)
                } else {
                    [IO.File]::Move($file.FullName, $target)
                }
                $completed++
            }
            Show-Stage "$Installing $($completed)/$($files.Count)" $completed $files.Count
            Show-Stage $Restarting
            $resultSaved = Save-UpdateResult $true ''
            Start-Process -FilePath $exe -WorkingDirectory $Destination
        }
        catch {
            $failed = $true
            $problem = $_
            $failedStage = $label.Text
            $null = Save-UpdateResult $false ($failedStage + [Environment]::NewLine + $problem) $resultSaved
            Show-Failure $problem
        }
        $path = [IO.Path]::GetFullPath($Staging)
        if ([IO.Path]::GetDirectoryName($path).TrimEnd('\') -eq [IO.Path]::GetFullPath($Destination).TrimEnd('\') -and
            [IO.Path]::GetFileName($path) -match '^\.netch-stage-[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue
        }
        $form.Dispose()
        if ($failed) { exit 1 }
        """;
}
