using System.Globalization;
using System.Text.RegularExpressions;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Utils;

namespace Netch.Servers;
//https://v2.hysteria.network/zh/docs/developers/URI-Scheme/
public class Hysteria2Util : SingboxUtilBase, IServerUtil
{
    private static readonly Regex HostPortsPattern = new(
        @"^(?<prefix>(?:hysteria2|hy2)://(?:[^/@?#]*@)?(?:\[[^\]]+\]|[^:/?#]+)):(?<ports>[0-9][0-9,\-:]*)(?<suffix>(?:[/?#].*)?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public ushort Priority { get; } = 3;

    public string TypeName { get; } = "Hysteria2";

    public string FullName { get; } = "Hysteria2";

    public string ShortName { get; } = "HY2";

    public string[] UriScheme { get; } = { "hysteria2", "hy2" };

    public Type ServerType { get; } = typeof(Hysteria2Server);

    internal static bool TryParseHopSeconds(string? value, out uint seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.AsSpan().Trim();
        if (trimmed[^1] is 's' or 'S') trimmed = trimmed[..^1].TrimEnd();
        return uint.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) && seconds > 0;
    }

    internal static (uint? Min, uint? Max) ReadHopIntervals(IEnumerable<string?> intervals, IEnumerable<string?> maxima)
    {
        static uint Read(string text, uint? previous, string field)
        {
            if (!TryParseHopSeconds(text, out var value) || previous.HasValue && previous != value)
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, field,
                    "Invalid or conflicting Hysteria2 hop intervals.");
            return value;
        }

        uint? min = null, max = null;
        foreach (var interval in intervals)
        {
            if (string.IsNullOrEmpty(interval)) continue;
            var range = interval.Split('-', 2);
            min = Read(range[0], min, "hop-interval");
            if (range.Length == 2) max = Read(range[1], max, "hop-interval-max");
        }
        foreach (var maximum in maxima)
            if (!string.IsNullOrEmpty(maximum))
                max = Read(maximum, max, "hop-interval-max");
        if (max < min)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "hop-interval-max",
                "Maximum hop interval cannot be smaller than minimum hop interval.");
        return (min, max);
    }

    internal static (uint Min, uint? Max) ResolveHopInterval(ProtocolExtraItem extra, int defaultInterval)
    {
        uint? max = null;
        if (!string.IsNullOrWhiteSpace(extra.HopIntervalMax))
        {
            if (!TryParseHopSeconds(extra.HopIntervalMax, out var explicitMax))
                throw new MessageException(i18N.Translate("Hop interval must be at least 5 seconds."));
            max = explicitMax;
        }

        if (string.IsNullOrWhiteSpace(extra.HopInterval))
            return (Math.Min((uint)Math.Max(defaultInterval, 5), max ?? uint.MaxValue), max);
        if (!TryParseHopSeconds(extra.HopInterval, out var min))
            throw new MessageException(i18N.Translate("Hop interval must be at least 5 seconds."));
        if (max < min)
            throw new MessageException(i18N.Translate("Maximum hop interval cannot be smaller than minimum hop interval."));
        return (min, max);
    }

    internal static int? TryParseMbps(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim();
        var multiplier = 1;
        var isKbps = false;
        if (text.EndsWith("Gbps", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1000;
            text = text[..^4].Trim();
        }
        else if (text.EndsWith("Mbps", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^4].Trim();
        }
        else if (text.EndsWith("Kbps", StringComparison.OrdinalIgnoreCase))
        {
            isKbps = true;
            text = text[..^4].Trim();
        }
        else if (text.EndsWith('M') || text.EndsWith('m'))
        {
            text = text[..^1].Trim();
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var speed) || speed < 0)
            return null;

        if (isKbps)
            return speed == 0 ? 0 : Math.Max(1, speed / 1000);

        return speed <= int.MaxValue / multiplier ? speed * multiplier : null;
    }

    internal static int? ReadMbps(string? value, string field) => string.IsNullOrWhiteSpace(value)
        ? null
        : TryParseMbps(value) ?? throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, field,
            "Expected a nonnegative bandwidth in Mbps or a supported unit.");

    //hysteria2://letmein@example.com:123,5000-6000/?insecure=1&obfs=salamander&obfs-password=gawrgura&pinSHA256=deadbeef&sni=real.example.com
    //hysteria2://[auth@]hostname[:port]/?[key=value]&[key=value]...
    public string GetShareLink(Server s)
    {
        if (s is not Hysteria2Server item)
        {
            return string.Empty;
        }

        var query = TlsQuery(item);
        var extra = item.ProtoExtra;
        if (extra.SalamanderPass.IsNotEmpty())
        {
            var gecko = extra.Obfs == "gecko";
            query.Add("obfs", gecko ? "gecko" : "salamander");
            query.Add("obfs-password", extra.SalamanderPass);
            if (gecko)
            {
                query.Add("obfs-min-packet-size", extra.GeckoMinPacketSize);
                query.Add("obfs-max-packet-size", extra.GeckoMaxPacketSize);
            }
        }
        query.Add("mport", extra.Ports?.Replace(':', '-'));
        query.Add("hop-interval", extra.HopInterval);
        query.Add("hop-interval-max", extra.HopIntervalMax);
        query.Add("bbr-profile", extra.BbrProfile);
        query.AddNumber("upmbps", extra.UpMbps, minimum: 0);
        query.AddNumber("downmbps", extra.DownMbps, minimum: 0);
        if (item.CertSha.IsNotEmpty())
        {
            var separator = item.CertSha.IndexOf('~');
            query.Add("pinSHA256", separator > 0 ? item.CertSha[..separator] : item.CertSha);
        }
        query.Add("ech", item.EchConfigList);
        return query.BuildWithToken(item.Password);
    }

    public IEnumerable<Server> ParseUri(string text)
    {
        var server = new Hysteria2Server();
        var hostPorts = ExtractHostPorts(text, out var normalizedUri);

        var url = Utils.Utils.TryUri(normalizedUri);
        if (url == null || url.IdnHost.IsNullOrEmpty())
        {
            return [];
        }

        server.Address = url.IdnHost;
        server.Port = url.Port < 0 ? 443 : url.Port;
        server.Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped);
        server.Password = Utils.Utils.UrlDecode(url.UserInfo);

        var query = ParseTransportQuery(url.Query);
        if (GetFirstQueryValue(query, "realm", "realm-id", "realm_id", "realmId", "realm-url", "realm_url", "realmUrl",
                "realm-name", "realm_name", "realmName", "realm-token", "realm_token", "realmToken",
                "realm-opts", "realm_opts", "realmOpts").Length > 0)
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "realm",
                "Hysteria2 Realm credentials cannot be used as a direct server password.");
        ResolveTlsQueryOnly(query, server);
        if (query["hostname"] is { Length: > 0 } hostname)
        {
            if (server.Sni.IsNotEmpty() && !string.Equals(server.Sni, hostname, StringComparison.OrdinalIgnoreCase))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "sni", "Conflicting SNI and hostname values.");
            server.Sni = hostname;
        }
        server.StreamSecurity = Constants.StreamSecurity;

        var mport = QueryOption(query, "mport", raw => raw.Trim().Replace(':', '-'));
        if (hostPorts.IsNotEmpty() && mport.IsNotEmpty() && hostPorts.Replace(':', '-') != mport)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "mport", "Conflicting port hopping ranges.");
        server.ProtoExtra.Ports = mport.IsNotEmpty() ? mport : hostPorts;
        var (min, max) = ReadHopIntervals(query.GetValues("hop-interval") ?? [], query.GetValues("hop-interval-max") ?? []);
        server.ProtoExtra.HopInterval = min?.ToString(CultureInfo.InvariantCulture);
        server.ProtoExtra.HopIntervalMax = max?.ToString(CultureInfo.InvariantCulture);

        server.ProtoExtra.BbrProfile = QueryMode(query, "bbr-profile");
        server.ProtoExtra.UpMbps = QueryOption(query, "up", raw => ReadMbps(raw, "up"));
        server.ProtoExtra.DownMbps = QueryOption(query, "down", raw => ReadMbps(raw, "down"));

        var password = QueryAlias(query, "obfs-password", "obfs_password", "obfsPassword");
        var obfs = GetQueryValue(query, "obfs");
        // Older share links supplied the Salamander password without an obfs type.
        if (obfs.IsNullOrEmpty() && password.IsNotEmpty())
            obfs = "salamander";
        if (!TryQueryNumber(query, "obfs-min-packet-size", out var minSize) ||
            !TryQueryNumber(query, "obfs-max-packet-size", out var maxSize))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "obfs", "Expected an integer packet size.");
        ReadObfuscation(server.ProtoExtra, obfs, password,
            minSize?.ToString(CultureInfo.InvariantCulture), maxSize?.ToString(CultureInfo.InvariantCulture));

        return [server];
    }

    internal static void ReadObfuscation(ProtocolExtraItem extra, string? type, string? password,
        string? minPacketSize, string? maxPacketSize)
    {
        extra.Obfs = string.IsNullOrWhiteSpace(type) ? Constants.None : type.Trim().ToLowerInvariant();
        if (extra.Obfs == "plain")
            extra.Obfs = Constants.None;
        if (extra.Obfs is not (Constants.None or "salamander" or "gecko"))
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "obfs", "Unsupported Hysteria2 obfuscation.");
        if (extra.Obfs != Constants.None && string.IsNullOrWhiteSpace(password))
            throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, "obfs-password", "Hysteria2 obfuscation requires a password.");
        extra.SalamanderPass = password;
        extra.GeckoMinPacketSize = minPacketSize;
        extra.GeckoMaxPacketSize = maxPacketSize;
    }

    public bool CheckServer(Server s) => s is Hysteria2Server && ServerValidator.Validate(s) == null;

    private static string ExtractHostPorts(string text, out string normalizedUri)
    {
        normalizedUri = text;
        var match = HostPortsPattern.Match(text);
        if (!match.Success)
            return string.Empty;

        var ports = match.Groups["ports"].Value;
        if (!ports.Contains(',') && !ports.Contains('-') && !ports.Contains(':'))
            return string.Empty;

        var firstToken = ports.Split([',', '-', ':'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (!ushort.TryParse(firstToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out var firstPort) || firstPort == 0)
            return string.Empty;

        normalizedUri = $"{match.Groups["prefix"].Value}:{firstPort}{match.Groups["suffix"].Value}";
        return ports;
    }
}
