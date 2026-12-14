using System.Globalization;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;

namespace Netch.Utils;

internal static class SubscriptionTransport
{
    private const string StandardHeader = "Sec-WebSocket-Protocol";

    internal static string? PacketEncoding(string? value, bool? packetAddr, bool? xudp)
    {
        var encoding = value?.Trim().ToLowerInvariant() switch
        {
            null or "" => packetAddr == true ? "packet" : xudp switch { true => "xudp", false => "none", _ => null },
            "packet" or "packetaddr" => "packet",
            "none" => "none",
            "xudp" => "xudp",
            _ => throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "packet-encoding", "Unknown UDP packet encoding.")
        };
        if (packetAddr.HasValue && packetAddr.Value != (encoding == "packet") ||
            xudp.HasValue && xudp.Value != (encoding == "xudp"))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "packet-encoding", "Conflicting UDP packet encoding flags.");
        return encoding;
    }

    internal static void ReadVmessOptions(Server server, string? packetEncoding, string? ed, string? eh)
    {
        server.Network = server.Network switch
        {
            "mkcp" => "kcp",
            "websocket" => "ws",
            _ => server.Network
        };
        server.ProtoExtra.PacketEncoding = PacketEncoding(packetEncoding, null, null);
        if (server.Network is "ws" or "httpupgrade")
            ReadUriEarlyData(server, ed, eh);
    }

    internal static void ReadUriEarlyData(Server server, string? ed, string? eh)
    {
        var extra = server.ProtoExtra;
        if (!string.IsNullOrEmpty(ed))
        {
            var size = ParseSize(ed);
            if (server.Network == "httpupgrade")
                extra.WsUpgradeFastOpen = size > 0;
            else if (size > 0)
            {
                extra.WsEarlyData = size;
                extra.WsEarlyDataHeader = StandardHeader;
            }
        }
        if (!string.IsNullOrEmpty(eh))
            extra.WsEarlyDataHeader = eh;
    }

    internal static void ReadClashEarlyData(Server server, int? size, string? header)
    {
        // Keep the existing shareable /path?ed=N form when it represents the full setting.
        if (server.Network == "ws" && size is > 0 && !server.Path.Contains('?') &&
            string.Equals(header, StandardHeader, StringComparison.OrdinalIgnoreCase))
        {
            server.Path += "?ed=" + size.Value.ToString(CultureInfo.InvariantCulture);
            return;
        }
        server.ProtoExtra.WsEarlyData = size;
        // With no header, Mihomo appends early data to the request path.
        server.ProtoExtra.WsEarlyDataHeader = header;
    }

    private static int ParseSize(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            ? size
            : throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "ed", "Expected a non-negative early data size.");

    internal static (string Path, int Size, string? Header) WebSocketOptions(Server server)
    {
        var path = string.IsNullOrEmpty(server.Path) ? "/" : server.Path;
        var size = server.ProtoExtra.WsEarlyData;
        var header = server.ProtoExtra.WsEarlyDataHeader;
        var start = path.IndexOf('?');
        if (start >= 0)
        {
            var parts = path[(start + 1)..].Split('&');
            foreach (var part in parts.Where(p => p.StartsWith("ed=", StringComparison.Ordinal)))
            {
                var inline = ParseSize(part[3..]);
                if (size.HasValue && size.Value != inline)
                    throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "ed", "Conflicting early data sizes.");
                size = inline;
                header ??= StandardHeader;
            }
            var retained = parts.Where(p => !p.StartsWith("ed=", StringComparison.Ordinal)).ToArray();
            if (retained.Length != parts.Length)
                path = path[..start] + (retained.Length == 0 ? "" : "?" + string.Join("&", retained));
        }
        if (size < 0 || !string.IsNullOrEmpty(header) && !ProxyHeaders.IsValidName(header))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "ws-opts", "Invalid WebSocket early data size or header.");
        return (path, size ?? 0, header);
    }

    internal static Dictionary<string, string> WebSocketHeaders(Server server, string? host) =>
        ProxyHeaders.ParseWebSocket(server.ProtoExtra.WsHeaders, host, "ws-opts.headers");

    internal static bool RequiresNetchLink(Server server)
    {
        var extra = server.ProtoExtra;
        return extra.GrpcUserAgent.IsNotEmpty() || extra.SsPluginHeaders.IsNotEmpty() || extra.TcpHttpHeaders.IsNotEmpty() ||
            extra.TcpHttpExtraPaths.IsNotEmpty() || extra.PreferMihomoXhttp ||
            extra.Kcp != null || extra.TuicUdpOverStreamVersion == 1 || extra.WsHeaders.IsNotEmpty() || extra.WsUpgradeFastOpen == true ||
            extra.WsEarlyData > 0 && (extra.WsEarlyDataHeader.IsNullOrEmpty() || server.Network != "ws") ||
            server.ConfigType is not (EConfigType.VLESS or EConfigType.Trojan) &&
            (extra.PacketEncoding.IsNotEmpty() || extra.WsEarlyData > 0 || extra.WsEarlyDataHeader.IsNotEmpty() ||
             extra.Udp == false || extra.TcpFastOpen == true || extra.MultiPathTcp == true);
    }

    internal static void ValidateFields(Server server)
    {
        var extra = server.ProtoExtra;
        if (extra.GrpcUserAgent is { Length: > 0 } agent && (server is not (VMessServer or TrojanServer) ||
            server.GetNetwork() != "grpc" || string.IsNullOrWhiteSpace(agent) || agent.Any(char.IsControl)))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "grpc-opts.grpc-user-agent",
                "A gRPC user agent must be one nonblank line and requires gRPC.");
        var v2rayPlugin = server is ShadowsocksServer && extra.SsPlugin == "v2ray-plugin";
        if (v2rayPlugin && (server.RequestHost?.Any(char.IsControl) == true || server.Path?.Any(char.IsControl) == true ||
            extra.SsPluginOptions?.Any(char.IsControl) == true))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "plugin-opts", "Control character in v2ray-plugin options.");
        var modeName = v2rayPlugin ? PluginMode(extra.SsPluginOptions) : null;
        if (v2rayPlugin && modeName == null)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "plugin-opts.mode", "Invalid or duplicate plugin mode.");
        if (extra.SsPluginHeaders.IsNotEmpty())
        {
            if (modeName != "websocket")
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "plugin-opts.headers",
                    "WebSocket plugin headers require v2ray-plugin in WebSocket mode.");
            ProxyHeaders.ParseWebSocket(extra.SsPluginHeaders, null, "plugin-opts.headers", allowHost: true);
        }
        var tcpHttp = IsTcpHttp(server);
        if (tcpHttp ? ReadTcpHttp(server) == null : HasTcpHttpOptions(extra))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "http-opts", "Invalid TCP HTTP camouflage settings.");
        // Persist an empty list for literal commas, so settings reload cannot split the path.
        if (tcpHttp && server.Path?.Contains(',') == true)
            extra.TcpHttpExtraPaths ??= string.Empty;
        // GetNetwork() falls back to TCP for an unrecognized transport; check the input first.
        if (server is VMessServer or TrojanServer &&
            server.Network?.Trim().ToLowerInvariant() is not (null or "" or "raw" or "tcp" or "kcp" or "ws" or
                "httpupgrade" or "xhttp" or "splithttp" or "http" or "h2" or "quic" or "grpc"))
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "network", "Unknown V2Ray transport.");
        // VMess QR codes also use "none" as a placeholder for an unspecified transport mode.
        if (server is VMessServer or TrojanServer && server.GetNetwork() is "xhttp" or "grpc" &&
            server.HeaderType is { Length: > 0 })
        {
            var mode = server.HeaderType.Trim().ToLowerInvariant();
            if (mode is not ("" or Constants.None) && (server.GetNetwork() == "xhttp" ? !Constants.XhttpMode.Contains(mode)
                : mode is not (Constants.GrpcGunMode or Constants.GrpcMultiMode)))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "mode", "Invalid XHTTP or gRPC transport mode.");
            server.HeaderType = mode;
        }
        if (extra.PacketEncoding is not (null or "" or "packet" or "xudp" or "none") ||
            extra.PacketEncoding.IsNotEmpty() && server is not VMessServer)
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "packet-encoding", "Invalid UDP packet encoding for this protocol.");
        if (server.Network is "ws" or "httpupgrade")
        {
            WebSocketOptions(server);
            if (extra.WsHeaders.IsNotEmpty())
                WebSocketHeaders(server, server.RequestHost);
        }
        if (extra.WsUpgradeFastOpen == true && server.Network != "httpupgrade")
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "v2ray-http-upgrade-fast-open", "Fast open requires HTTPUpgrade.");
        if (extra.Kcp is { } kcp && (kcp.Mtu is < 0 or > ushort.MaxValue || kcp.Tti is < 0 or > NodeKcpOptions.MaxTti ||
            kcp.UplinkCapacity < 0 || kcp.DownlinkCapacity < 0 || kcp.ReadBufferSize < 0 || kcp.WriteBufferSize < 0))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "mkcp-opts", "Invalid mKCP timing, packet size or capacity.");
    }

    internal static bool IsTcpHttp(Server server) => server is VMessServer &&
        server.GetNetwork() == "tcp" && server.HeaderType == Constants.TcpHeaderHttp;

    internal sealed record TcpHttpRequest(string Method, List<string> Paths, Dictionary<string, List<string>> Headers);

    internal static TcpHttpRequest? ReadTcpHttp(Server server)
    {
        var extra = server.ProtoExtra;
        if (string.IsNullOrWhiteSpace(server.Address)) return null;
        if (extra.TcpHttpMethod is { Length: > 0 } method && !ProxyHeaders.IsValidName(method))
            return null;

        // Keep each configured path as one value, even if it contains commas.
        var paths = new List<string> { server.Path.IsNullOrEmpty() ? "/" : server.Path };
        paths.AddRange((extra.TcpHttpExtraPaths ?? "").GetLines());
        if (paths.Any(path => path.Any(char.IsControl)))
            return null;
        // Check the original host list before trimming spaces around separators.
        var rawHosts = server.RequestHost.IsNullOrEmpty() ? ProxyUri.Host(server.Address) : server.RequestHost;
        if (rawHosts.Any(char.IsControl))
            return null;
        var hosts = rawHosts.Split(',', StringSplitOptions.TrimEntries).ToList();
        if (hosts.Any(host => host.Length == 0 || host.Any(char.IsWhiteSpace)))
            return null;
        var headers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { ["Host"] = hosts };
        foreach (var line in (extra.TcpHttpHeaders ?? "").GetLines())
        {
            if (!ProxyHeaders.TryReadTransportLine(line, allowHost: false, out var name, out var value))
                return null;
            ProxyHeaders.Add(headers, name, value);
        }
        return new TcpHttpRequest(extra.TcpHttpMethod.IsNullOrEmpty() ? "GET" : extra.TcpHttpMethod, paths, headers);
    }

    internal static bool HasTcpHttpOptions(ProtocolExtraItem extra) =>
        extra.TcpHttpMethod.IsNotEmpty() || extra.TcpHttpExtraPaths.IsNotEmpty() || extra.TcpHttpHeaders.IsNotEmpty();

    internal static string? PluginMode(string? options)
    {
        string? mode = null;
        foreach (var option in (options ?? "").Split(';', StringSplitOptions.TrimEntries))
        {
            if (!option.StartsWith("mode=", StringComparison.Ordinal)) continue;
            if (mode != null) return null;
            mode = option[5..];
        }
        return mode switch { null => "websocket", "websocket" or "quic" => mode, _ => null };
    }
}
