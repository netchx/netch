using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Utils;

namespace Netch.Servers;

public sealed class ShadowQUICUtil : SingboxUtilBase, IServerUtil
{
    public ushort Priority { get; } = 13;
    public string TypeName { get; } = nameof(EConfigType.ShadowQUIC);
    public string FullName { get; } = "ShadowQUIC";
    public string ShortName { get; } = "SQ";
    public string[] UriScheme { get; } = ["shadowquic"];
    public Type ServerType { get; } = typeof(ShadowQUICServer);

    public string GetShareLink(Server s)
    {
        if (s is not ShadowQUICServer server)
            return string.Empty;

        var extra = server.ProtoExtra;
        var query = new ShareUriBuilder(server);
        query.Add("sni", server.Sni);
        query.Add("alpn", server.Alpn);
        query.Add("quic-versions", extra.ShadowQuicVersions);
        if (extra.ShadowQuicUdpOverStream == true) query.Add("udp-over-stream", "1");
        if (extra.ShadowQuicZeroRtt == true) query.Add("zero-rtt", "1");
        query.AddNumber("keep-alive-interval", extra.ShadowQuicKeepAliveInterval, minimum: 1);
        query.Add("congestion-controller", extra.CongestionControl);
        query.Add("bbr-profile", extra.BbrProfile);
        query.AddNumber("up", extra.UpMbps, minimum: 1);
        query.AddNumber("down", extra.DownMbps, minimum: 1);
        query.AddNumber("cwnd", extra.ShadowQuicCwnd, minimum: 1);
        query.AddNumber("max-datagram-frame-size", extra.ShadowQuicMaxDatagramFrameSize, minimum: 1);
        query.AddNumber("max-open-streams", extra.ShadowQuicMaxOpenStreams, minimum: 1);
        query.AddNumber("recv-window-conn", extra.ShadowQuicRecvWindowConn, minimum: 1);
        query.AddNumber("recv-window", extra.ShadowQuicRecvWindow, minimum: 1);
        if (extra.ShadowQuicDisableMtuDiscovery == true) query.Add("disable-mtu-discovery", "1");
        return query.BuildWithCredentials();
    }

    public IEnumerable<Server> ParseUri(string text)
    {
        var url = Utils.Utils.TryUri(text);
        if (url == null || url.IdnHost.IsNullOrEmpty())
            return [];

        var (user, pass, hasSeparator) = SplitUserInfo(url.UserInfo);
        if (!hasSeparator || user.IsNullOrEmpty() || pass.IsNullOrEmpty())
            return [];

        var query = ParseTransportQuery(url.Query);
        var server = new ShadowQUICServer
        {
            Address = url.IdnHost,
            Port = url.Port < 0 ? 443 : url.Port,
            Username = user,
            Password = pass,
            Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped),
            Sni = ReadServerName(query),
            Alpn = GetQueryValue(query, "alpn")
        };

        var extra = server.ProtoExtra;
        extra.ShadowQuicVersions = QueryOption(query, "quic-versions", raw =>
            string.Join(",", raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(v => v.ToLowerInvariant()))) ?? string.Empty;
        extra.ShadowQuicUdpOverStream = QueryFlag(query, "udp-over-stream");
        extra.ShadowQuicZeroRtt = QueryFlag(query, "zero-rtt");
        extra.CongestionControl = QueryMode(query, "congestion-controller");
        extra.BbrProfile = QueryMode(query, "bbr-profile");
        if (!TryQueryBandwidth(query, "up", out var up) || !TryQueryBandwidth(query, "down", out var down) ||
            !TryQueryNumber(query, "keep-alive-interval", out var keepAlive) ||
            !TryQueryNumber(query, "cwnd", out var cwnd) ||
            !TryQueryNumber(query, "max-datagram-frame-size", out var maxDatagramFrameSize) ||
            !TryQueryNumber(query, "max-open-streams", out var maxOpenStreams) ||
            !TryQueryNumber(query, "recv-window-conn", out var recvWindowConn) ||
            !TryQueryNumber(query, "recv-window", out var recvWindow))
            return [];
        extra.UpMbps = up;
        extra.DownMbps = down;
        extra.ShadowQuicKeepAliveInterval = keepAlive;
        extra.ShadowQuicCwnd = cwnd;
        extra.ShadowQuicMaxDatagramFrameSize = maxDatagramFrameSize;
        extra.ShadowQuicMaxOpenStreams = maxOpenStreams;
        extra.ShadowQuicRecvWindowConn = recvWindowConn;
        extra.ShadowQuicRecvWindow = recvWindow;
        extra.ShadowQuicDisableMtuDiscovery = QueryFlag(query, "disable-mtu-discovery");

        return [server];
    }

    public bool CheckServer(Server s) => s is ShadowQUICServer && ServerValidator.Validate(s) == null;
}
