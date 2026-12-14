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
        void ReadDocument(JsonElement item)
        {
            // A selector also has "outbounds", but those are references rather than nodes.
            if (item.ValueKind == JsonValueKind.Object && !item.TryGetProperty("type", out _) &&
                !item.TryGetProperty("protocol", out _))
            {
                var full = false;
                foreach (var property in item.EnumerateObject())
                {
                    if (property.Name is not ("outbounds" or "endpoints")) continue;
                    full = true;
                    if (property.Value.ValueKind == JsonValueKind.Null) continue;
                    if (property.Value.ValueKind != JsonValueKind.Array)
                    {
                        issues.Record("JSON list", ++index, "unknown", Invalid("outbounds/endpoints"));
                        continue;
                    }
                    var listSource = property.Name == "endpoints" ? "JSON endpoint" : "JSON outbound";
                    foreach (var entry in property.Value.EnumerateArray())
                        issues.ReadEntry(entry, nodes, listSource, ++index, ReadOutbound);
                }
                if (full) return;

                issues.ReadEntry(item, nodes, "JSON outbound", ++index, ReadStandalone);
                return;
            }
            issues.ReadEntry(item, nodes, "JSON outbound", ++index, ReadOutbound);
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

    private static Server? ReadStandalone(JsonElement item, ref EntryOrigin origin)
    {
        var fields = new Fields(item, "outbound");
        // Only bare entries can be SIP008. A typed sing-box outbound can have the same keys.
        if (!fields.Has("type") && !fields.Has("protocol") && fields.Has("method") && fields.Has("server_port"))
            return Sip008Parser.ReadServer(item, ref origin);
        return ReadOutbound(fields, ref origin);
    }

    private static Server? ReadOutbound(JsonElement item, ref EntryOrigin origin) =>
        ReadOutbound(new Fields(item, "outbound"), ref origin);

    private static Server? ReadOutbound(Fields fields, ref EntryOrigin origin)
    {
        var xray = fields.Has("protocol");
        var kind = fields.Required(xray ? "protocol" : "type").ToLowerInvariant();
        if (kind is "direct" or "block" or "dns" or "selector" or "urltest" or "freedom" or "blackhole" or "loopback")
            return null;

        var server = StructuredProxy.Create(xray ? ProxyFormat.Xray : ProxyFormat.SingBox, kind);
        origin.Protocol = server.ConfigType.ToString();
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
        return server;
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
                    ReadVmessOrVless(fields, server);
                var transport = fields.Map("transport");
                ReadTransport(server, transport.Text("type") ?? "tcp", transport);
                break;
            case ShadowsocksServer ss:
                ReadShadowsocks(fields, ss);
                return;
            case SocksServer:
                ReadCredentials(fields, server);
                if (fields.Text("version") is not (null or "" or "5" or "5h"))
                    throw Unsupported("version");
                extra.Uot = ReadUdpOverTcp(fields);
                return;
            case HttpServer:
                ReadCredentials(fields, server);
                extra.HttpHeaders = ReadHeaders(fields.Take("headers"));
                break;
            case MASQUEServer:
                ReadCredentials(fields, server);
                extra.MasquePath = fields.Text("path");
                extra.MasqueHeaders = ReadHeaders(fields.Take("headers"));
                break;
            case NaiveServer:
                ReadCredentials(fields, server);
                extra.NaiveQuic = fields.Flag("quic");
                extra.CongestionControl = fields.Text("quic_congestion_control");
                extra.InsecureConcurrency = fields.Number("insecure_concurrency");
                extra.Uot = ReadUdpOverTcp(fields);
                break;
            case Hysteria2Server:
                ReadSingBoxHysteria2(fields, server);
                break;
            case TUICServer:
                ReadSingBoxTuic(fields, server);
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
        // sing-box resolves an omitted or automatic VMess cipher to zero when TLS is active.
        if (server.ConfigType == EConfigType.VMess && server.StreamSecurity is "tls" or "reality" &&
            extra.VmessSecurity is null or "" or "auto")
            extra.VmessSecurity = "zero";
    }

    private static void ReadCredentials(Fields fields, Server server)
    {
        server.Username = fields.Text("username");
        server.Password = fields.Text("password");
    }

    // Xray keeps packetEncoding on settings and credentials on an optional nested user.
    // sing-box keeps both on the outbound and uses an empty encoding to disable packet framing.
    private static void ReadVmessOrVless(Fields auth, Server server, Fields? xraySettings = null)
    {
        var extra = server.ProtoExtra;
        var xray = xraySettings != null;
        server.Password = auth.Required(xray ? "id" : "uuid");
        var encoding = xraySettings == null ? auth.Text("packet_encoding") : xraySettings.Text("packetEncoding");
        extra.PacketEncoding = SubscriptionTransport.PacketEncoding(!xray && encoding == "" ? "none" : encoding, null, null);
        if (server is VLESSServer)
        {
            extra.Flow = auth.Text("flow");
            if (xray) extra.VlessEncryption = auth.Text("encryption") ?? "none";
            return;
        }
        extra.AlterId = auth.Number(xray ? "alterId" : "alter_id") ?? 0;
        extra.VmessSecurity = auth.Text("security") ?? "auto";
        if (!xray && (auth.Flag("global_padding") == true || auth.Flag("authenticated_length") == true))
            throw Unsupported("global_padding/authenticated_length");
    }

    private static void ReadSingBoxHysteria2(Fields fields, Server server)
    {
        var extra = server.ProtoExtra;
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
    }

    private static void ReadSingBoxTuic(Fields fields, Server server)
    {
        var extra = server.ProtoExtra;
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

        ReadXrayTarget(server, settings, stream);
        ReadXrayTransport(server, stream);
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

    private static void ReadXrayTarget(Server server, Fields settings, Fields stream)
    {
        var extra = server.ProtoExtra;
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
                ReadVmessOrVless(auth, server, settings);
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
                if (server is HttpServer)
                    extra.HttpHeaders = ReadHeaders(settings.Take("headers"), xrayProxy: true);
                server.Username = auth.Text("user");
                server.Password = auth.Text("pass");
                break;
            case Hysteria2Server:
                ReadXrayHysteria2(settings, stream, server);
                break;
        }
        auth.EnsureEmpty();
        target.EnsureEmpty();
        settings.EnsureEmpty();
    }

    private static void ReadXrayHysteria2(Fields settings, Fields stream, Server server)
    {
        var extra = server.ProtoExtra;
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
    }

    private static void ReadXrayTransport(Server server, Fields stream)
    {
        var extra = server.ProtoExtra;
        var sockopt = stream.Map("sockopt");
        extra.TcpFastOpen = sockopt.Flag("tcpFastOpen");
        extra.MultiPathTcp = sockopt.Flag("tcpMptcp");
        if (sockopt.Text("domainStrategy")?.ToLowerInvariant() is not (null or "" or "asis"))
            throw Unsupported("sockopt.domainStrategy");
        sockopt.EnsureEmpty();

        var network = XrayStreamOptions.Network(stream.Text("network"), stream.Text("method"));
        if (server is Hysteria2Server)
        {
            if (network != "hysteria") throw Unsupported("network");
            if (stream.Has("finalmask"))
                ReadHysteriaMask(stream.Map("finalmask"), extra);
            return;
        }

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
        ReadTransport(server, network, stream.Map(transport), xray: true);
        if (stream.Take("finalmask") is { } mask)
            ServerUtilBase.ReadKcpQuery(server, null, null, mask.GetRawText());
    }

    private static void ReadHysteriaMask(Fields finalMask, ProtocolExtraItem extra)
    {
        var obfs = finalMask.Single("udp");
        if (obfs.Required("type") != "salamander") throw Unsupported("finalmask");
        var options = obfs.Map("settings");
        Hysteria2Util.ReadObfuscation(extra, "salamander", options.Required("password"), null, null);
        options.EnsureEmpty();
        obfs.EnsureEmpty();
        finalMask.EnsureEmpty();
    }

    private static void ReadXrayTls(Server server, Fields tls)
    {
        server.Sni = tls.Text("serverName");
        server.Fingerprint = tls.Text("fingerprint");
        if (server.StreamSecurity == "reality")
        {
            server.PublicKey = XrayStreamOptions.RealityKey(tls.Text("publicKey"), tls.Text("password")) ??
                throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, "publicKey", "Missing REALITY public key.");
            server.ShortId = tls.Text("shortId");
            server.SpiderX = tls.Text("spiderX");
            server.Mldsa65Verify = tls.Text("mldsa65Verify");
            server.ProtoExtra.RealitySupportX25519Mlkem768 = tls.Flag("supportX25519MLKEM768");
            tls.Take("show");
        }
        else
        {
            // Xray verifies the destination, not the HTTP Host or gRPC authority.
            // Set this before checking an explicit verifyPeerCertByName.
            if (server.Sni.IsNullOrEmpty() && (server.RequestHost.IsNotEmpty() || server.Network is "ws" or "httpupgrade"))
                server.Sni = server.Address.Trim().Trim('[', ']');
            if (server.Network is "ws" or "httpupgrade" && server.RequestHost.IsNullOrEmpty())
                server.RequestHost = ProxyUri.Host(server.Sni);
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

    private static void ReadTransport(Server server, string network, Fields transport, bool xray = false)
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
                if (transport.Has("header"))
                    server.HeaderType = ReadHeader(transport, xray && server is VMessServer ? server : null);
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
                if (xray && server.HeaderType.Length == 0) server.HeaderType = "auto";
                if (!Constants.XhttpMode.Contains(server.HeaderType)) throw Invalid("xhttpSettings.mode");
                server.Extra = ReadXhttpExtra(transport, xray);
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

    private static string? ReadXhttpExtra(Fields transport, bool xray)
    {
        var extra = transport.Take("extra");
        if (extra is { ValueKind: not JsonValueKind.Object }) throw Invalid("xhttpSettings.extra");
        if (!xray || transport.IsEmpty) return extra?.GetRawText();

        // Xray replaces all direct extension fields when extra is present, keeping only host/path/mode.
        var direct = new Dictionary<string, JsonElement>();
        foreach (var key in XhttpOptions.DirectFields)
            if (transport.Take(key) is { } value && extra == null)
                direct.Add(key, value);
        return extra?.GetRawText() ?? JsonSerializer.Serialize(direct);
    }

    private static string ReadHeader(Fields transport, Server? tcp = null)
    {
        var header = transport.Map("header");
        var type = header.Text("type") ?? "none";
        if (tcp != null && type == Constants.TcpHeaderHttp && header.Has("request"))
            ReadXrayHttpRequest(tcp, header.Map("request"));
        header.EnsureEmpty();
        return type;
    }

    private static void ReadXrayHttpRequest(Server server, Fields request)
    {
        if (request.Text("version") is not (null or "" or "1.1"))
            throw Unsupported("header.request.version");
        var method = request.Text("method");
        var paths = request.Take("path") is { } path ? XrayStringList(path) : null;
        var headers = request.Take("headers");
        request.EnsureEmpty();
        StructuredProxy.ApplyHttpRequest(server, "header.request", method, paths, ReadXrayHttpHeaders(headers));
    }

    private static IEnumerable<(string Name, string[] Values)> ReadXrayHttpHeaders(JsonElement? headers)
    {
        if (headers == null) yield break;
        if (headers.Value.ValueKind != JsonValueKind.Object) throw Invalid("header.request.headers");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in headers.Value.EnumerateObject())
        {
            var values = XrayStringList(field.Value);
            if (!seen.Add(field.Name) || values.Length == 0) throw Invalid("header.request.headers");
            yield return (field.Name, values);
        }
    }

    // Xray StringList splits a scalar on commas, but preserves each element of a JSON array.
    private static string[] XrayStringList(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => (value.GetString() ?? "").Split(','),
        JsonValueKind.Array => value.EnumerateArray().Select(item => item.GetString() ?? throw Invalid("header.request")).ToArray(),
        _ => throw Invalid("header.request")
    };

    private static string? ReadHeaders(JsonElement? headers, Server? ws = null, bool xrayProxy = false)
    {
        if (headers == null) return null;
        if (headers.Value.ValueKind != JsonValueKind.Object) throw Invalid("headers");
        var lines = new List<string>();
        foreach (var field in headers.Value.EnumerateObject())
        {
            if (!ProxyHeaders.IsValidName(field.Name)) throw Invalid("headers");
            if (xrayProxy && field.Value.ValueKind != JsonValueKind.String) throw Invalid("headers");
            foreach (var value in Strings(field.Value, "headers"))
            {
                if (!ProxyHeaders.IsValidValue(value)) throw Invalid("headers");
                if (xrayProxy && value.Contains("{{", StringComparison.Ordinal)) throw Unsupported("headers.template");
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
        var result = string.Join('\n', lines);
        return ws == null ? ProxyHeaders.PreserveLines(result) : result;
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
