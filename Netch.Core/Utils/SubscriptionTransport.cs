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
        if (size < 0 || !string.IsNullOrEmpty(header) && !IsHeaderName(header))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "ws-opts", "Invalid WebSocket early data size or header.");
        return (path, size ?? 0, header);
    }

    internal static bool IsHeaderName(string text) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));

    internal static Dictionary<string, string> WebSocketHeaders(Server server, string? host)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(host))
            headers["Host"] = host;
        // A cookie can contain semicolons, so split header lines only on newlines.
        foreach (var line in (server.ProtoExtra.WsHeaders ?? "").GetLines())
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !IsHeaderName(line[..colon]) || line[..colon].Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim()))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "ws-opts.headers", "Invalid or duplicate WebSocket header.");
        }
        return headers;
    }

    internal static bool RequiresNetchLink(Server server)
    {
        var extra = server.ProtoExtra;
        return extra.Kcp != null || extra.TuicUdpOverStreamVersion == 1 || extra.WsHeaders.IsNotEmpty() || extra.WsUpgradeFastOpen == true ||
            extra.WsEarlyData > 0 && (extra.WsEarlyDataHeader.IsNullOrEmpty() || server.Network != "ws") ||
            server.ConfigType is not (EConfigType.VLESS or EConfigType.Trojan) &&
            (extra.PacketEncoding.IsNotEmpty() || extra.WsEarlyData > 0 || extra.WsEarlyDataHeader.IsNotEmpty() ||
             extra.Udp == false || extra.TcpFastOpen == true || extra.MultiPathTcp == true);
    }

    internal static void ValidateFields(Server server)
    {
        var extra = server.ProtoExtra;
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

    internal static void ValidateCore(Server server, CoreSelector.CoreKind core)
    {
        if (UnsupportedField(server, core) is { } field)
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, field, "Selected core cannot preserve the specified transport option.");
    }

    internal static void EnsureCoreSupport(Server server, CoreSelector.CoreKind kind)
    {
        if (UnsupportedField(server, kind) != null)
            throw new MessageException(i18N.Translate("The selected core cannot preserve the node's transport settings."));
    }

    private static string? UnsupportedField(Server server, CoreSelector.CoreKind kind)
    {
        var extra = server.ProtoExtra;
        if (extra.Uot == true && (kind == CoreSelector.CoreKind.Xray ||
            kind == CoreSelector.CoreKind.Mihomo && server is SocksServer))
            return "udp-over-tcp";
        if (extra.RealitySupportX25519Mlkem768 == true &&
            (server.StreamSecurity != "reality" || kind is CoreSelector.CoreKind.Singbox or CoreSelector.CoreKind.Xray))
            return "support-x25519mlkem768";
        if (extra.TuicUdpOverStream == true && extra.TuicUdpRelayMode.IsNotEmpty())
            return "udp-over-stream";
        if (extra.TuicUdpOverStreamVersion is not (null or 1 or 2) ||
            extra.TuicUdpOverStreamVersion == 1 && kind == CoreSelector.CoreKind.Singbox)
            return "udp-over-stream-version";
        if (server is WireGuardServer)
        {
            if (kind is CoreSelector.CoreKind.Singbox or CoreSelector.CoreKind.Xray && !string.IsNullOrWhiteSpace(extra.WgDns))
                return "dns";
            if (kind == CoreSelector.CoreKind.Mihomo && (Utils.String2List(extra.WgInterfaceAddress) ?? [])
                .GroupBy(address => address.Contains(':')).Any(family => family.Count() > 1))
                return "address";
        }
        if (kind == CoreSelector.CoreKind.Mihomo && server.Network == "kcp")
        {
            if (server.ConfigType != EConfigType.VMess) return "network";
            if (server.HeaderType?.ToLowerInvariant() is not (null or "" or "none" or "noop" or "srtp" or "utp" or
                "wechat" or "wechat-video" or "dtls" or "wireguard")) return "mkcp-opts.header";
        }
        if (kind == CoreSelector.CoreKind.Mihomo && server is VLESSServer && extra.PacketEncoding == "none")
            return "packet-encoding";
        if (kind == CoreSelector.CoreKind.Singbox)
        {
            if (extra.Kcp != null || server.Network == "kcp") return "mkcp-opts";
            if (server is VMessServer or TrojanServer && server.Network == "quic")
            {
                if (server.StreamSecurity != "tls") return "tls";
                if (server.RequestHost is not (null or "" or "none") || server.HeaderType is not (null or "" or "none") ||
                    server.Path.IsNotEmpty()) return "quic-opts";
            }
            if (extra.WsUpgradeFastOpen == true || server.Network == "httpupgrade" &&
                (extra.WsEarlyData > 0 || extra.WsEarlyDataHeader.IsNotEmpty()))
                return "v2ray-http-upgrade-fast-open";
            if (server is VLESSServer && extra.PacketEncoding == "none")
            {
                if (extra.VlessEncryption is not (null or "" or "none")) return "encryption";
                if (server.Network is "xhttp" or "splithttp") return "packet-encoding";
                if (server.Network == "grpc" && (server.RequestHost.IsNotEmpty() || server.HeaderType == Constants.GrpcMultiMode))
                    return "grpc-opts";
                if (server.Network is "tcp" or "raw" && server.HeaderType is not (null or "" or "none")) return "headerType";
                if (server.StreamSecurity == "reality" && (server.SpiderX is not (null or "" or "/") || server.Mldsa65Verify.IsNotEmpty()))
                    return "reality-opts";
            }
        }
        if (kind == CoreSelector.CoreKind.Xray)
        {
            if (extra.PacketEncoding.IsNotEmpty()) return "packet-encoding";
            if (extra.Kcp is { ReadBufferSize: not null } or { WriteBufferSize: not null }) return "mkcp-opts";
            if (extra.WsHeaders.IsNotEmpty() || extra.WsUpgradeFastOpen == true || extra.WsEarlyData > 0 ||
                extra.WsEarlyDataHeader.IsNotEmpty()) return "ws-opts";
        }
        return null;
    }
}
