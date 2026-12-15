using Netch.Servers;
using Netch.Services;
using WindowsFirewallHelper;
using WindowsFirewallHelper.FirewallRules;

namespace Netch.Utils;

public static class Firewall
{
    private const string Netch = "Netch";

    // Enumerating every firewall rule through COM is slow on systems with many
    // rules. Check again only when an optional executable is installed.
    private static volatile bool _rulesVerified;

    public static void InvalidateCoreList() => _rulesVerified = false;

    private const string ManagedDescription = "Netch managed application rule";

    // Legacy rules without the management marker cannot be distinguished from user rules.
    internal static string RuleName(string path) => $"{Netch} - {path}";

    internal static bool MatchesCoreRule(string name, string? application, string? description, string executable) =>
        description == ManagedDescription && string.Equals(application, executable, StringComparison.OrdinalIgnoreCase) &&
        (name == Netch || string.Equals(name, RuleName(executable), StringComparison.OrdinalIgnoreCase));

    private static string[] ManagedPaths() =>
    [
        Global.NetchExecutable,
        Path.Combine(Bootstrap.BinDirectory, "mihomo.exe"),
        Path.Combine(Bootstrap.BinDirectory, "xray.exe"),
        Path.Combine(Bootstrap.BinDirectory, "sing-box.exe"),
        Path.Combine(Bootstrap.BinDirectory, "sing_box", "sing-box.exe"),
        Path.Combine(Bootstrap.BinDirectory, "pcap2socks.exe"),
        Path.Combine(Global.NetchDir, Constants.TUN2SocksFile)
    ];

    internal static bool IsUnmodifiedRule(FirewallWASRule rule) =>
        rule.Direction == FirewallDirection.Inbound && rule.Action == FirewallAction.Allow &&
        rule.Profiles == (FirewallProfiles.Private | FirewallProfiles.Public | FirewallProfiles.Domain) &&
        rule.NetworkInterfaceTypes == (NetworkInterfaceTypes.Lan | NetworkInterfaceTypes.Wireless | NetworkInterfaceTypes.RemoteAccess) &&
        rule.Interfaces is not { Length: > 0 } &&
        rule.Protocol.ProtocolNumber == FirewallProtocol.Any.ProtocolNumber &&
        rule.IsEnable && !rule.EdgeTraversal && string.IsNullOrEmpty(rule.ServiceName) &&
        rule.LocalAddresses is [var local] && local.ToString() == "*" &&
        rule.RemoteAddresses is [var remote] && remote.ToString() == "*";

    private static void RemoveManagedRules(string[] paths)
    {
        var rules = FirewallManager.Instance.Rules;
        var all = rules.ToList();
        foreach (var rule in all.OfType<FirewallWASRule>())
        {
            if (rule.Description != ManagedDescription ||
                !paths.Any(path => MatchesCoreRule(rule.Name, rule.ApplicationName, rule.Description, path)) ||
                !IsUnmodifiedRule(rule))
                continue;
            // Windows can remove by name. Leave ambiguous names alone, including old shared "Netch" rules.
            if (all.Count(other => string.Equals(other.Name, rule.Name, StringComparison.OrdinalIgnoreCase)) == 1)
                rules.Remove(rule);
        }
    }

    public static bool RemoveCoreRules(string executable)
    {
        InvalidateCoreList();
        try
        {
            if (!FirewallWAS.IsLocallySupported)
                return true;

            RemoveManagedRules([executable]);
            return true;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Could not remove Netch firewall rule for {Executable}", executable);
            return false;
        }
    }

    /// <summary>
    ///     Netch 自带程序添加防火墙
    /// </summary>
    public static void AddNetchFwRules()
    {
        if (_rulesVerified)
            return;

        if (!FirewallWAS.IsLocallySupported)
        {
            Log.Warning("Windows Firewall Locally Unsupported");
            return;
        }

        try
        {
            var installed = FirewallManager.Instance.Rules
                .Where(r => !string.IsNullOrEmpty(r.ApplicationName) && (r.Name == Netch || r.Name == RuleName(r.ApplicationName)))
                .Select(r => r.ApplicationName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Grant access only to known executables.
            string[] executables =
            [
                Global.NetchExecutable,
                Path.Combine(Bootstrap.BinDirectory, "mihomo.exe"),
                Path.Combine(Bootstrap.BinDirectory, "xray.exe"),
                SingboxController.FindExecutable(),
                Path.Combine(Bootstrap.BinDirectory, "pcap2socks.exe"),
                Path.Combine(Global.NetchDir, Constants.TUN2SocksFile)
            ];
            foreach (var path in executables)
                if (!installed.Contains(path) && File.Exists(path))
                    AddFwRule(RuleName(path), path);

            _rulesVerified = true;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Create Netch Firewall rules error");
        }
    }

    /// <summary>
    ///     清除防火墙规则 (Netch 自带程序)
    /// </summary>
    public static void RemoveNetchFwRules()
    {
        if (!FirewallWAS.IsLocallySupported)
            return;

        try
        {
            RemoveManagedRules(ManagedPaths());
            _rulesVerified = false;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Remove Netch Firewall rules error");
        }
    }

    #region 封装

    private static void AddFwRule(string ruleName, string exeFullPath)
    {
        var rule = new FirewallWASRule(ruleName,
            exeFullPath,
            FirewallAction.Allow,
            FirewallDirection.Inbound,
            FirewallProfiles.Private | FirewallProfiles.Public | FirewallProfiles.Domain)
        {
            Description = ManagedDescription
        };

        FirewallManager.Instance.Rules.Add(rule);
    }

    #endregion
}