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
        if (query.TryGetValue("insecure", out var insecure)) query["allow_insecure"] = insecure;
        if (s.ProtoExtra.CongestionControl.IsNotEmpty()) query["congestion_control"] = Utils.Utils.UrlEncode(s.ProtoExtra.CongestionControl);
        if (s.ProtoExtra.TuicUdpRelayMode.IsNotEmpty()) query["udp_relay_mode"] = Utils.Utils.UrlEncode(s.ProtoExtra.TuicUdpRelayMode);
        if (s.ProtoExtra.TuicReduceRtt == true) query["reduce_rtt"] = "1";
        if (s.ProtoExtra.TuicDisableSni == true) query["disable_sni"] = "1";
        if (s.ProtoExtra.TuicHeartbeatMs is { } heartbeat) query["heartbeat"] = heartbeat.ToString(CultureInfo.InvariantCulture) + "ms";
        if (s.ProtoExtra.TuicUdpOverStream == true) query["udp_over_stream"] = "true";
        return ToShareUri(EConfigType.TUIC, s, $"{Utils.Utils.UrlEncode(s.Username)}:{Utils.Utils.UrlEncode(s.Password)}", query);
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
