using System.Net;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using CoreKind = Netch.Servers.CoreSelector.CoreKind;

namespace Netch.Utils;

/// <summary>Check the selected core after applying node and subscription overrides.</summary>
internal static class TransportCompatibility
{
    internal static void Validate(Server server, CoreKind core, Subscription? subscription = null, XhttpOptions? xhttp = null)
    {
        xhttp ??= XhttpOptions.ForServer(server);
        if (UnsupportedField(server, core, xhttp, subscription) is not { } field) return;
        // The UI groups skipped nodes by category. Log the core and constraint, without link values.
        var reason = (core, field) switch
        {
            (CoreKind.Xray, "security") => "Xray requires encryption for a public VLESS or Trojan destination.",
            (CoreKind.Xray, "fp") => "Xray does not support this TLS or REALITY fingerprint.",
            (CoreKind.Xray, "cipher") => "Xray does not support this Shadowsocks cipher.",
            (CoreKind.Xray, "plugin") => "Xray cannot apply the requested Shadowsocks plugin.",
            (CoreKind.Xray, "headers") => "Xray cannot preserve repeated or dynamic proxy headers.",
            (CoreKind.Xray, "network") => "Xray no longer supports legacy H2 and QUIC transports.",
            (CoreKind.ExternalCli, "mtu") => "The Mieru CLI template needs an MTU placeholder.",
            (_, "mtu") => "This core cannot set a non-default Mieru UDP MTU.",
            _ => $"{core} cannot preserve the specified transport option."
        };
        throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, field, reason);
    }

    internal static XhttpOptions? EnsureSupported(Server server, CoreKind kind, XhttpOptions? xhttp = null)
    {
        xhttp ??= XhttpOptions.ForServer(server);
        if (UnsupportedField(server, kind, xhttp) != null)
            throw new MessageException(i18N.Translate("The selected core cannot preserve the node's transport settings."));
        return xhttp;
    }

    private static string? UnsupportedField(Server server, CoreKind kind, XhttpOptions? xhttp, Subscription? subscription = null)
    {
        var extra = server.ProtoExtra;
        if (server is MieruServer && MieruUtil.NeedsCustomMtu(extra) &&
            (kind != CoreKind.ExternalCli || !CustomCoreHelper.UsesMieruMtu(server, CustomCoreHelper.ResolveForServer(server, subscription))))
            return "mtu";

        if (xhttp is { } options)
        {
            if (kind == CoreKind.Singbox) return "network";
            if (kind == CoreKind.Mihomo && options.Mihomo == null || kind == CoreKind.Xray && !options.Xray)
                return "xhttp-opts.extra";
        }

        if (kind != CoreKind.Mihomo)
        {
            if (extra.GrpcUserAgent.IsNotEmpty()) return "grpc-opts.grpc-user-agent";
            if (extra.SsPluginHeaders.IsNotEmpty()) return "plugin-opts.headers";
            if (kind == CoreKind.Singbox && SubscriptionTransport.IsTcpHttp(server) ||
                kind == CoreKind.ExternalCli && SubscriptionTransport.HasTcpHttpOptions(extra)) return "http-opts";
        }
        if (extra.Uot == true && (kind == CoreKind.Xray || kind == CoreKind.Mihomo && server is SocksServer))
            return "udp-over-tcp";
        if (extra.RealitySupportX25519Mlkem768 == true &&
            (server.StreamSecurity != "reality" || kind is CoreKind.Singbox or CoreKind.Xray))
            return "support-x25519mlkem768";
        if (extra.TuicUdpOverStream == true && extra.TuicUdpRelayMode.IsNotEmpty())
            return "udp-over-stream";
        if (extra.TuicUdpOverStreamVersion is not (null or 1 or 2) ||
            extra.TuicUdpOverStreamVersion == 1 && kind == CoreKind.Singbox)
            return "udp-over-stream-version";
        if (server is WireGuardServer && kind is CoreKind.Singbox or CoreKind.Xray &&
            !string.IsNullOrWhiteSpace(extra.WgDns)) return "dns";

        return kind switch
        {
            CoreKind.Mihomo => CheckMihomo(server),
            CoreKind.Singbox => CheckSingbox(server),
            CoreKind.Xray => CheckXray(server),
            _ => null
        };
    }

    private static string? CheckMihomo(Server server)
    {
        if (server.Network == "grpc" && (server.HeaderType == Constants.GrpcMultiMode || server.RequestHost.IsNotEmpty()))
            return "grpc-opts";
        if (server is WireGuardServer && ServerValidator.HasDuplicateWireGuardAddressFamily(server.ProtoExtra.WgInterfaceAddress))
            return "address";
        if (server.Network == "kcp")
        {
            if (server.ConfigType != EConfigType.VMess) return "network";
            if (server.HeaderType?.ToLowerInvariant() is not (null or "" or "none" or "noop" or "srtp" or "utp" or
                "wechat" or "wechat-video" or "dtls" or "wireguard")) return "mkcp-opts.header";
        }
        return server is VLESSServer && server.ProtoExtra.PacketEncoding == "none" ? "packet-encoding" : null;
    }

    private static string? CheckSingbox(Server server)
    {
        var extra = server.ProtoExtra;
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
        return null;
    }

    private static string? CheckXray(Server server)
    {
        var extra = server.ProtoExtra;
        // Current Xray has retired both legacy transports. Do not translate
        // them into XHTTP, which also requires support on the remote server.
        if (server.Network?.Trim().ToLowerInvariant() is "h2" or "h3" or "http" or "quic") return "network";
        if (server.StreamSecurity == "tls" && !XrayStreamOptions.IsValidFingerprint(XrayStreamOptions.TlsFingerprint(server), reality: false))
            return "fp";
        if (server.StreamSecurity == "reality" && !XrayStreamOptions.IsValidFingerprint(ServerHelper.GetRealityFingerprint(server), reality: true))
            return "fp";
        if (server is ShadowsocksServer)
        {
            if (!Constants.SsSecuritiesInXray.Contains(ShadowsocksUtil.NormalizeCipherName(extra.SsMethod)))
                return "cipher";
            // A generic Xray WS/TCP stream does not implement the SIP003 plugin contract.
            if (extra.SsPlugin.IsNotEmpty() || extra.SsPluginOptions.IsNotEmpty()) return "plugin";
        }
        if (server is HttpServer && ProxyHeaders.Parse(extra.HttpHeaders).Values
            .Any(values => values.Count > 1 || values.Any(value => value.Contains("{{", StringComparison.Ordinal))))
            return "headers";
        if (server is MASQUEServer && ProxyHeaders.Parse(extra.MasqueHeaders).Values.Any(values => values.Count > 1))
            return "headers";
        if (RequiresXrayEncryption(server, server.Address)) return "security";
        if (extra.PacketEncoding.IsNotEmpty()) return "packet-encoding";
        if (extra.Kcp is { ReadBufferSize: not null } or { WriteBufferSize: not null }) return "mkcp-opts";
        if (extra.WsHeaders.IsNotEmpty() || extra.WsUpgradeFastOpen == true || extra.WsEarlyData > 0 ||
            extra.WsEarlyDataHeader.IsNotEmpty()) return "ws-opts";
        return null;
    }

    // Xray's validateOutboundTransportSecurity uses the literal destination.
    // Check the configured name on import, without resolving subscription data.
    internal static bool RequiresXrayEncryption(Server server, string address)
    {
        if (server is not (VLESSServer or TrojanServer) ||
            server.StreamSecurity is Constants.StreamSecurity or Constants.StreamSecurityReality ||
            server is VLESSServer && !string.IsNullOrWhiteSpace(server.ProtoExtra.VlessEncryption) &&
            server.ProtoExtra.VlessEncryption != Constants.None)
            return false;

        if (string.IsNullOrWhiteSpace(address)) return true;
        address = address.Trim();
        if (IPAddress.TryParse(address, out var ip))
        {
            // .NET also parses abbreviated, octal and hexadecimal IPv4 literals
            // and scoped IPv6 addresses. Xray treats those spellings as domains.
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ip.ToString() != address ||
                address.Contains('%')) return true;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal) return false;
            return ip.GetAddressBytes() is not ([10, _, _, _] or [172, >= 16 and <= 31, _, _] or
                [192, 168, _, _] or [169, 254, _, _]);
        }
        var host = (address.EndsWith('.') ? address[..^1] : address).ToLowerInvariant();
        if (host.Length is >= 1 and <= 63 && char.IsAsciiLetter(host[0]) && host[^1] != '-' &&
            host.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            return false;
        return !LocalDomainSuffixes.Any(suffix => host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal));
    }

    private static readonly string[] LocalDomainSuffixes =
        ["lan", "localdomain", "example", "invalid", "localhost", "test", "local", "home.arpa", "internal"];
}
