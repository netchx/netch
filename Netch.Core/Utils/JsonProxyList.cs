using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using Netch.Services;

namespace Netch.Utils;

/// <summary>Extract proxy nodes only. Local listeners, rules, DNS and group selection stay under Netch's control.</summary>
internal static class JsonProxyList
{
    internal static List<Server>? TryParse(JsonElement root, NodeImportIssues issues)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("proxies", out _) || root.TryGetProperty("proxy-providers", out _))
                return null;
        }
        else if (root.ValueKind != JsonValueKind.Array)
            return null;

        var nodes = new List<Server>();
        var index = 0;
        void ReadNode(JsonElement item, string source, bool standalone = false)
        {
            index++;
            var protocol = "unknown";
            try
            {
                var fields = new Fields(item, "outbound");
                var xray = fields.Has("protocol");
                if (standalone && !xray && !fields.Has("type") && fields.Has("method") && fields.Has("server_port"))
                {
                    source = "SIP008 server";
                    protocol = nameof(EConfigType.Shadowsocks);
                    var ss = Sip008Parser.ReadServer(item);
                    issues.ValidateFields(ss, source, index);
                    nodes.Add(ss);
                    return;
                }
                var kind = fields.Required(xray ? "protocol" : "type").ToLowerInvariant();
                if (kind is "direct" or "block" or "dns" or "selector" or "urltest" or "freedom" or "blackhole" or "loopback")
                    return;

                Server server = kind switch
                {
                    "vless" => new VLESSServer(),
                    "vmess" => new VMessServer(),
                    "trojan" => new TrojanServer(),
                    "shadowsocks" => new ShadowsocksServer(),
                    "http" => new HttpServer(),
                    "socks" => new SocksServer(),
                    "wireguard" => new WireGuardServer(),
                    "hysteria" when xray => new Hysteria2Server(),
                    "hysteria2" when !xray => new Hysteria2Server(),
                    "tuic" when !xray => new TUICServer(),
                    "anytls" when !xray => new AnyTLSServer(),
                    "ssh" when !xray => new SSHServer(),
                    "naive" when !xray => new NaiveServer(),
                    "masque-client" when !xray => new MASQUEServer(),
                    _ => throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedProtocol, "type/protocol",
                        "Unknown JSON outbound type.")
                };

                protocol = server.ConfigType.ToString();
                var tag = fields.Text("tag");
                if (xray)
                    ReadXray(fields, server);
                else
                    ReadSingBox(fields, server);
                fields.EnsureEmpty();

                server.Address = server.Address.Trim().Trim('[', ']');
                if (Uri.CheckHostName(server.Address) == UriHostNameType.Unknown)
                    throw Invalid("server");
                // sing-box defaults TLS verification to the server address even with a custom transport Host.
                if (!xray && server is VMessServer or TrojanServer && server.StreamSecurity == "tls" &&
                    server.Sni.IsNullOrEmpty() && server.RequestHost.IsNotEmpty())
                    server.Sni = server.Address;
                server.Remarks = string.IsNullOrWhiteSpace(tag) ? server.Address : tag;
                issues.ValidateFields(server, source, index);
                nodes.Add(server);
            }
            catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or OverflowException or JsonException)
            {
                issues.Record(source, index, protocol, e);
            }
        }

        void ReadDocument(JsonElement item)
        {
            var full = false;
            // A standalone selector also has "outbounds", but those are references, not nodes.
            if (item.ValueKind == JsonValueKind.Object && !item.TryGetProperty("type", out _) &&
                !item.TryGetProperty("protocol", out _))
            {
                foreach (var property in item.EnumerateObject())
                {
                    if (property.Name is not ("outbounds" or "endpoints"))
                        continue;
                    full = true;
                    if (property.Value.ValueKind == JsonValueKind.Null)
                        continue;
                    if (property.Value.ValueKind != JsonValueKind.Array)
                    {
                        issues.Record("JSON list", ++index, "unknown", Invalid("outbounds/endpoints"));
                        continue;
                    }
                    foreach (var entry in property.Value.EnumerateArray())
                        ReadNode(entry, property.Name == "endpoints" ? "JSON endpoint" : "JSON outbound");
                }
            }
            if (!full)
                ReadNode(item, "JSON outbound", standalone: true);
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                try
                {
                    ReadDocument(item);
                }
                catch (InvalidOperationException e)
                {
                    // JsonDocument may only discover malformed UTF-16 when reading a property name.
                    issues.Record("JSON list", ++index, "unknown", e);
                }
            }
        }
        else
            ReadDocument(root);

        if (nodes.Count == 0 && issues.Skipped == 0)
            issues.DocumentError("No nodes found.");
        return nodes;
    }

    private static void ReadSingBox(Fields fields, Server server)
    {
        var extra = server.ProtoExtra;
        if (fields.Text("detour") is { Length: > 0 })
            throw Unsupported("detour");
        if (fields.Map("multiplex").Flag("enabled") == true)
            throw Unsupported("multiplex");
        extra.TcpFastOpen = fields.Flag("tcp_fast_open");
        extra.MultiPathTcp = fields.Flag("tcp_multi_path");
        extra.Udp = fields.Join("network") switch
        {
            null or "" or "tcp,udp" or "udp,tcp" => null,
            "tcp" => false,
            _ => throw Unsupported("network")
        };
        if (server is WireGuardServer)
        {
            ReadWireGuard(fields, server, false);
            return;
        }

        server.Address = fields.Required("server");
        server.Port = fields.Number("server_port") ?? 0;
        switch (server)
        {
            case VMessServer or TrojanServer:
                if (server is TrojanServer)
                    server.Password = fields.Required("password");
                else
                {
                    server.Password = fields.Required("uuid");
                    var encoding = fields.Text("packet_encoding");
                    extra.PacketEncoding = SubscriptionTransport.PacketEncoding(encoding == "" ? "none" : encoding, null, null);
                    if (server is VLESSServer)
                        extra.Flow = fields.Text("flow");
                    else
                    {
                        extra.VmessSecurity = fields.Text("security") ?? "auto";
                        extra.AlterId = fields.Number("alter_id") ?? 0;
                        if (fields.Flag("global_padding") == true || fields.Flag("authenticated_length") == true)
                            throw Unsupported("global_padding/authenticated_length");
                    }
                }
                var transport = fields.Map("transport");
                ReadTransport(server, transport.Text("type") ?? "tcp", transport);
                break;
            case ShadowsocksServer ss:
                ReadShadowsocks(fields, ss);
                return;
            case SocksServer or HttpServer or NaiveServer or MASQUEServer:
                server.Username = fields.Text("username");
                server.Password = fields.Text("password");
                if (server is SocksServer)
                {
                    if (fields.Text("version") is not (null or "" or "5" or "5h"))
                        throw Unsupported("version");
                    extra.Uot = ReadUdpOverTcp(fields);
                    return;
                }
                if (server is HttpServer)
                    extra.HttpHeaders = ReadHeaders(fields.Take("headers"));
                else if (server is MASQUEServer)
                {
                    extra.MasquePath = fields.Text("path");
                    extra.MasqueHeaders = ReadHeaders(fields.Take("headers"));
                }
                else
                {
                    extra.NaiveQuic = fields.Flag("quic");
                    extra.CongestionControl = fields.Text("quic_congestion_control");
                    extra.InsecureConcurrency = fields.Number("insecure_concurrency");
                    extra.Uot = ReadUdpOverTcp(fields);
                }
                break;
            case Hysteria2Server:
                server.Password = fields.Text("password") ?? "";
                extra.UpMbps = fields.Number("up_mbps");
                extra.DownMbps = fields.Number("down_mbps");
                extra.BbrProfile = fields.Text("bbr_profile");
                extra.Ports = fields.Join("server_ports")?.Replace(':', '-');
                if (server.Port == 0 && extra.Ports is { Length: > 0 })
                    server.Port = ParseInteger(extra.Ports.Split(',', '-')[0], "server_ports");
                extra.HopInterval = Seconds(fields, "hop_interval");
                extra.HopIntervalMax = Seconds(fields, "hop_interval_max");
                var obfs = fields.Map("obfs");
                Hysteria2Util.ReadObfuscation(extra, obfs.Text("type"), obfs.Text("password"),
                    obfs.Text("min_packet_size"), obfs.Text("max_packet_size"));
                obfs.EnsureEmpty();
                break;
            case TUICServer:
                server.Username = fields.Required("uuid");
                server.Password = fields.Required("password");
                extra.CongestionControl = fields.Text("congestion_control") ?? "cubic";
                extra.TuicUdpRelayMode = fields.Text("udp_relay_mode")?.ToLowerInvariant();
                if (extra.TuicUdpRelayMode is not (null or "" or "native" or "quic"))
                    throw Invalid("udp_relay_mode");
                extra.TuicReduceRtt = fields.Flag("zero_rtt_handshake");
                extra.TuicHeartbeatMs = TUICUtil.ParseHeartbeat(fields.Text("heartbeat"));
                extra.TuicUdpOverStream = fields.Flag("udp_over_stream");
                if (extra.TuicUdpOverStream == true)
                    extra.TuicUdpOverStreamVersion = 2;
                break;
            case AnyTLSServer:
                server.Password = fields.Required("password");
                extra.AnyTlsIdleSessionCheckIntervalSeconds = AnyTLSUtil.ParseSeconds(
                    fields.Text("idle_session_check_interval"), "idle_session_check_interval");
                extra.AnyTlsIdleSessionTimeoutSeconds = AnyTLSUtil.ParseSeconds(
                    fields.Text("idle_session_timeout"), "idle_session_timeout");
                extra.AnyTlsMinIdleSession = fields.Number("min_idle_session");
                break;
            case SSHServer:
                // sing-box applies these defaults only to SSH outbounds.
                if (server.Port == 0) server.Port = 22;
                server.Username = fields.Text("user") is { Length: > 0 } user ? user : "root";
                server.Password = fields.Text("password");
                extra.SshPrivateKey = fields.Join("private_key", "\n");
                extra.SshPrivateKeyPassphrase = fields.Text("private_key_passphrase");
                extra.SshHostKey = fields.Join("host_key", "\n");
                extra.SshHostKeyAlgorithms = fields.Join("host_key_algorithms");
                extra.SshClientVersion = fields.Text("client_version");
                return;
        }
        ReadSingBoxTls(server, fields.Map("tls"));
    }

    private static string? Seconds(Fields fields, string key) =>
        AnyTLSUtil.ParseSeconds(fields.Text(key), key)?.ToString(CultureInfo.InvariantCulture);

    private static bool? ReadUdpOverTcp(Fields fields)
    {
        if (!fields.IsObject("udp_over_tcp"))
            return fields.Flag("udp_over_tcp");
        var uot = fields.Map("udp_over_tcp");
        var enabled = uot.Flag("enabled");
        if (enabled == true && uot.Number("version") is not (null or 2))
            throw Unsupported("udp_over_tcp.version");
        return enabled;
    }

    private static void ReadShadowsocks(Fields fields, ShadowsocksServer server)
    {
        server.ProtoExtra.SsMethod = fields.Required("method");
        server.Password = fields.Text("password") ?? "";
        server.ProtoExtra.Uot = ReadUdpOverTcp(fields);
        var plugin = fields.Text("plugin");
        var options = fields.Text("plugin_opts");
        if (string.IsNullOrEmpty(plugin) && !string.IsNullOrEmpty(options))
            throw Invalid("plugin_opts");
        ShadowsocksUtil.ApplyPlugin(server, plugin, options);
    }

    private static void ReadSingBoxTls(Server server, Fields tls)
    {
        var required = server is Hysteria2Server or AnyTLSServer or TUICServer or NaiveServer or MASQUEServer;
        // sing-box uses an explicit switch, including for Trojan. URI defaults do not apply.
        if (tls.Flag("enabled") != true)
        {
            if (required) throw Unsupported("tls.enabled");
            server.StreamSecurity = "none";
            return;
        }

        server.StreamSecurity = "tls";
        server.Sni = tls.Text("server_name");
        server.AllowInsecure = tls.Flag("insecure") ?? false;
        server.Alpn = tls.Join("alpn") ?? "";
        server.Cert = tls.Join("certificate", "\n");
        if (server is NaiveServer && (server.AllowInsecure == true || server.Alpn.Length > 0))
            throw Unsupported("tls.insecure/alpn");
        if (server is TUICServer)
            server.ProtoExtra.TuicDisableSni = tls.Flag("disable_sni");
        else if (tls.Flag("disable_sni") == true)
            throw Unsupported("tls.disable_sni");

        var utls = tls.Map("utls");
        if (utls.Flag("enabled") == true)
        {
            if (server is NaiveServer) throw Unsupported("tls.utls");
            server.Fingerprint = utls.Text("fingerprint") ?? "chrome";
            utls.EnsureEmpty();
        }
        var reality = tls.Map("reality");
        if (reality.Flag("enabled") == true)
        {
            if (server is not (VMessServer or TrojanServer)) throw Unsupported("tls.reality");
            server.StreamSecurity = "reality";
            server.PublicKey = reality.Required("public_key");
            server.ShortId = reality.Text("short_id");
            server.ProtoExtra.RealitySupportX25519Mlkem768 = reality.Flag("support_x25519mlkem768");
            reality.EnsureEmpty();
        }
        var ech = tls.Map("ech");
        if (ech.Flag("enabled") == true)
        {
            var config = ech.Join("config", "\n");
            if (string.IsNullOrWhiteSpace(config))
            {
                server.EchEnabled = true;
                server.EchQueryServerName = ech.Text("query_server_name");
            }
            else if (PemEncoding.TryFind(config, out var pem) && config[pem.Label] == "ECH CONFIGS")
                server.EchConfigList = string.Concat(config[pem.Base64Data].Where(c => !char.IsWhiteSpace(c)));
            else
                server.EchConfigList = config;
            ech.EnsureEmpty();
        }
        tls.EnsureEmpty();
    }

    private static void ReadXray(Fields fields, Server server)
    {
        var settings = fields.Map("settings");
        var stream = fields.Map("streamSettings");
        var extra = server.ProtoExtra;
        if (fields.Text("sendThrough") is not (null or "" or "0.0.0.0" or "::"))
            throw Unsupported("sendThrough");
        if (!fields.Map("proxySettings").IsEmpty)
            throw Unsupported("proxySettings");
        if (fields.Map("mux").Flag("enabled") == true)
            throw Unsupported("mux");
        if (fields.Text("targetStrategy")?.ToLowerInvariant() is not (null or "" or "asis"))
            throw Unsupported("targetStrategy");
        if (server is WireGuardServer)
        {
            ReadWireGuard(settings, server, true);
            settings.EnsureEmpty();
            stream.EnsureEmpty();
            return;
        }

        // Recent Xray accepts a flat settings object as well as the older vnext / servers layout.
        // Do not silently pick one endpoint or identity when multiple are supplied.
        var arrayKey = server is VMessServer ? "vnext" : "servers";
        var target = settings.Has(arrayKey) ? settings.Single(arrayKey) : settings;
        server.Address = target.Required("address");
        server.Port = target.Number("port") ?? 0;
        var auth = target.Has("users") ? target.Single("users", allowEmpty: server is HttpServer or SocksServer) : target;
        auth.Take("email");
        auth.Take("level");
        switch (server)
        {
            case VMessServer:
                server.Password = auth.Required("id");
                extra.PacketEncoding = SubscriptionTransport.PacketEncoding(settings.Text("packetEncoding"), null, null);
                if (server is VLESSServer)
                {
                    extra.Flow = auth.Text("flow");
                    extra.VlessEncryption = auth.Text("encryption") ?? "none";
                }
                else
                {
                    extra.AlterId = auth.Number("alterId") ?? 0;
                    extra.VmessSecurity = auth.Text("security") ?? "auto";
                }
                break;
            case TrojanServer:
                server.Password = auth.Required("password");
                extra.Flow = auth.Text("flow");
                if (auth.Flag("ota") == true) throw Unsupported("ota");
                break;
            case ShadowsocksServer ss:
                if (auth.Flag("ota") == true) throw Unsupported("ota");
                ReadShadowsocks(auth, ss);
                break;
            case HttpServer or SocksServer:
                if (server is SocksServer && settings.Text("version") is not (null or "" or "5"))
                    throw Unsupported("version");
                server.Username = auth.Text("user");
                server.Password = auth.Text("pass");
                break;
            case Hysteria2Server:
                if (settings.Number("version") != 2) throw Unsupported("version");
                var hy = stream.Map("hysteriaSettings");
                if (hy.Number("version") is not (null or 2)) throw Unsupported("hysteriaSettings.version");
                server.Password = hy.Required("auth");
                extra.UpMbps = Hysteria2Util.ReadMbps(hy.Text("up"), "up");
                extra.DownMbps = Hysteria2Util.ReadMbps(hy.Text("down"), "down");
                var hop = hy.Map("udphop");
                extra.Ports = hop.Text("ports");
                extra.HopInterval = hop.Text("interval");
                hop.EnsureEmpty();
                hy.EnsureEmpty();
                break;
        }
        auth.EnsureEmpty();
        target.EnsureEmpty();
        settings.EnsureEmpty();

        var sockopt = stream.Map("sockopt");
        extra.TcpFastOpen = sockopt.Flag("tcpFastOpen");
        extra.MultiPathTcp = sockopt.Flag("tcpMptcp");
        if (sockopt.Text("domainStrategy")?.ToLowerInvariant() is not (null or "" or "asis"))
            throw Unsupported("sockopt.domainStrategy");
        sockopt.EnsureEmpty();

        var network = (stream.Text("network") ?? stream.Text("method") ?? "tcp").ToLowerInvariant();
        if (server is Hysteria2Server)
        {
            if (network != "hysteria") throw Unsupported("network");
            if (stream.Has("finalmask"))
            {
                var finalMask = stream.Map("finalmask");
                var obfs = finalMask.Single("udp");
                if (obfs.Required("type") != "salamander") throw Unsupported("finalmask");
                var options = obfs.Map("settings");
                Hysteria2Util.ReadObfuscation(extra, "salamander", options.Required("password"), null, null);
                options.EnsureEmpty();
                obfs.EnsureEmpty();
                finalMask.EnsureEmpty();
            }
        }
        else
        {
            if (server is not (VMessServer or TrojanServer) && network is not ("tcp" or "raw"))
                throw Unsupported("network");
            var transport = network switch
            {
                "tcp" or "raw" => stream.Has("rawSettings") ? "rawSettings" : "tcpSettings",
                "xhttp" or "splithttp" => stream.Has("xhttpSettings") ? "xhttpSettings" : "splithttpSettings",
                "ws" or "websocket" => "wsSettings",
                "httpupgrade" => "httpupgradeSettings",
                "http" or "h2" => "httpSettings",
                "grpc" => "grpcSettings",
                "kcp" or "mkcp" => "kcpSettings",
                "quic" => "quicSettings",
                _ => throw Unsupported("network")
            };
            ReadTransport(server, network, stream.Map(transport));
            if (stream.Take("finalmask") is { } mask)
                ServerUtilBase.ReadKcpQuery(server, null, null, mask.GetRawText());
        }
        var security = ServerUtilBase.NormalizeSecurity(stream.Text("security"));
        if (security is "tls" or "reality")
        {
            if (server is SocksServer or ShadowsocksServer)
                throw Unsupported("security");
            if (security == "reality" && server is not (VMessServer or TrojanServer))
                throw Unsupported("realitySettings");
            server.StreamSecurity = security;
            ReadXrayTls(server, stream.Map(security + "Settings"));
        }
        else
        {
            if (server is Hysteria2Server)
                throw Unsupported("security");
            server.StreamSecurity = "none";
        }
        stream.EnsureEmpty();
    }

    private static void ReadXrayTls(Server server, Fields tls)
    {
        server.Sni = tls.Text("serverName");
        server.Fingerprint = tls.Text("fingerprint");
        if (server.StreamSecurity == "reality")
        {
            server.PublicKey = tls.Text("publicKey") ?? tls.Required("password");
            server.ShortId = tls.Text("shortId");
            server.SpiderX = tls.Text("spiderX");
            server.Mldsa65Verify = tls.Text("mldsa65Verify");
            server.ProtoExtra.RealitySupportX25519Mlkem768 = tls.Flag("supportX25519MLKEM768");
            tls.Take("show");
        }
        else
        {
            server.AllowInsecure = tls.Flag("allowInsecure") ?? false;
            server.Alpn = tls.Join("alpn") ?? "";
            server.CertSha = tls.Join("pinnedPeerCertSha256");
            ServerUtilBase.ApplyCertificateName(server, tls.Join("verifyPeerCertByName"));
            server.EchConfigList = tls.Text("echConfigList");
            server.EchForceQuery = tls.Text("echForceQuery");
            if (tls.Flag("disableSystemRoot") == true)
            {
                var cert = tls.Single("certificates");
                if (cert.Text("usage") != "verify") throw Unsupported("certificates.usage");
                server.Cert = cert.Join("certificate", "\n");
                if (string.IsNullOrWhiteSpace(server.Cert)) throw Invalid("certificates.certificate");
                cert.EnsureEmpty();
            }
        }
        tls.EnsureEmpty();
    }

    private static void ReadWireGuard(Fields fields, Server server, bool xray)
    {
        var extra = server.ProtoExtra;
        server.Password = fields.Required(xray ? "secretKey" : "private_key");
        extra.WgInterfaceAddress = fields.Join("address") ?? fields.Join("local_address");
        extra.WgMtu = fields.Number("mtu");
        extra.WgDns = fields.Join("dns");
        if (fields.Flag("system") == true || fields.Flag("system_interface") == true)
            throw Unsupported("system");
        fields.Take("workers");
        fields.Take("noKernelTun");
        var reserved = fields.Join("reserved");
        // Older sing-box WireGuard outbounds store peer settings on the node itself.
        var peer = fields.Has("peers") ? fields.Single("peers") : fields;
        if (xray)
        {
            var endpoint = peer.Required("endpoint");
            var colon = endpoint.LastIndexOf(':');
            if (colon <= 0) throw Invalid("endpoint");
            server.Address = endpoint[..colon];
            server.Port = ParseInteger(endpoint[(colon + 1)..], "endpoint");
        }
        else
        {
            server.Address = peer.Text("address") ?? peer.Required("server");
            server.Port = peer.Number("port") ?? peer.Number("server_port") ?? 0;
        }
        extra.WgPublicKey = peer.Text("public_key") ?? peer.Required("peer_public_key");
        extra.WgPresharedKey = peer.Text("pre_shared_key");
        extra.WgAllowedIPs = peer.Join("allowed_ips");
        if (!xray && peer != fields && extra.WgAllowedIPs == null)
            throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, "allowed_ips",
                "A sing-box WireGuard peer requires explicit allowed IPs.");
        if (extra.WgAllowedIPs != null && string.IsNullOrWhiteSpace(extra.WgAllowedIPs))
            throw Invalid("allowed_ips");
        extra.WgPersistentKeepalive = peer.Number("persistent_keepalive_interval") ?? peer.Number("keepAlive");
        reserved ??= peer.Join("reserved");
        if (reserved != null)
        {
            if (!ServerValidator.TryNormalizeWireGuardReserved(reserved, out var normalized)) throw Invalid("reserved");
            extra.WgReserved = normalized;
        }
        peer.EnsureEmpty();
    }

    private static void ReadTransport(Server server, string network, Fields transport)
    {
        server.Network = network.Trim().ToLowerInvariant() switch
        {
            "raw" => "tcp",
            "websocket" => "ws",
            "http" => "h2",
            "mkcp" => "kcp",
            "splithttp" => "xhttp",
            var type => type
        };
        switch (server.Network)
        {
            case "tcp":
                if (transport.Has("header")) server.HeaderType = ReadHeader(transport);
                break;
            case "ws" or "httpupgrade":
                server.Path = transport.Text("path") ?? "/";
                server.RequestHost = transport.Text("host");
                server.ProtoExtra.WsHeaders = ReadHeaders(transport.Take("headers"), server);
                server.ProtoExtra.WsEarlyData = transport.Number("max_early_data");
                server.ProtoExtra.WsEarlyDataHeader = transport.Text("early_data_header_name");
                break;
            case "grpc":
                server.Path = transport.Text("service_name");
                server.RequestHost = transport.Text("authority");
                server.HeaderType = transport.Flag("multiMode") == true ? Constants.GrpcMultiMode : Constants.GrpcGunMode;
                break;
            case "h2":
                server.RequestHost = transport.Join("host");
                server.Path = transport.Text("path");
                break;
            case "xhttp":
                server.RequestHost = transport.Text("host");
                server.Path = transport.Text("path");
                server.HeaderType = transport.Text("mode") ?? "auto";
                if (!Constants.XhttpMode.Contains(server.HeaderType)) throw Invalid("xhttpSettings.mode");
                if (transport.Take("extra") is { } extra)
                {
                    if (extra.ValueKind != JsonValueKind.Object) throw Invalid("xhttpSettings.extra");
                    server.Extra = extra.GetRawText();
                }
                break;
            case "kcp":
                server.Path = transport.Text("seed");
                server.HeaderType = ReadHeader(transport);
                server.ProtoExtra.Kcp = new NodeKcpOptions
                {
                    Mtu = transport.Number("mtu"),
                    Tti = transport.Number("tti"),
                    UplinkCapacity = transport.Number("uplinkCapacity"),
                    DownlinkCapacity = transport.Number("downlinkCapacity"),
                    Congestion = transport.Flag("congestion"),
                    ReadBufferSize = KcpBytes(transport.Number("readBufferSize")),
                    WriteBufferSize = KcpBytes(transport.Number("writeBufferSize"))
                };
                break;
            case "quic":
                server.RequestHost = transport.Text("security");
                server.Path = transport.Text("key");
                server.HeaderType = ReadHeader(transport);
                break;
            default:
                throw Unsupported("network");
        }
        transport.EnsureEmpty();
    }

    private static int? KcpBytes(int? mib) => mib switch
    {
        null => null,
        >= 0 and < 2048 => mib.Value * 1024 * 1024,
        _ => throw Invalid("kcpSettings.buffer")
    };

    private static string ReadHeader(Fields transport)
    {
        var header = transport.Map("header");
        var type = header.Text("type") ?? "none";
        header.EnsureEmpty();
        return type;
    }

    private static string? ReadHeaders(JsonElement? headers, Server? ws = null)
    {
        if (headers == null) return null;
        if (headers.Value.ValueKind != JsonValueKind.Object) throw Invalid("headers");
        var lines = new List<string>();
        foreach (var field in headers.Value.EnumerateObject())
        {
            if (!SubscriptionTransport.IsHeaderName(field.Name)) throw Invalid("headers");
            foreach (var value in Strings(field.Value, "headers"))
            {
                if (value.IndexOfAny(['\r', '\n']) >= 0) throw Invalid("headers");
                if (ws != null && field.Name.Equals("Host", StringComparison.OrdinalIgnoreCase))
                {
                    if (ws.RequestHost.IsNotEmpty() && !string.Equals(ws.RequestHost, value, StringComparison.OrdinalIgnoreCase))
                        throw Invalid("headers.Host");
                    ws.RequestHost = value;
                }
                else lines.Add($"{field.Name}: {value}");
            }
        }
        if (lines.Count == 0) return null;
        // Single-line HTTP cookies otherwise trigger legacy semicolon-separated header parsing.
        var result = string.Join('\n', lines);
        return ws == null && lines.Count == 1 && result.IndexOfAny([';', '|']) >= 0 ? result + "\n" : result;
    }

    private static string[] Strings(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Array
            ? element.EnumerateArray().Select(value => Scalar(value, key)).ToArray()
            : [Scalar(element, key)];

    private static string Scalar(JsonElement value, string key) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.GetRawText(),
        _ => throw Invalid(key)
    };

    private static int ParseInteger(string text, string key) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value : throw Invalid(key);

    private static SubscriptionParseException Invalid(string field) =>
        new(SubscriptionIssueKind.InvalidValue, field, "Invalid JSON field value or shape.");

    private static SubscriptionParseException Unsupported(string field) =>
        new(SubscriptionIssueKind.UnsupportedOption, field, "Cannot preserve this JSON option in a standalone node.");

    // Consume a known schema explicitly. Unrecognized fields may affect authentication or routing.
    private sealed class Fields
    {
        private readonly Dictionary<string, JsonElement> _values = new(StringComparer.OrdinalIgnoreCase);
        private readonly string _scope;

        internal Fields(JsonElement? item, string scope)
        {
            _scope = scope;
            if (item == null) return;
            if (item.Value.ValueKind != JsonValueKind.Object) throw Invalid(scope);
            foreach (var field in item.Value.EnumerateObject())
            {
                var key = Key(field.Name);
                if (field.Value.ValueKind == JsonValueKind.Null)
                {
                    if (key.Equals("allowedips", StringComparison.OrdinalIgnoreCase)) throw Invalid("allowed_ips");
                    continue;
                }
                if (!_values.TryAdd(key, field.Value)) throw Invalid(scope);
            }
        }

        private static string Key(string name) => name.Replace("_", "").Replace("-", "");
        internal bool IsEmpty => _values.Count == 0;
        internal bool Has(string key) => _values.ContainsKey(Key(key));
        internal bool IsObject(string key) => _values.TryGetValue(Key(key), out var value) && value.ValueKind == JsonValueKind.Object;
        internal JsonElement? Take(string key) => _values.Remove(Key(key), out var value) ? value : null;
        internal Fields Map(string key) => new(Take(key), key);

        internal Fields Single(string key, bool allowEmpty = false)
        {
            if (Take(key) is not { ValueKind: JsonValueKind.Array } list) throw Invalid(key);
            if (allowEmpty && list.GetArrayLength() == 0) return new Fields(null, key);
            if (list.GetArrayLength() != 1) throw Unsupported(key);
            return new Fields(list[0], key);
        }

        internal string? Text(string key) => Take(key) is { } value ? Scalar(value, key) : null;
        internal string Required(string key) => Text(key) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, key, "Missing required JSON field.");
        internal int? Number(string key) => Text(key) is { } text ? ParseInteger(text, key) : null;
        internal string? Join(string key, string separator = ",") =>
            Take(key) is { } value ? string.Join(separator, Strings(value, key)) : null;

        internal bool? Flag(string key) => Take(key) is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => Scalar(value, key).ToLowerInvariant() switch
                {
                    "1" or "true" => true,
                    "0" or "false" => false,
                    _ => throw Invalid(key)
                }
            }
            : null;

        internal void EnsureEmpty()
        {
            if (!IsEmpty) throw Unsupported(_scope);
        }
    }
}
