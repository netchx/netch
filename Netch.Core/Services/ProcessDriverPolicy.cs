using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Netch.Controllers;
using Netch.Models;
using Netch.Models.Modes.ProcessMode;
using Netch.Servers;
using Netch.Utils;

namespace Netch.Services;

internal sealed record WinDivertGroup(string[] Programs, int? TcpRoute, int? UdpRoute,
    int ModeId = 0, string[]? Include = null, string[]? Exclude = null);

internal sealed record WinDivertCheck(WinDivertGroup[] Groups, string[] Bypass, IReadOnlyList<IPNetwork> Networks,
    IPEndPoint? SocksEndpoint, IPEndPoint? Dns, int? DnsRoute, IReadOnlyList<string> TrafficConflicts,
    IReadOnlyList<string> DnsConflicts, bool Parent = false, bool AllDestinations = false, bool DnsInScope = false,
    string? CorePath = null, bool Tcp = true, bool Udp = true, bool Icmp = false, int IcmpDelay = 10,
    bool Loopback = false, bool Intranet = true, bool DnsOnly = true, bool DnsProxy = true)
{
    internal bool RulesCompatible => TrafficConflicts.Count == 0 && DnsConflicts.Count == 0;
    internal IEnumerable<string> Programs => Groups.SelectMany(g => g.Programs).Distinct(StringComparer.Ordinal);
    internal IEnumerable<string> Exclusions(string? core) => Bypass.Concat(
        NFController.BuildSelfBypassRules(Global.NetchDir, Global.NetchExecutable, core ?? CorePath));
}

public static class ProcessDriverPolicy
{
    private static readonly IPNetwork[] CaptureNetworks =
        [IPNetwork.Parse("0.0.0.0/0"), IPNetwork.Parse("::/0")];

    public static string? UnavailableReason(ProcessDriver driver) => driver switch
    {
        ProcessDriver.NF => null,
        ProcessDriver.WinDivert => WinDivertUnavailableReason(),
        _ => i18N.Translate("Unknown process driver.")
    };

    private static string? WinDivertUnavailableReason()
    {
        var issues = EnvironmentChecker.GetProcessDriverIssues(ProcessDriver.WinDivert);
        return issues.Count == 0 ? null : string.Join(" ", issues.Select(i => i.Detail));
    }

    public static string? GetStartError(Server server, ModeComposition composition, SceneRoutePlan? plan,
        HotRuleOverlay? overlay = null)
    {
        var driver = Global.Settings.Redirector.Driver;
        if (composition.EffectiveProcessMode == null)
            return null;
        if (driver != ProcessDriver.WinDivert && WinDivertController.RecoveryPending)
            return i18N.Translate("Waiting for WinDivert cleanup. Close the target application before retrying.");
        if (driver == ProcessDriver.NF)
            return null;

        var check = driver == ProcessDriver.WinDivert
            ? Inspect(server, composition, plan, overlay ?? ConnectionTrackerService.Instance.PendingHotRules)
            : null;
        var reason = UnavailableReason(driver);
        if (reason == null && check is { RulesCompatible: true })
        {
            try
            {
                WinDivertMatcher.Check(check, scan: false);
                return null;
            }
            catch (MessageException e) { reason = e.Message; }
        }

        var lines = new List<string>();
        if (reason != null)
            lines.Add(reason);
        if (check != null)
            lines.AddRange(check.TrafficConflicts.Concat(check.DnsConflicts).Select(c => $"• {c}"));
        lines.Add(i18N.Translate("Resolve the conflicts or choose NF in Settings → Network if available."));
        return string.Join("\n", lines);
    }

    public static string ExecutableRule(string path) => Global.Settings.Redirector.Driver == ProcessDriver.WinDivert
        ? ConnectionTrackerService.BuildProcessRegexFromName(path) : Path.GetFileName(path).ToRegexString();

    public static void ValidateEditorRules(Redirector mode)
    {
        if (Global.Settings.Redirector.Driver == ProcessDriver.WinDivert)
        {
            var rules = Inspect(null, ModeComposer.Compose([mode]), null, new HotRuleOverlay());
            if (!rules.RulesCompatible)
                throw new InvalidDataException(string.Join("\n", rules.TrafficConflicts.Concat(rules.DnsConflicts)));
            WinDivertMatcher.Check(rules, scan: false);
            return;
        }

        NFController.ValidateProcessRules(mode.Handle.Concat(mode.Bypass));
    }

    internal static WinDivertCheck Inspect(Server? server, ModeComposition composition, SceneRoutePlan? plan,
        HotRuleOverlay overlay, IEnumerable<HotRuleEntry>? saved = null)
    {
        var mode = composition.EffectiveProcessMode ?? throw new ArgumentException("Process mode required.");
        var filter = ProcessFilter.Resolve(mode, Global.Settings.Redirector, plan);
        var edits = overlay.Entries;
        var (handle, bypass, include, exclude) = HotRuleOverlay.BuildEffectiveRules(mode, edits);
        var conflicts = new List<string>();
        var dns = new List<string>();

        if (filter.Icmp && filter.IcmpDelay is < 0 or > 60000)
            conflicts.Add(i18N.Translate("Invalid ICMP delay."));

        // Keep C++ regex_search patterns verbatim and preserve each group's canonical CIDRs.
        var groups = new List<WinDivertGroup>();
        var bypassPrograms = bypass.ToArray();
        if (plan == null)
        {
            var groupInclude = NormalizeIps(include, conflicts);
            var groupExclude = NormalizeIps(exclude, conflicts);
            if (handle.Count > 0)
                groups.Add(new(handle.ToArray(), null, null, 0, groupInclude, groupExclude));
        }
        else
        {
            var routeEdits = saved == null ? edits : saved.Concat(edits);
            var built = NFController.BuildGroups(plan, handle, routeEdits);
            if (built.Count == 0)
            {
                _ = NormalizeIps(include, conflicts);
                _ = NormalizeIps(exclude, conflicts);
                var invalidEdits = routeEdits
                    .Where(e => e.Kind is HotRuleKind.HandleIp or HotRuleKind.BypassIp &&
                                !RouteUtils.TryNormalizeIpOrCidr(e.Pattern, out _))
                    .Select(e => e.Pattern)
                    .ToList();
                if (invalidEdits.Count > 0)
                    conflicts.Add(NFController.GenerateInvalidIpRulesMessage(invalidEdits));
            }
            else
            {
                foreach (var group in built)
                {
                    if (group.Tcp < 0 || (group.Tcp > 0 && !plan.Outbounds.Any(o => o.Id == group.Tcp)))
                        conflicts.Add(i18N.Translate("The SOCKS5 route listener is unavailable."));
                    if (group.Udp < 0 || (group.Udp > 0 && !plan.Outbounds.Any(o => o.Id == group.Udp && (!filter.Udp || o.RequiresUdp))))
                        conflicts.Add(i18N.Translate("The SOCKS5 route listener is unavailable."));
                    var groupInclude = NormalizeIps(group.HandleIps, conflicts);
                    var groupExclude = NormalizeIps(group.BypassIps, conflicts);
                    groups.Add(new(group.Names.ToArray(), group.Tcp, group.Udp, group.ModeId, groupInclude, groupExclude));
                }
            }
        }

        var targets = groups.SelectMany(g => g.Programs).ToArray();
        if (targets.Any(string.IsNullOrWhiteSpace))
            conflicts.Add(i18N.Translate("Handle needs at least one process rule."));
        if (bypassPrograms.Any(string.IsNullOrWhiteSpace))
            conflicts.Add(NFController.GenerateInvalidRulesMessage(bypassPrograms.Where(string.IsNullOrWhiteSpace)));
        var corePath = ResolveCorePath(server, plan);
        if (targets.Any(t => ExactProcess(t) is { } literal && IsSelfBypass(literal, corePath)))
            conflicts.Add(i18N.Translate("Netch and its proxy programs must be excluded."));

        IPEndPoint? endpoint = null;
        if (plan == null && server != null)
        {
            var needsUdp = filter.Udp || (filter.Dns && filter.DnsProxy);
            if (needsUdp && !MainController.ServerSupportsUdp(server))
                conflicts.Add(i18N.Translate("The selected node cannot relay UDP."));
            var socks = CoreSelector.DirectSocks(server, composition.EffectiveModes, out var requireHttp);
            if (socks != null)
                endpoint = CheckEndpoint(socks, CaptureNetworks, conflicts, allDestinations: true, allowHostname: true);
            else if (server is ExternalCliServer && !requireHttp)
                endpoint = CheckEndpoint(new SocksServer { Address = IPAddress.Loopback.ToString(), Port = server.Port }, CaptureNetworks, conflicts, allDestinations: true);
            else
            {
                var address = Global.Settings.LocalAddress;
                if (CoreSelector.SelectCore(server) is CoreSelector.CoreKind.Mihomo or CoreSelector.CoreKind.ExternalCli &&
                    IPAddress.TryParse(address, out _))
                    address = MihomoController.ConnectAddress(address).ToString();
                endpoint = CheckEndpoint(new SocksServer(address, Global.Settings.Socks5LocalPort), CaptureNetworks, conflicts, allDestinations: true);
            }
        }
        else if (plan != null && plan.Outbounds.Any(o => o.RequiresUdp && !MainController.ServerSupportsUdp(o.Server)))
            conflicts.Add(i18N.Translate("The selected node cannot relay UDP."));

        IPEndPoint? dnsTarget = null;
        if (filter.Dns)
        {
            if (plan != null && filter.DnsProxy && !plan.Outbounds.Any(o => o.Id == plan.DnsRoute && o.RequiresUdp))
                dns.Add(i18N.Translate("The SOCKS5 route listener is unavailable."));
            if (IPEndPoint.TryParse(filter.DnsHost, out var host))
            {
                var dnsAddress = host.Address.IsIPv4MappedToIPv6 ? host.Address.MapToIPv4() : host.Address;
                if (!dnsAddress.Equals(IPAddress.Any) && !dnsAddress.Equals(IPAddress.IPv6Any))
                    dnsTarget = filter.DnsEndpoint();
                else
                    dns.Add(i18N.Translate("DNSHost must be an IP address with an optional port."));
            }
            else
                dns.Add(i18N.Translate("DNSHost must be an IP address with an optional port."));
        }
        return new(groups.ToArray(), bypassPrograms, CaptureNetworks, endpoint, dnsTarget, filter.Dns ? plan?.DnsRoute : null,
            conflicts.Distinct().ToArray(), dns, filter.Parent, AllDestinations: true,
            DnsInScope: filter.Dns, CorePath: corePath, Tcp: filter.Tcp, Udp: filter.Udp,
            Icmp: filter.Icmp, IcmpDelay: filter.IcmpDelay, Loopback: mode.FilterLoopback,
            Intranet: mode.FilterIntranet, DnsOnly: filter.DnsOnly, DnsProxy: filter.DnsProxy);
    }

    // Only identify definite self-targets here. Never rewrite a regex to this literal.
    internal static string? ExactProcess(string pattern)
    {
        if (string.IsNullOrEmpty(pattern) || !pattern.EndsWith('$'))
            return null;
        var path = pattern.StartsWith('^');
        var prefix = path ? "^" : new[] { @"\\", @"(^|\\)", @"(?:^|\\)" }.FirstOrDefault(p => pattern.StartsWith(p, StringComparison.Ordinal));
        if (prefix == null || pattern.Length <= prefix.Length + 1)
            return null;
        var body = pattern[prefix.Length..^1];
        string literal;
        try { literal = Regex.Unescape(body); }
        catch (ArgumentException) { return null; }
        if (literal.ToRegexString() != body || literal.Contains('/') || literal.Contains('\0'))
            return null;
        var name = Path.GetFileName(literal);
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith('.') || name.EndsWith(' '))
            return null;
        if (!path)
            return name == literal ? name : null;
        return Path.IsPathFullyQualified(literal) && Path.GetFullPath(literal) == literal ? literal : null;
    }

    private static string? ResolveCorePath(Server? server, SceneRoutePlan? plan)
    {
        var path = plan != null ? plan.CorePath : server is ExternalCliServer
            ? CustomCoreHelper.NormalizeExecutableInput(server.ProtoExtra.CliExecutable)
            : server == null ? null : CoreSelector.ResolveProbeCore(server).CustomExecutablePath;
        return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, Global.NetchDir);
    }

    private static bool IsSelfBypass(string process, string? customCore)
    {
        var byPath = Path.IsPathFullyQualified(process);
        bool Matches(string file) => process.Equals(byPath ? file : Path.GetFileName(file), StringComparison.OrdinalIgnoreCase);
        var bin = NFController.SelfBypassBinPrefix(Global.NetchDir);
        return Matches(Global.NetchExecutable) ||
            (customCore != null && Matches(customCore)) ||
            (byPath ? process.StartsWith(bin, StringComparison.OrdinalIgnoreCase) : File.Exists(Path.Combine(bin, process)));
    }

    private static string[] NormalizeIps(IEnumerable<string> rawIps, List<string> conflicts)
    {
        var invalid = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in rawIps)
        {
            if (!RouteUtils.TryNormalizeIpOrCidr(raw, out var cidr))
                invalid.Add(raw);
            else if (seen.Add(cidr))
                result.Add(cidr);
        }
        if (invalid.Count > 0)
            conflicts.Add(NFController.GenerateInvalidIpRulesMessage(invalid));
        return result.ToArray();
    }

    private static bool IsValidHostname(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var host = value.Trim();
        if (host.Length > 253 || host != value || host.Contains(':', StringComparison.Ordinal))
            return false;
        if (Uri.CheckHostName(host) != UriHostNameType.Dns)
            return false;
        var trimmed = host.TrimEnd('.');
        if (trimmed.Length == 0)
            return false;
        var lastDot = trimmed.LastIndexOf('.');
        var tld = lastDot >= 0 ? trimmed[(lastDot + 1)..] : trimmed;
        return !tld.All(char.IsAsciiDigit);
    }

    internal static IPEndPoint? CheckEndpoint(SocksServer socks, IReadOnlyList<IPNetwork> networks,
        List<string> conflicts, bool allDestinations = false, bool allowHostname = false)
    {
        var user = socks.Username ?? "";
        var password = socks.Password ?? "";
        if ((user.Length == 0) != (password.Length == 0) || user.Contains('\0') || password.Contains('\0') ||
            Encoding.UTF8.GetByteCount(user) > 255 || Encoding.UTF8.GetByteCount(password) > 255)
            conflicts.Add(i18N.Translate("SOCKS5 needs both credentials or neither, up to 255 UTF-8 bytes each."));

        if (socks.Port is <= 0 or > 65535)
        {
            conflicts.Add(i18N.Translate("Enter a valid SOCKS5 hostname or IP address and port."));
            return null;
        }
        if (!IPAddress.TryParse(socks.Address, out var ip))
        {
            if (allowHostname && IsValidHostname(socks.Address))
                return null;
            conflicts.Add(i18N.Translate("Enter a valid SOCKS5 hostname or IP address and port."));
            return null;
        }
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            conflicts.Add(i18N.Translate("Enter a valid SOCKS5 hostname or IP address and port."));
            return null;
        }
        if (!allDestinations && networks.Any(n => n.Contains(ip)))
            conflicts.Add(i18N.Translate("HandleIPs includes the SOCKS5 endpoint that WinDivert bypasses."));
        return new IPEndPoint(ip, socks.Port);
    }
}
