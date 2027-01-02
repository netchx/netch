using System.ComponentModel;
using System.Runtime.InteropServices;
using Netch.Models;
using Netch.Utils;
using Windows.Win32;
using Windows.Win32.System.Services;
using static Netch.Interops.Redirector;

namespace Netch.Controllers;

internal sealed class RedirectorStartException(string message, string detail) : MessageException(message)
{
    internal string Detail { get; } = detail;

    internal static RedirectorStartException Create(InitFailure failure)
    {
        if (failure.Stage != "nf_init")
            return Describe(failure);

        // Query only after nf_init fails. Never start or reinstall the driver here.
        using var manager = PInvoke.OpenSCManager(null, null, PInvoke.SC_MANAGER_CONNECT);
        if (manager.IsInvalid)
            return Describe(failure, queryError: Marshal.GetLastPInvokeError());

        using var service = PInvoke.OpenService(manager, "netfilter2", PInvoke.SERVICE_QUERY_STATUS);
        if (service.IsInvalid || !PInvoke.QueryServiceStatus(service, out var status))
            return Describe(failure, queryError: Marshal.GetLastPInvokeError());

        return Describe(failure, status);
    }

    internal static RedirectorStartException Describe(InitFailure failure, SERVICE_STATUS? status = null,
        int? queryError = null)
    {
        var (stage, code, rule) = failure;
        var detail = $"Redirector {stage}";
        if (stage == "nf_addRule")
            return new RedirectorStartException(
                i18N.TranslateFormat("NetFilter could not apply rule {0} (status {1}).", rule, code),
                $"{detail} NF_STATUS={code} rule={rule}");

        if (stage != "nf_init")
            return new RedirectorStartException(
                i18N.TranslateFormat("Process mode failed to start ({0}). Open the logs for details.", stage),
                code == 0 ? detail : $"{detail} code={code}");

        detail += $" NF_STATUS={code}";
        var message = i18N.TranslateFormat("NetFilter initialization failed (status {0}). Try TUN mode.", code);
        if (status is { } driver)
        {
            var exit = driver.dwWin32ExitCode;
            detail += $" netfilter2 {driver.dwCurrentState} WIN32_EXIT_CODE={exit} (0x{exit:X})" +
                      $" SERVICE_EXIT_CODE={driver.dwServiceSpecificExitCode}";
            if (driver.dwCurrentState == SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED && exit != 0)
            {
                detail += $" {new Win32Exception((int)exit).Message}";
                if (exit != (uint)Windows.Win32.Foundation.WIN32_ERROR.ERROR_SERVICE_NEVER_STARTED)
                    message = i18N.TranslateFormat("The NetFilter driver failed to start (Windows error {0}). Try TUN mode.", exit);
            }
        }
        else if (queryError is int error)
            detail += $" netfilter2 status query failed ({error}): {new Win32Exception(error).Message}";

        const int rebootRequired = -5; // NF_STATUS_REBOOT_REQUIRED in nfevents.h
        if (code == rebootRequired)
            message = i18N.Translate("NetFilter requires a restart. Restart Windows and try again.");

        return new RedirectorStartException(message, detail);
    }
}
