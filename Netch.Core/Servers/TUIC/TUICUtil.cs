using System.Globalization;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Utils;

namespace Netch.Servers;

public sealed class TUICUtil : SingboxUtilBase, IServerUtil
{
    public ushort Priority { get; } = 5;
    public string TypeName { get; } = nameof(EConfigType.TUIC);
    public string FullName { get; } = "TUIC";
    public string ShortName { get; } = "TUIC";
    public string[] UriScheme { get; } = ["tuic"];
    public Type ServerType { get; } = typeof(TUICServer);

    public string GetShareLink(Server s)
    {
        var query = TlsQuery(s);
        var extra = s.ProtoExtra;
        query.Add("congestion_control", extra.CongestionControl);
        query.Add("udp_relay_mode", extra.TuicUdpRelayMode);
        if (extra.TuicReduceRtt == true) query.Add("reduce_rtt", "1");
        if (extra.TuicDisableSni == true) query.Add("disable_sni", "1");
        if (extra.TuicHeartbeatMs is { } heartbeat) query.Add("heartbeat", heartbeat.ToString(CultureInfo.InvariantCulture) + "ms");
        if (extra.TuicUdpOverStream == true) query.Add("udp_over_stream", "true");
        return query.BuildWithCredentials();
    }

    public IEnumerable<Server> ParseUri(string text)
    {
        var url = Utils.Utils.TryUri(text);
        if (url == null || url.IdnHost.IsNullOrEmpty() || !ServerValidator.IsValidPort(url.Port)) return [];

        var server = new TUICServer()
        {
            Address = url.IdnHost,
            Port = url.Port,
            Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped)
        };
        var (user, pass, hasSeparator) = SplitUserInfo(url.UserInfo);
        if (!hasSeparator)
        {
            var split = user.Split(':', 2);
            if (split.Length != 2) return [];
            user = split[0];
            pass = split[1];
        }
        if (user.IsNullOrEmpty()) return [];
        server.Username = user;
        server.Password = pass;
        var query = Utils.Utils.ParseQueryString(url.Query);
        ResolveTlsQuery(query, server);
        var extra = server.ProtoExtra;
        extra.CongestionControl = QueryAlias(query, "congestion_control", "congestion-control", "congestionControl", "congestion-controller").ToLowerInvariant();
        var mode = QueryAlias(query, "udp_relay_mode", "udp-relay-mode", "udpRelayMode").ToLowerInvariant();
        if (mode is not ("" or "native" or "quic"))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "udp_relay_mode", "Expected native or quic.");
        if (mode.Length > 0)
            extra.TuicUdpRelayMode = mode;
        bool? Flag(params string[] keys)
        {
            bool? result = null;
            foreach (var key in keys)
            {
                if (query[key] is not { Length: > 0 } raw)
                    continue;
                if (ParseBoolFlag(raw) is not { } value || result.HasValue && result.Value != value)
                    throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, keys[0], "Invalid or conflicting boolean flags.");
                result = value;
            }
            return result;
        }
        extra.TuicReduceRtt = Flag("reduce_rtt", "reduce-rtt", "reduceRtt", "zero_rtt_handshake", "zero-rtt-handshake", "zeroRttHandshake");
        extra.TuicDisableSni = Flag("disable_sni", "disable-sni", "disableSni");
        extra.TuicUdpOverStream = Flag("udp_over_stream", "udp-over-stream", "udpOverStream");
        if (extra.TuicUdpOverStream == true)
        {
            var version = QueryAlias(query, "udp_over_stream_version", "udp-over-stream-version", "udpOverStreamVersion");
            // URI links follow sing-box, which uses the current UDP-over-stream protocol.
            extra.TuicUdpOverStreamVersion = version switch
            {
                "" or "2" => 2,
                "1" => 1,
                _ => throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "udp_over_stream_version", "Unsupported TUIC UDP over stream version.")
            };
        }
        extra.TuicHeartbeatMs = ParseHeartbeat(QueryAlias(query, "heartbeat", "heartbeat_interval", "heartbeat-interval", "heartbeatInterval"));
        return [server];
    }

    internal static int? ParseHeartbeat(string? value) => ParseDuration(value, "heartbeat", milliseconds: true);

    public bool CheckServer(Server s) => s.Address.IsNotEmpty()
        && ServerValidator.IsValidPort(s.Port)
        && Guid.TryParse(s.Username, out var id)
        && id != Guid.Empty
        && s.Password.IsNotEmpty();
}
