using System.Runtime.InteropServices;
using Netch.Controllers;
using Netch.Models;
using Netch.Utils;

namespace Netch.Services;

// Use the same C++ matcher as WDSocks before a scene switch. Load only the
// shipped helper, independently of NF and the forwarding process.
internal static class WinDivertMatcher
{
    internal const string Library = @"bin\RouteHelper.bin";
    internal static readonly string[] Exports = ["nr_create", "nr_add", "nr_match", "nr_candidates", "nr_running", "nr_free"];

    private static MessageException Unavailable() =>
        new(i18N.TranslateFormat("Invalid WinDivert component: {0}.", Library));

    internal static unsafe int Check(WinDivertCheck plan, bool scan)
    {
        if (!NativeLibrary.TryLoad(Path.Combine(Global.NetchDir, Library), out var module))
            throw Unavailable();
        try
        {
            var create = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(module, "nr_create");
            var add = (delegate* unmanaged[Cdecl]<nint, char*, int, int>)NativeLibrary.GetExport(module, "nr_add");
            var running = (delegate* unmanaged[Cdecl]<nint, int, int>)NativeLibrary.GetExport(module, "nr_running");
            var free = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(module, "nr_free");
            var rules = create();
            if (rules == 0)
                throw Unavailable();
            try
            {
                void Add(IEnumerable<string> patterns, int group)
                {
                    foreach (var pattern in patterns)
                        fixed (char* data = pattern)
                            if (pattern.Contains('\0') || add(rules, data, group) == 0)
                                throw new MessageException(NFController.GenerateInvalidRulesMessage([pattern]));
                }

                Add(plan.Exclusions(null), 0);
                for (var i = 0; i < plan.Groups.Length; i++)
                    Add(plan.Groups[i].Programs, i + 1);
                var pid = scan ? running(rules, plan.Parent ? 1 : 0) : 0;
                return pid >= 0 ? pid : throw Unavailable();
            }
            finally { free(rules); }
        }
        catch (EntryPointNotFoundException) { throw Unavailable(); }
        finally { NativeLibrary.Free(module); }
    }
}
