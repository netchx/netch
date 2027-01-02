using System.ComponentModel;
using System.Diagnostics;
using Netch.Models;
using Netch.Utils;

namespace Netch.Controllers;

// Protection survives the forwarding process and may outlive the UI.
// A recovered guard must belong to this installation, Windows session and
// process lifetime. A PID by itself never grants permission to release it.
internal sealed class WinDivertGuard
{
    internal string SessionId { get; private init; } = Guid.NewGuid().ToString("N");
    internal string ExecutablePath { get; set; } = "";
    internal volatile int WatchPid;
    internal volatile int HoldPid;
    private bool Recovered { get; init; }
    private string EventName => $@"Local\WDSocks-Hold-Netch-{SessionId}";

    internal static WinDivertGuard? Recover(Process process, string expectedPath)
    {
        try
        {
            if (!string.Equals(process.MainModule?.FileName, expectedPath, StringComparison.OrdinalIgnoreCase))
                return null;
            var guard = new WinDivertGuard
            {
                SessionId = FormattableString.Invariant($"recover-{process.Id}-{process.StartTime.ToFileTimeUtc()}"),
                HoldPid = process.Id,
                Recovered = true,
                ExecutablePath = expectedPath
            };
            return guard.ProtectionConfirmed && !process.HasExited ? guard : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal bool ProtectionConfirmed
    {
        get
        {
            // Both events are published only after the WFP filters commit.
            if (!EventWaitHandle.TryOpenExisting(Recovered ? EventName : EventName + "-armed", out var marker))
                return false;
            using (marker)
                return Recovered || marker.WaitOne(0);
        }
    }

    internal bool Owns(int pid) => pid > 0 && (pid == WatchPid || pid == HoldPid) && ProtectionConfirmed;
    internal bool WatchIsAlive => IsHelperProcess(WatchPid);
    internal bool HasLiveGuard => ProtectionConfirmed || WatchIsAlive || IsHelperProcess(HoldPid);

    private bool IsHelperProcess(int pid)
    {
        if (pid <= 0)
            return false;
        try
        {
            using var watch = Process.GetProcessById(pid);
            return !watch.HasExited && string.Equals(watch.MainModule?.FileName, ExecutablePath,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }

    internal async Task ReleaseProtectionAsync()
    {
        if (!ProtectionConfirmed)
        {
            if (!HasLiveGuard)
                return;
            throw new MessageException(i18N.Translate("Waiting for WinDivert cleanup. Close the target application before retrying."));
        }
        if (!EventWaitHandle.TryOpenExisting(EventName, out var release))
        {
            if (!HasLiveGuard)
                return;
            throw new MessageException(i18N.Translate("Waiting for protection. Close the target application."));
        }
        using (release)
            release.Set();
        for (var i = 0; i < 100 && HasLiveGuard; i++)
            await Task.Delay(50);
        if (HasLiveGuard)
            throw new MessageException(i18N.Translate("Waiting for protection. Close the target application."));
    }
}
