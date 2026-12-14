using System.Globalization;
using System.Text.RegularExpressions;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;
//https://v2.hysteria.network/zh/docs/developers/URI-Scheme/
public class Hysteria2Util : ServerUtilBase, IServerUtil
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

        var trimmed = value.Trim().TrimEnd('s', 'S').Trim();
        return uint.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds) && seconds > 0;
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

        var remark = string.Empty;
        if (item.Remarks.IsNotEmpty())
        {
            remark = "#" + Utils.Utils.UrlEncode(item.Remarks);
        }
        var dicQuery = new Dictionary<string, string>();
        ToUriQueryLite(item, ref dicQuery);
        var protocolExtraItem = item.ProtoExtra;

        if (!protocolExtraItem.SalamanderPass.IsNullOrEmpty())
        {
            var obfsType = protocolExtraItem.Obfs == "gecko" ? "gecko" : "salamander";
            dicQuery.Add("obfs", obfsType);
            dicQuery.Add("obfs-password", Utils.Utils.UrlEncode(protocolExtraItem.SalamanderPass));
            if (obfsType == "gecko")
            {
                if (!protocolExtraItem.GeckoMinPacketSize.IsNullOrEmpty())
                    dicQuery.Add("obfs-min-packet-size", Utils.Utils.UrlEncode(protocolExtraItem.GeckoMinPacketSize));
                if (!protocolExtraItem.GeckoMaxPacketSize.IsNullOrEmpty())
                    dicQuery.Add("obfs-max-packet-size", Utils.Utils.UrlEncode(protocolExtraItem.GeckoMaxPacketSize));
            }
        }
        if (!protocolExtraItem.Ports.IsNullOrEmpty())
        {
            dicQuery.Add("mport", Utils.Utils.UrlEncode(protocolExtraItem.Ports.Replace(':', '-')));
        }
        if (!protocolExtraItem.HopInterval.IsNullOrEmpty())
        {
            dicQuery.Add("hop-interval", Utils.Utils.UrlEncode(protocolExtraItem.HopInterval));
        }
        if (!protocolExtraItem.HopIntervalMax.IsNullOrEmpty())
        {
            dicQuery.Add("hop-interval-max", Utils.Utils.UrlEncode(protocolExtraItem.HopIntervalMax));
        }
        if (!protocolExtraItem.BbrProfile.IsNullOrEmpty())
        {
            dicQuery.Add("bbr-profile", Utils.Utils.UrlEncode(protocolExtraItem.BbrProfile));
        }
        if (protocolExtraItem.UpMbps is >= 0)
        {
            dicQuery.Add("upmbps", protocolExtraItem.UpMbps.Value.ToString(CultureInfo.InvariantCulture));
        }
        if (protocolExtraItem.DownMbps is >= 0)
        {
            dicQuery.Add("downmbps", protocolExtraItem.DownMbps.Value.ToString(CultureInfo.InvariantCulture));
        }
        if (!item.CertSha.IsNullOrEmpty())
        {
            var sha = item.CertSha;
            var idx = sha.IndexOf('~');
            if (idx > 0)
            {
                sha = sha[..idx];
            }
            dicQuery.Add("pinSHA256", Utils.Utils.UrlEncode(sha));
        }
        if (item.EchConfigList.IsNotEmpty())
            dicQuery.Add("ech", Utils.Utils.UrlEncode(item.EchConfigList));

        return ToUri(EConfigType.Hysteria2, item.Address, item.Port, item.Password ?? string.Empty, dicQuery, remark);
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

        var query = Utils.Utils.ParseQueryString(url.Query);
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

        var mport = GetQueryDecoded(query, "mport");
        server.ProtoExtra.Ports = mport.IsNotEmpty() ? mport : hostPorts;
        var rawHopInterval = GetFirstQueryValue(query, "hop-interval", "hop_interval", "hopInterval");
        var dashIdx = rawHopInterval.IndexOf('-');
        if (dashIdx > 0)
        {
            server.ProtoExtra.HopInterval = rawHopInterval[..dashIdx].Trim();
            server.ProtoExtra.HopIntervalMax = rawHopInterval[(dashIdx + 1)..].Trim();
        }
        else
        {
            server.ProtoExtra.HopInterval = rawHopInterval;
        }

        var hopIntervalMax = GetFirstQueryValue(query, "hop-interval-max", "hop_interval_max", "hopIntervalMax");
        if (hopIntervalMax.IsNotEmpty())
            server.ProtoExtra.HopIntervalMax = hopIntervalMax.Trim();

        var bbrProfile = GetFirstQueryValue(query, "bbr-profile", "bbr_profile", "bbrProfile");
        if (bbrProfile.IsNotEmpty())
            server.ProtoExtra.BbrProfile = bbrProfile.Trim().ToLowerInvariant();
        server.ProtoExtra.UpMbps = ReadMbps(GetFirstQueryValue(query, "upmbps", "up", "up_mbps"), "up");
        server.ProtoExtra.DownMbps = ReadMbps(GetFirstQueryValue(query, "downmbps", "down", "down_mbps"), "down");

        var password = QueryAlias(query, "obfs-password", "obfs_password", "obfsPassword");
        var obfs = GetQueryDecoded(query, "obfs");
        // Older share links supplied the Salamander password without an obfs type.
        if (obfs.IsNullOrEmpty() && password.IsNotEmpty())
            obfs = "salamander";
        ReadObfuscation(server.ProtoExtra, obfs, password,
            QueryAlias(query, "obfs-min-packet-size", "obfs_min_packet_size", "minPacketSize"),
            QueryAlias(query, "obfs-max-packet-size", "obfs_max_packet_size", "maxPacketSize"));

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
