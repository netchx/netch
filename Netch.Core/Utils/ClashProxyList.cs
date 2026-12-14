using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using Netch.Services;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Netch.Utils;

internal static class ClashProxyList
{
    private static readonly JsonSerializerOptions ExtraJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static SubscriptionParseException Invalid(string field, string reason) =>
        new(SubscriptionIssueKind.InvalidValue, field, reason);

    private static SubscriptionParseException Unsupported(string field, string reason) =>
        new(SubscriptionIssueKind.UnsupportedOption, field, reason);

    private static SubscriptionParseException Missing(string field, string reason) =>
        new(SubscriptionIssueKind.MissingField, field, reason);

    internal static bool IsClashYaml(string text)
    {
        if (!text.Contains("proxies", StringComparison.Ordinal) &&
            !text.Contains("proxy-providers", StringComparison.Ordinal))
            return false;

        var yaml = new YamlStream();
        try
        {
            using var reader = new StringReader(text.TrimStart('\uFEFF'));
            yaml.Load(reader);
        }
        catch (Exception e) when (e is YamlException or InvalidOperationException)
        {
            return false;
        }

        try
        {
            return yaml.Documents.Select(d => d.RootNode).OfType<YamlMappingNode>().Any(root =>
                GetRootField(root, "proxies") is YamlSequenceNode || GetRootField(root, "proxy-providers") is YamlMappingNode);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static List<Server>? TryParse(string text, NodeImportIssues issues)
    {
        if (!text.Contains("proxies", StringComparison.Ordinal) &&
            !text.Contains("proxy-providers", StringComparison.Ordinal))
            return null;

        var yaml = new YamlStream();
        try
        {
            using var reader = new StringReader(text.TrimStart('\uFEFF'));
            yaml.Load(reader);
        }
        catch (Exception e) when (e is YamlException or InvalidOperationException)
        {
            // A URI can contain "proxies". Once a mapping has started, however,
            // an embedded URL in a broken configuration is not a standalone node.
            if (text.GetLines().FirstOrDefault(line => line.Contains(':')) is { } first &&
                ShareLink.StartsWithScheme(first.TrimStart()))
                return null;
            issues.DocumentError("Invalid YAML.", (e as YamlException)?.Start.Line);
            return [];
        }

        var lists = new List<YamlSequenceNode>();
        var recognized = false;
        var hasProviders = false;
        for (var document = 0; document < yaml.Documents.Count; document++)
        {
            if (yaml.Documents[document].RootNode is not YamlMappingNode root) continue;
            // A bad container must not hide its sibling or lists from other documents.
            foreach (var key in new[] { "proxies", "proxy-providers" })
            {
                try
                {
                    if (GetRootField(root, key) is not { } container) continue;
                    recognized = true;
                    if (IsYamlNull(container)) continue;
                    if (key == "proxies")
                    {
                        lists.Add(container as YamlSequenceNode ?? throw Invalid(key, "Expected a proxy sequence."));
                        continue;
                    }
                    hasProviders = true;
                    if (container is not YamlMappingNode map)
                        throw Invalid(key, "Expected a provider mapping.");
                    CollectInlinePayloads(map, lists, issues);
                }
                catch (FormatException e)
                {
                    recognized = true;
                    issues.Record("YAML document", document + 1, key, e);
                }
            }
        }

        if (!recognized) return null;
        var imported = new List<Server>();
        var position = 0;
        foreach (var proxy in lists.SelectMany(list => list.Children))
        {
            position++;
            var protocol = "unknown";
            try
            {
                var fields = new Fields(proxy);
                var server = Parse(fields, ref protocol);
                issues.ValidateFields(server, "YAML proxy", position);
                imported.Add(server);
            }
            catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or OverflowException or JsonException)
            {
                issues.Record("YAML proxy", position, protocol, e);
            }
        }
        if (position == 0 && issues.Skipped == 0)
            issues.DocumentError(hasProviders ? "No inline nodes." : "No nodes found.");
        return imported;
    }

    private static void CollectInlinePayloads(YamlMappingNode map, List<YamlSequenceNode> lists, NodeImportIssues issues)
    {
        var index = 0;
        foreach (var entry in Fields.ProviderEntries(map))
        {
            index++;
            try
            {
                var provider = new Fields(entry, "proxy-providers");
                // Never fetch a remote URL or open a path from a subscription.
                if (!string.Equals(provider.Text("type"), "inline", StringComparison.OrdinalIgnoreCase)) continue;
                var payload = provider.TakeNode("payload") as YamlSequenceNode ??
                    throw Missing("payload", "Expected an inline provider payload.");
                var overrides = provider.TakeNode("override");
                if (overrides != null && !IsYamlNull(overrides) && !new Fields(overrides, "override").IsEmpty ||
                    provider.Text("filter") is { Length: > 0 } ||
                    provider.Text("exclude-filter") is { Length: > 0 } || provider.Text("exclude-type") is { Length: > 0 })
                    throw Unsupported("proxy-providers", "Provider filters or overrides cannot be preserved.");
                lists.Add(payload);
            }
            catch (FormatException e)
            {
                issues.Record("YAML provider", index, "inline", e);
            }
        }
    }

    private static Server Parse(Fields fields, ref string protocol)
    {
        Server server = fields.Required("type").Trim().ToLowerInvariant() switch
        {
            "ss" => new ShadowsocksServer(),
            "ssr" => new ShadowsocksRServer(),
            "vmess" => new VMessServer(),
            "vless" => new VLESSServer(),
            "trojan" => new TrojanServer(),
            "hysteria2" => new Hysteria2Server(),
            "tuic" => new TUICServer(),
            "wireguard" => new WireGuardServer(),
            "anytls" => new AnyTLSServer(),
            "naive" => new NaiveServer(),
            "masque" => new MASQUEServer(),
            "trusttunnel" => new TrustTunnelServer(),
            "mieru" => new MieruServer(),
            "shadowquic" => new ShadowQUICServer(),
            "socks5" => new SocksServer(),
            "http" => new HttpServer(),
            "ssh" => new SSHServer(),
            _ => throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedProtocol, "type", "Unknown Clash proxy type.")
        };

        protocol = server.ConfigType.ToString();
        server.Remarks = fields.Required("name").Trim();
        if (server is not WireGuardServer)
        {
            server.Address = fields.Required("server").Trim();
            if (server is not MieruServer)
                server.Port = fields.Number("port") ?? (server is SSHServer ? 22 : 0);
        }

        var smux = fields.Map("smux");
        if (smux.Flag("enabled"))
            throw Unsupported("smux", "Clash multiplexing is unsupported.");
        if (fields.Text("ip-version") is not (null or "" or "dual"))
            throw Unsupported("ip-version", "IP family preferences are unsupported.");
        if (fields.Text("dialer-proxy") is { Length: > 0 })
            throw Unsupported("dialer-proxy", "Proxy chaining is unsupported.");
        if (fields.Text("interface-name") is { Length: > 0 })
            throw Unsupported("interface-name", "Binding to a specific network interface is unsupported.");
        if (fields.Number("routing-mark") is not (null or 0))
            throw Unsupported("routing-mark", "A nonzero routing mark is unsupported.");

        var extra = server.ProtoExtra;
        switch (server)
        {
            case HttpServer or SocksServer:
                server.Username = fields.Text("username");
                server.Password = fields.Text("password");
                if (server is HttpServer)
                {
                    ReadTls(fields, server, "sni");
                    extra.HttpHeaders = fields.Map("headers").HttpHeaders();
                }
                else
                {
                    if (fields.Flag("tls"))
                        throw Unsupported("tls", "SOCKS over TLS is unsupported.");
                    fields.Flag("skip-cert-verify");
                    extra.Uot = fields.Flag("udp-over-tcp");
                }
                break;
            case ShadowsocksServer ss:
                server = ReadShadowsocksOrShadowTls(fields, ss);
                break;
            case ShadowsocksRServer ssr:
                ssr.Password = fields.Required("password");
                ssr.EncryptMethod = fields.Required("cipher");
                ssr.Protocol = fields.Required("protocol");
                ssr.ProtocolParam = fields.Text("protocol-param");
                ssr.OBFS = fields.Required("obfs");
                ssr.OBFSParam = fields.Text("obfs-param");
                break;
            case VMessServer:
                server.Password = ReadUuid(fields, allowCustomId: true);
                extra.PacketEncoding = SubscriptionTransport.PacketEncoding(fields.Text("packet-encoding"),
                    fields.FlagOptional("packet-addr"), fields.FlagOptional("xudp"));
                if (server is VLESSServer)
                {
                    extra.Flow = fields.Text("flow");
                    extra.VlessEncryption = fields.Text("encryption");
                }
                else
                {
                    extra.AlterId = fields.Number("alterId") ?? 0;
                    extra.VmessSecurity = fields.Text("cipher") ?? "auto";
                    if (extra.AlterId < 0)
                        throw Invalid("alterId", "Expected a nonnegative VMess alter ID.");
                    if (fields.Flag("global-padding"))
                        throw Unsupported("global-padding", "VMess global padding is unsupported.");
                    if (fields.Flag("authenticated-length"))
                        throw Unsupported("authenticated-length", "VMess authenticated length is unsupported.");
                }
                ReadTls(fields, server, "servername");
                ReadTransport(fields, server);
                break;
            case TrojanServer:
                server.Password = fields.Required("password");
                ReadTls(fields, server, "sni", required: true, allowDisableTls: true);
                ReadTransport(fields, server);
                break;
            case Hysteria2Server:
                server.Password = fields.Required("password");
                ReadTls(fields, server, "sni", required: true);
                extra.UpMbps = Hysteria2Util.ReadMbps(fields.Text("up"), "up") ?? 0;
                extra.DownMbps = Hysteria2Util.ReadMbps(fields.Text("down"), "down") ?? 0;
                extra.Ports = fields.Text("ports");
                uint? minHopVal = null;
                uint? maxHopVal = null;
                var rawHopInterval = fields.Text("hop-interval");
                if (rawHopInterval is { Length: > 0 })
                {
                    var dash = rawHopInterval.IndexOf('-');
                    if (dash > 0)
                    {
                        if (!Hysteria2Util.TryParseHopSeconds(rawHopInterval[..dash], out var minVal) ||
                            !Hysteria2Util.TryParseHopSeconds(rawHopInterval[(dash + 1)..], out var maxVal) ||
                            maxVal < minVal)
                            throw Invalid("hop-interval", "Invalid hop interval range.");
                        minHopVal = minVal;
                        maxHopVal = maxVal;
                    }
                    else if (!Hysteria2Util.TryParseHopSeconds(rawHopInterval, out var singleHop))
                    {
                        throw Invalid("hop-interval", "Expected a positive hop interval.");
                    }
                    else
                    {
                        minHopVal = singleHop;
                    }
                }
                var hopIntervalMax = fields.Text("hop-interval-max");
                if (hopIntervalMax is { Length: > 0 })
                {
                    if (!Hysteria2Util.TryParseHopSeconds(hopIntervalMax, out var explicitMax) ||
                        (minHopVal.HasValue && explicitMax < minHopVal.Value))
                        throw Invalid("hop-interval-max", "Invalid maximum hop interval.");
                    maxHopVal = explicitMax;
                }
                if (extra.Ports is { Length: > 0 })
                {
                    if (maxHopVal.HasValue)
                    {
                        extra.HopInterval = (minHopVal ?? Math.Min(30u, maxHopVal.Value)).ToString(CultureInfo.InvariantCulture);
                        extra.HopIntervalMax = maxHopVal.Value.ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        extra.HopInterval = (minHopVal ?? 30u).ToString(CultureInfo.InvariantCulture);
                    }
                    if (server.Port == 0)
                        server.Port = ParseFirstPort(extra.Ports);
                }
                else if (maxHopVal.HasValue)
                {
                    throw Missing("ports", "Maximum hop interval requires a port hopping range.");
                }
                var bbrProfile = fields.Text("bbr-profile");
                if (bbrProfile is { Length: > 0 })
                {
                    var normalizedBbr = bbrProfile.Trim().ToLowerInvariant();
                    if (!Constants.Hysteria2BbrProfiles.Contains(normalizedBbr))
                        throw Invalid("bbr-profile", "Invalid BBR profile.");
                    extra.BbrProfile = normalizedBbr;
                }
                var realm = fields.Map("realm-opts");
                if (!realm.IsEmpty && realm.FlagOptional("enable") != false)
                    throw Unsupported("realm-opts", "Hysteria2 Realm is unsupported.");
                Hysteria2Util.ReadObfuscation(extra, fields.Text("obfs"), fields.Text("obfs-password"),
                    fields.Text("obfs-min-packet-size"), fields.Text("obfs-max-packet-size"));
                break;
            case TUICServer:
                server.Username = ReadUuid(fields);
                server.Password = fields.Required("password");
                var udpRelayMode = fields.Text("udp-relay-mode");
                if (udpRelayMode is not (null or "" or "native" or "quic"))
                    throw Invalid("udp-relay-mode", "Expected TUIC native or quic relay mode.");
                if (udpRelayMode is { Length: > 0 })
                    extra.TuicUdpRelayMode = udpRelayMode;
                if (fields.Flag("reduce-rtt"))
                    extra.TuicReduceRtt = true;
                if (fields.Flag("disable-sni"))
                    extra.TuicDisableSni = true;
                extra.TuicHeartbeatMs = fields.NonNegativeNumber("heartbeat-interval");
                extra.TuicUdpOverStream = fields.FlagOptional("udp-over-stream");
                var streamVersion = fields.Number("udp-over-stream-version");
                if (extra.TuicUdpOverStream == true)
                {
                    // Mihomo defaults to the legacy protocol when the YAML omits this option.
                    extra.TuicUdpOverStreamVersion = streamVersion switch
                    {
                        null or 0 or 1 => 1,
                        2 => 2,
                        _ => throw Unsupported("udp-over-stream-version", "Unsupported TUIC UDP over stream version.")
                    };
                }
                extra.CongestionControl = fields.Text("congestion-controller") ?? "cubic";
                ReadTls(fields, server, "sni", required: true);
                if (fields.Text("name-cert-verify") is { Length: > 0 } verifyName)
                {
                    var tlsName = server.Sni.IsNotEmpty() ? server.Sni : server.Address;
                    if (server.AllowInsecure == true || !verifyName.Equals(tlsName, StringComparison.OrdinalIgnoreCase))
                        throw Unsupported("name-cert-verify", "Cannot preserve a separate TUIC certificate verification name.");
                }
                if (server.Alpn.Length == 0)
                    server.Alpn = "h3";
                break;
            case AnyTLSServer:
                server.Password = fields.Required("password");
                ReadTls(fields, server, "sni", required: true);
                extra.AnyTlsIdleSessionCheckIntervalSeconds = AnyTLSUtil.ParseSeconds(fields.Text("idle-session-check-interval"), "idle-session-check-interval");
                extra.AnyTlsIdleSessionTimeoutSeconds = AnyTLSUtil.ParseSeconds(fields.Text("idle-session-timeout"), "idle-session-timeout");
                extra.AnyTlsMinIdleSession = fields.NonNegativeNumber("min-idle-session");
                break;
            case NaiveServer:
                server.Username = fields.Text("username");
                server.Password = fields.Required("password");
                ReadTls(fields, server, "sni", required: true);
                extra.NaiveQuic = fields.Flag("quic");
                extra.CongestionControl = fields.Text("quic-congestion-control");
                extra.InsecureConcurrency = fields.NonNegativeNumber("insecure-concurrency");
                extra.Uot = fields.Flag("udp-over-tcp");
                break;
            case MASQUEServer:
                server.Username = fields.Text("username");
                server.Password = fields.Text("password") ?? string.Empty;
                ReadTls(fields, server, "sni", required: true);
                extra.MasquePath = fields.Text("path");
                var masqueHeaders = fields.Map("headers").HttpHeaders();
                if (masqueHeaders.Length > 0)
                    extra.MasqueHeaders = masqueHeaders;
                break;
            case TrustTunnelServer:
                ReadTrustTunnel(fields, server);
                break;
            case MieruServer:
                ReadMieru(fields, server);
                break;
            case ShadowQUICServer:
                ReadShadowQuic(fields, server);
                break;
            case WireGuardServer wg:
                server = ReadWireGuardOrAmneziaWg(fields, wg);
                break;
            case SSHServer:
                ReadSsh(fields, server);
                break;
        }

        // Some readers substitute the node (e.g. SS with a ShadowTLS plugin).
        server.ProtoExtra.Udp = fields.FlagOptional("udp");
        server.ProtoExtra.TcpFastOpen = fields.FlagOptional("tfo");
        server.ProtoExtra.MultiPathTcp = fields.FlagOptional("mptcp");

        if (string.IsNullOrWhiteSpace(server.Address) || server.Port is < 1 or > ushort.MaxValue ||
            Uri.CheckHostName(server.Address) == UriHostNameType.Unknown)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "server/port", "Invalid endpoint.");

        fields.EnsureEmpty();
        return server;
    }

    private static void ReadTls(Fields fields, Server server, string nameKey, bool required = false, bool allowDisableTls = false)
    {
        var tlsFlag = fields.FlagOptional("tls");
        var enabled = allowDisableTls && tlsFlag == false ? false : (tlsFlag == true || required);
        var altKey = nameKey == "sni" ? "servername" : "sni";
        var primarySni = fields.Text(nameKey);
        var altSni = fields.Text(altKey);
        if (primarySni is { Length: > 0 } && altSni is { Length: > 0 } && !string.Equals(primarySni, altSni, StringComparison.OrdinalIgnoreCase))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "sni", "Conflicting SNI and servername values.");
        server.Sni = primarySni is { Length: > 0 } ? primarySni : altSni;
        server.AllowInsecure = fields.Flag("skip-cert-verify");
        server.Alpn = string.Join(",", fields.ListOrScalar("alpn"));
        server.Fingerprint = fields.Text("client-fingerprint");
        server.CertSha = fields.Text("fingerprint");
        server.Cert = fields.Text("certificate");
        var ech = fields.Map("ech-opts");
        if (!ech.IsEmpty)
        {
            var echEnabled = ech.Flag("enable");
            var echConfig = ech.Text("config");
            var queryName = ech.Text("query-server-name");
            ech.EnsureEmpty();
            if (echEnabled)
            {
                if (!string.IsNullOrWhiteSpace(echConfig))
                    server.EchConfigList = echConfig.Trim();
                else
                {
                    server.EchEnabled = true;
                    server.EchQueryServerName = queryName?.Trim();
                }
            }
        }
        var reality = fields.Map("reality-opts");
        if (!reality.IsEmpty)
        {
            if (!enabled || server is not (VMessServer or TrojanServer))
                throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "reality-opts", "REALITY requires TLS and a compatible node type.");
            server.PublicKey = reality.Required("public-key");
            server.ShortId = reality.Text("short-id");
            server.SpiderX = reality.Text("spider-x");
            server.ProtoExtra.RealitySupportX25519Mlkem768 = reality.FlagOptional("support-x25519mlkem768");
            reality.EnsureEmpty();
            server.StreamSecurity = "reality";
        }
        else
            server.StreamSecurity = enabled ? "tls" : "none";
    }

    private static void ReadTransport(Fields fields, Server server)
    {
        server.Network = fields.Text("network")?.Trim().ToLowerInvariant() switch
        {
            null or "" or "raw" => "tcp",
            "websocket" => "ws",
            "splithttp" => "xhttp",
            var network => network
        };
        switch (server.Network)
        {
            case "" or "tcp":
                break;
            case "http" when server is VMessServer:
                // Clash "http" is TCP camouflage. In share URIs, type=http means HTTP/2.
                server.Network = nameof(ETransport.tcp);
                server.HeaderType = Constants.TcpHeaderHttp;
                var http = fields.Map("http-opts");
                server.ProtoExtra.TcpHttpMethod = http.Text("method");
                var paths = http.ListOrScalar("path");
                if (paths.Any(path => string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl)))
                    throw Invalid("http-opts.path", "Expected nonempty HTTP paths without control characters.");
                server.Path = paths.FirstOrDefault() ?? "/";
                if (paths.Length > 1)
                    server.ProtoExtra.TcpHttpExtraPaths = string.Join("\n", paths.Skip(1));
                http.Map("headers").ReadTcpHttpHeaders(server);
                http.EnsureEmpty();
                ServerUtilBase.PreserveTcpHttpServerName(server);
                break;
            case "ws" or "httpupgrade":
                var ws = fields.Map("ws-opts");
                ws.Map("headers").ReadWebSocketHeaders(server);
                server.Path = ws.Text("path") ?? "/";
                if (ws.Flag("v2ray-http-upgrade"))
                    server.Network = "httpupgrade";
                server.ProtoExtra.WsUpgradeFastOpen = ws.FlagOptional("v2ray-http-upgrade-fast-open");
                SubscriptionTransport.ReadClashEarlyData(server, ws.Number("max-early-data"), ws.Text("early-data-header-name"));
                ws.EnsureEmpty();
                break;
            case "grpc":
                var grpc = fields.Map("grpc-opts");
                server.Path = grpc.Text("grpc-service-name");
                server.ProtoExtra.GrpcUserAgent = grpc.Text("grpc-user-agent");
                grpc.EnsureEmpty();
                break;
            case "h2":
                var h2 = fields.Map("h2-opts");
                server.RequestHost = string.Join(",", h2.ListOrScalar("host"));
                server.Path = h2.Text("path");
                h2.EnsureEmpty();
                break;
            case "xhttp" when server is VMessServer or TrojanServer:
                var xhttp = fields.Map("xhttp-opts");
                server.RequestHost = xhttp.Text("host");
                // Mihomo's XHTTP request Host is independent from the TLS server name.
                if (server.StreamSecurity is "tls" or "reality" && server.Sni.IsNullOrEmpty() && server.RequestHost.IsNotEmpty())
                    server.Sni = server.Address;
                server.Path = xhttp.Text("path");
                server.HeaderType = xhttp.Text("mode") ?? "auto";
                if (!Constants.XhttpMode.Contains(server.HeaderType))
                    throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "xhttp-opts.mode", "Invalid XHTTP mode.");
                var extraNode = xhttp.TakeNode("extra");
                if (extraNode is YamlScalarNode scalarExtra)
                    server.Extra = scalarExtra.Value;
                else if (extraNode is YamlMappingNode mappingExtra)
                    server.Extra = YamlToJsonNode(mappingExtra)?.ToJsonString(ExtraJsonOptions);
                else if (extraNode != null)
                    throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "xhttp-opts.extra", "Expected a JSON object or YAML mapping.");
                if (!xhttp.IsEmpty)
                    ReadNativeXhttp(xhttp, server);
                xhttp.EnsureEmpty();
                break;
            case "mkcp" or "kcp" when server.ConfigType == EConfigType.VMess:
                server.Network = nameof(ETransport.kcp);
                var mkcp = fields.Map("mkcp-opts");
                if (mkcp.IsEmpty)
                    mkcp = fields.Map("kcp-opts");
                server.Path = mkcp.Text("seed");
                server.HeaderType = mkcp.Text("header") ?? Constants.None;
                if (!mkcp.IsEmpty)
                    server.ProtoExtra.Kcp = new NodeKcpOptions
                    {
                        Mtu = mkcp.Number("mtu"),
                        Tti = mkcp.Number("tti"),
                        UplinkCapacity = mkcp.Number("uplink-capacity"),
                        DownlinkCapacity = mkcp.Number("downlink-capacity"),
                        Congestion = mkcp.FlagOptional("congestion"),
                        ReadBufferSize = mkcp.Number("read-buffer"),
                        WriteBufferSize = mkcp.Number("write-buffer")
                    };
                mkcp.EnsureEmpty();
                break;
            case "quic":
                var quic = fields.Map("quic-opts");
                quic.EnsureEmpty();
                break;
            default:
                throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "network", "Unsupported transport for this protocol.");
        }
    }

    private static void ReadNativeXhttp(Fields fields, Server server)
    {
        var options = new JsonObject();
        var headers = fields.Map("headers");
        if (!headers.IsEmpty)
            options["headers"] = headers.XhttpHeaders();
        if (fields.FlagOptional("no-grpc-header") is { } noGrpc)
            options["noGRPCHeader"] = noGrpc;
        if (fields.Text("x-padding-bytes") is { } padding)
            options["xPaddingBytes"] = XhttpOptions.Range(padding, "x-padding-bytes");
        var reuse = fields.Map("reuse-settings");
        if (!reuse.IsEmpty)
        {
            var xmux = new JsonObject();
            foreach (var (native, json) in XhttpOptions.ReuseRanges)
                if (reuse.Text(native) is { } range)
                    xmux[json] = XhttpOptions.Range(range, native);
            if (reuse.Number("h-keep-alive-period") is { } period)
                xmux["hKeepAlivePeriod"] = period;
            reuse.EnsureEmpty();
            options["xmux"] = xmux;
        }
        if (options.Count == 0) return;
        var extra = string.IsNullOrWhiteSpace(server.Extra) ? new JsonObject() :
            JsonNode.Parse(server.Extra) as JsonObject ?? throw Invalid("xhttp-opts.extra", "Expected an XHTTP object.");
        XhttpOptions.Merge(extra, options);
        server.Extra = extra.ToJsonString(ExtraJsonOptions);
        server.ProtoExtra.PreferMihomoXhttp = server is VLESSServer;
    }

    private static void ReadShadowsocks(Fields fields, Server server)
    {
        var extra = server.ProtoExtra;
        extra.SsMethod = fields.Required("cipher");
        if (!ShadowsocksUtil.IsSupportedCipher(extra.SsMethod))
            throw Unsupported("cipher", "Unsupported Shadowsocks cipher.");
        server.Password = fields.Text("password");
        if (server.Password == null || server.Password.Length == 0 && extra.SsMethod is not ("none" or "plain"))
            throw Missing("password", "Missing Shadowsocks password.");
        extra.Uot = fields.Flag("udp-over-tcp");
        var uotVersion = fields.Number("udp-over-tcp-version");
        if (extra.Uot == true && uotVersion != 2)
            throw Unsupported("udp-over-tcp-version", "Shadowsocks UDP over TCP requires version 2.");

        var plugin = fields.Text("plugin");
        var options = fields.Map("plugin-opts");
        var host = options.Text("host");
        if (host != null && (host.Contains(';') || host.Any(char.IsControl)))
            throw Invalid("plugin-opts.host", "Invalid delimiter or control character in plugin host.");
        switch (plugin)
        {
            case null or "":
                if (host is { Length: > 0 })
                    throw Missing("plugin", "Plugin host supplied without a plugin.");
                break;
            case "obfs" or "obfs-local" or "simple-obfs":
                extra.SsPlugin = "obfs-local";
                var mode = options.Text("mode") ?? "http";
                if (mode is not ("http" or "tls"))
                    throw Unsupported("plugin-opts.mode", "Expected HTTP or TLS for obfs.");
                extra.SsPluginOptions = host is { Length: > 0 } ? $"obfs={mode};obfs-host={host}" : $"obfs={mode}";
                break;
            case "v2ray-plugin":
                var pluginMode = options.Text("mode") ?? "websocket";
                if (pluginMode is not ("websocket" or "quic"))
                    throw Unsupported("plugin-opts.mode", "Expected WebSocket or QUIC for v2ray-plugin.");
                extra.SsPlugin = "v2ray-plugin";
                var headers = options.Map("headers");
                if (!headers.IsEmpty)
                {
                    if (pluginMode != "websocket")
                        throw Unsupported("plugin-opts.headers", "Shadowsocks plugin headers require WebSocket.");
                    // Preserve headers.Host separately. Mihomo uses it to override the handshake host.
                    headers.ValidateWebSocketHeaders("plugin-opts.headers");
                    extra.SsPluginHeaders = headers.HttpHeaders();
                    host ??= "bing.com";
                }
                // Header-bearing profiles follow Mihomo defaults. Keep older imports unchanged.
                var mux = options.FlagOptional("mux") ?? !headers.IsEmpty;
                var args = new List<string> { $"mode={pluginMode}", mux ? "mux=1" : "mux=0" };
                if (host is { Length: > 0 })
                    args.Add($"host={host}");
                if (options.Text("path") is { Length: > 0 } path)
                {
                    if (path.Contains(';') || path.Any(char.IsControl))
                        throw Invalid("plugin-opts.path", "Invalid delimiter or control character in plugin path.");
                    args.Add($"path={ShadowsocksUtil.EncodePluginPath(path)}");
                }
                if (options.Flag("tls"))
                    args.Add("tls");
                extra.SsPluginOptions = string.Join(";", args);
                server.Network = pluginMode == "quic" ? nameof(ETransport.quic) : nameof(ETransport.ws);
                server.AllowInsecure = options.Flag("skip-cert-verify");
                break;
            default:
                throw Unsupported("plugin", "Unsupported Shadowsocks plugin.");
        }
        options.EnsureEmpty();
    }

    private static Server ReadShadowsocksOrShadowTls(Fields fields, ShadowsocksServer ss)
    {
        var plugin = fields.PeekText("plugin");
        if (!string.Equals(plugin, "shadow-tls", StringComparison.OrdinalIgnoreCase))
        {
            ReadShadowsocks(fields, ss);
            return ss;
        }

        fields.Text("plugin");
        var stls = new ShadowTLSServer
        {
            Remarks = ss.Remarks,
            Address = ss.Address,
            Port = ss.Port,
            Password = fields.Text("password") ?? string.Empty
        };
        var extra = stls.ProtoExtra;
        extra.SsMethod = fields.Required("cipher");
        if (!ShadowsocksUtil.IsSupportedCipher(extra.SsMethod))
            throw Unsupported("cipher", "Unsupported ShadowTLS inner cipher.");
        if (!ServerValidator.IsValidShadowsocksPassword(extra.SsMethod, stls.Password))
            throw Invalid("password", "Invalid ShadowTLS inner password for the selected cipher.");

        extra.Uot = fields.FlagOptional("udp-over-tcp") ?? fields.FlagOptional("uot");
        var uotVersion = fields.Number("udp-over-tcp-version");
        if (uotVersion is not (null or 2))
            throw Unsupported("udp-over-tcp-version", "ShadowTLS UDP over TCP requires version 2.");

        var hasTopSkipCertVerify = fields.PeekText("skip-cert-verify") != null;
        var opts = fields.Map("plugin-opts");
        var versionText = opts.Text("version");
        var version = 3;
        if (versionText is { Length: > 0 } &&
            (!int.TryParse(versionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out version) || version is not (1 or 2 or 3)))
        {
            throw Unsupported("plugin-opts.version", "Expected ShadowTLS version 1, 2 or 3.");
        }
        extra.ShadowTlsVersion = version;
        extra.ShadowTlsPassword = opts.Text("password");
        if (version >= 2 && string.IsNullOrEmpty(extra.ShadowTlsPassword))
            throw Missing("plugin-opts.password", "Missing ShadowTLS plugin password.");

        var pluginHost = opts.Text("host");
        var pluginAlpn = opts.ListOrScalar("alpn");
        var pluginSkipCertVerify = opts.FlagOptional("skip-cert-verify");
        var pluginFp = opts.Text("client-fingerprint");
        opts.EnsureEmpty();

        ReadTls(fields, stls, "servername", required: true);
        if (string.IsNullOrEmpty(stls.Sni) && pluginHost is { Length: > 0 })
            stls.Sni = pluginHost;
        if (string.IsNullOrEmpty(stls.Alpn) && pluginAlpn.Length > 0)
            stls.Alpn = string.Join(",", pluginAlpn);
        if (!hasTopSkipCertVerify && pluginSkipCertVerify.HasValue)
            stls.AllowInsecure = pluginSkipCertVerify.Value;
        if (string.IsNullOrEmpty(stls.Fingerprint) && pluginFp is { Length: > 0 })
            stls.Fingerprint = pluginFp;

        return stls;
    }

    private static void ReadSsh(Fields fields, Server server)
    {
        var extra = server.ProtoExtra;
        server.Username = fields.Required("username");
        server.Password = fields.Text("password") ?? string.Empty;
        var privateKey = fields.Text("private-key");
        if (privateKey is { Length: > 0 })
        {
            if (!ServerValidator.IsValidSshPrivateKey(privateKey))
                throw Invalid("private-key", "Expected an inline SSH private key.");
            extra.SshPrivateKey = ServerValidator.NormalizeSshPrivateKey(privateKey);
        }
        extra.SshPrivateKeyPassphrase = fields.Text("private-key-passphrase");
        if (string.IsNullOrEmpty(server.Password) && string.IsNullOrEmpty(extra.SshPrivateKey))
            throw Missing("password/private-key", "SSH requires a password or an inline private key.");

        var hostKeys = fields.ListOrScalar("host-key");
        if (hostKeys.Length > 0)
            extra.SshHostKey = string.Join("\n", hostKeys);
        var hostKeyAlgos = fields.ListOrScalar("host-key-algorithms");
        if (hostKeyAlgos.Length > 0)
            extra.SshHostKeyAlgorithms = string.Join(",", hostKeyAlgos);
        var clientVersion = fields.Text("client-version");
        if (clientVersion is { Length: > 0 })
            extra.SshClientVersion = clientVersion.Trim();
    }

    private static void ReadTrustTunnel(Fields fields, Server server)
    {
        var extra = server.ProtoExtra;
        server.Username = fields.Text("username") ?? string.Empty;
        server.Password = fields.Text("password") ?? string.Empty;
        extra.TrustTunnelNameCertVerify = fields.Text("name-cert-verify");
        extra.TrustTunnelHealthCheck = fields.FlagOptional("health-check");
        extra.TrustTunnelQuic = fields.FlagOptional("quic");
        extra.CongestionControl = fields.Text("congestion-controller")?.Trim().ToLowerInvariant();
        extra.BbrProfile = fields.Text("bbr-profile")?.Trim().ToLowerInvariant();
        extra.TrustTunnelMaxConnections = fields.Number("max-connections");
        extra.TrustTunnelMinStreams = fields.Number("min-streams");
        extra.TrustTunnelMaxStreams = fields.Number("max-streams");
        ReadTls(fields, server, "sni", required: true);
    }

    private static void ReadMieru(Fields fields, Server server)
    {
        var extra = server.ProtoExtra;
        server.Username = fields.Required("username");
        server.Password = fields.Required("password");
        var transport = fields.Required("transport").Trim().ToUpperInvariant();
        if (transport is not ("TCP" or "UDP"))
            throw Invalid("transport", "Mieru requires TCP or UDP transport.");
        extra.MieruTransport = transport;

        var port = fields.Number("port");
        var portRange = fields.Text("port-range");
        if (port.HasValue && portRange is { Length: > 0 })
            throw Invalid("port-range", "Mieru cannot specify both port and port-range.");

        if (portRange is { Length: > 0 })
        {
            if (!ServerValidator.IsValidSinglePortRange(portRange, out var startPort, out var endPort))
                throw Invalid("port-range", "Mieru requires a single valid port range.");
            extra.MieruPortRange = $"{startPort.ToString(CultureInfo.InvariantCulture)}-{endPort.ToString(CultureInfo.InvariantCulture)}";
            server.Port = startPort;
        }
        else
        {
            server.Port = port ?? 0;
        }

        var mux = fields.Text("multiplexing");
        if (mux is { Length: > 0 })
            extra.MieruMultiplexing = mux.Trim().ToUpperInvariant();

        var handshake = fields.Text("handshake-mode");
        if (handshake is { Length: > 0 })
            extra.MieruHandshakeMode = handshake.Trim().ToUpperInvariant();

        var trafficPattern = fields.Text("traffic-pattern");
        if (trafficPattern is { Length: > 0 })
            extra.MieruTrafficPattern = trafficPattern.Trim();
    }

    private static void ReadShadowQuic(Fields fields, Server server)
    {
        var extra = server.ProtoExtra;
        server.Username = fields.Required("username");
        server.Password = fields.Required("password");
        var sni = fields.Text("sni");
        var serverName = fields.Text("servername");
        if (sni is { Length: > 0 } && serverName is { Length: > 0 } && !string.Equals(sni, serverName, StringComparison.OrdinalIgnoreCase))
            throw Invalid("sni", "Conflicting SNI and servername values.");
        server.Sni = sni is { Length: > 0 } ? sni : serverName;
        var alpn = fields.ListOrScalar("alpn");
        if (alpn.Length > 0)
            server.Alpn = string.Join(",", alpn);
        var versions = fields.ListOrScalar("quic-versions");
        if (versions.Length > 0)
            extra.ShadowQuicVersions = string.Join(",", versions.Select(v => v.Trim().ToLowerInvariant()));
        extra.ShadowQuicUdpOverStream = fields.FlagOptional("udp-over-stream");
        extra.ShadowQuicZeroRtt = fields.FlagOptional("zero-rtt");
        extra.ShadowQuicKeepAliveInterval = fields.Number("keep-alive-interval");
        extra.CongestionControl = fields.Text("congestion-controller")?.Trim().ToLowerInvariant();
        extra.BbrProfile = fields.Text("bbr-profile")?.Trim().ToLowerInvariant();
        if (fields.Text("up") is { Length: > 0 } upRaw)
            extra.UpMbps = Hysteria2Util.ReadMbps(upRaw, "up");
        if (fields.Text("down") is { Length: > 0 } downRaw)
            extra.DownMbps = Hysteria2Util.ReadMbps(downRaw, "down");
        extra.ShadowQuicCwnd = fields.Number("cwnd");
        extra.ShadowQuicMaxDatagramFrameSize = fields.Number("max-datagram-frame-size");
        extra.ShadowQuicMaxOpenStreams = fields.Number("max-open-streams");
        extra.ShadowQuicRecvWindowConn = fields.Number("recv-window-conn");
        extra.ShadowQuicRecvWindow = fields.Number("recv-window");
        extra.ShadowQuicDisableMtuDiscovery = fields.FlagOptional("disable-mtu-discovery");
    }

    private static Server ReadWireGuardOrAmneziaWg(Fields fields, WireGuardServer server)
    {
        var extra = server.ProtoExtra;
        server.Address = fields.Text("server")?.Trim() ?? string.Empty;
        server.Port = fields.Number("port") ?? 0;

        Fields? peer = null;
        if (fields.TakeNode("peers") is { } peersNode)
        {
            if (peersNode is not YamlSequenceNode seq || seq.Children.Count != 1)
                throw Unsupported("peers", "Only a single WireGuard peer is supported.");
            peer = new Fields(seq.Children[0], "peers");
            if (peer.Text("server")?.Trim() is { Length: > 0 } host)
            {
                if (server.Address.Length != 0 && !server.Address.Equals(host, StringComparison.OrdinalIgnoreCase))
                    throw Invalid("server", "Conflicting WireGuard peer addresses.");
                server.Address = host;
            }
            if (peer.Number("port") is { } port)
            {
                if (server.Port != 0 && server.Port != port)
                    throw Invalid("port", "Conflicting WireGuard peer ports.");
                server.Port = port;
            }
        }

        var ipv4 = fields.Text("ip");
        var ipv6 = fields.Text("ipv6");
        if (ipv4 == null && ipv6 == null)
            throw Missing("ip/ipv6", "WireGuard requires an interface address.");
        if (ipv4 != null && !IsInterfaceAddress(ipv4, AddressFamily.InterNetwork, 32))
            throw Invalid("ip", "Invalid WireGuard IPv4 interface address.");
        if (ipv6 != null && !IsInterfaceAddress(ipv6, AddressFamily.InterNetworkV6, 128))
            throw Invalid("ipv6", "Invalid WireGuard IPv6 interface address.");
        static string? SingleValue(string key, string? first, string? second)
        {
            if (first != null && second != null && first != second)
                throw Invalid(key, "Conflicting WireGuard options.");
            return first ?? second;
        }
        static string? Allowed(YamlNode? node) => node switch
        {
            null => null,
            YamlSequenceNode list => string.Join(",", list.Select(Fields.Scalar)),
            _ => Fields.Scalar(node)
        };
        extra.WgAllowedIPs = SingleValue("allowed-ips", Allowed(fields.TakeNode("allowed-ips")), Allowed(peer?.TakeNode("allowed-ips")));
        if (peer != null && extra.WgAllowedIPs == null)
            throw Missing("peers.allowed-ips", "An explicit WireGuard peer requires allowed IPs.");
        extra.WgPersistentKeepalive = fields.Number("persistent-keepalive") ?? peer?.Number("persistent-keepalive");
        var dns = fields.ListOrScalar("dns");
        if (fields.Flag("remote-dns-resolve"))
        {
            if (dns.Length == 0)
                throw Missing("dns", "Remote WireGuard resolution requires a DNS server.");
            extra.WgDns = string.Join(",", dns);
        }

        extra.WgInterfaceAddress = ipv4 == null || ipv6 == null ? ipv4 ?? ipv6 : $"{ipv4},{ipv6}";
        server.Password = fields.Required("private-key");
        extra.WgPublicKey = SingleValue("public-key", fields.Text("public-key"), peer?.Text("public-key"));
        if (string.IsNullOrWhiteSpace(extra.WgPublicKey))
            throw Missing("public-key", "Missing WireGuard peer public key.");
        extra.WgPresharedKey = SingleValue("pre-shared-key", fields.Text("pre-shared-key"), peer?.Text("pre-shared-key"));
        extra.WgMtu = fields.Number("mtu");
        var reservedNode = peer?.TakeNode("reserved") ?? fields.TakeNode("reserved");
        if (reservedNode is YamlSequenceNode reservedSeq)
        {
            var reserved = reservedSeq.Select(Fields.Scalar).ToArray();
            if (reserved.Length != 3 || reserved.Any(value => !byte.TryParse(value, out _)))
                throw Invalid("reserved", "Expected exactly three WireGuard reserved bytes.");
            extra.WgReserved = string.Join(",", reserved);
        }
        else if (reservedNode is YamlScalarNode { Value: { Length: > 0 } scalarReserved })
        {
            if (!ServerValidator.TryNormalizeWireGuardReserved(scalarReserved, out var normalized))
                throw Invalid("reserved", "Invalid WireGuard reserved bytes.");
            extra.WgReserved = normalized;
        }
        else if (reservedNode != null)
            throw Invalid("reserved", "Expected a WireGuard reserved scalar or sequence.");

        var awg = fields.Map("amnezia-wg-option");
        peer?.EnsureEmpty();
        if (awg.IsEmpty)
            return server;

        extra.AwgVersion = awg.Number("version");
        extra.AwgJc = awg.Number("jc");
        extra.AwgJmin = awg.Number("jmin");
        extra.AwgJmax = awg.Number("jmax");
        extra.AwgS1 = awg.Number("s1");
        extra.AwgS2 = awg.Number("s2");
        extra.AwgS3 = awg.Number("s3");
        extra.AwgS4 = awg.Number("s4");
        extra.AwgH1 = awg.Text("h1");
        extra.AwgH2 = awg.Text("h2");
        extra.AwgH3 = awg.Text("h3");
        extra.AwgH4 = awg.Text("h4");
        extra.AwgI1 = awg.Text("i1");
        extra.AwgI2 = awg.Text("i2");
        extra.AwgI3 = awg.Text("i3");
        extra.AwgI4 = awg.Text("i4");
        extra.AwgI5 = awg.Text("i5");
        extra.AwgHeaderProtectionKey = awg.Text("header-protection-key");
        extra.AwgContentPaddingAddition = awg.Text("content-padding-addition");
        extra.AwgRekeyAfterTime = awg.Text("rekey-after-time");
        extra.AwgRekeyTimeout = awg.Text("rekey-timeout");
        extra.AwgRejectAfterTime = awg.Text("reject-after-time");
        extra.AwgKeepaliveTimeout = awg.Text("keepalive-timeout");
        extra.AwgMaxHandshakeAttempts = awg.Text("max-handshake-attempts");
        extra.AwgRandomTrailers = awg.FlagOptional("random-trailers");
        extra.AwgDisableCookies = awg.FlagOptional("disable-cookies");
        awg.EnsureEmpty();
        WireGuardConfig.ResolveAwgVersion(extra);

        return new AmneziaWGServer
        {
            Remarks = server.Remarks,
            Address = server.Address,
            Port = server.Port,
            Password = server.Password,
            ProtoExtra = extra
        };
    }

    private static int ParseFirstPort(string ports)
    {
        var first = ports.Split([',', '-', ':'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return int.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= ushort.MaxValue
            ? port
            : throw Invalid("ports", "Invalid initial port for Hysteria2 port hopping.");
    }

    private static JsonNode? YamlToJsonNode(YamlNode node, HashSet<YamlNode>? path = null)
    {
        if (node is YamlScalarNode scalar)
            return scalar switch
            {
                { Value: null } => null,
                { Style: ScalarStyle.Plain } when bool.TryParse(scalar.Value, out var b) => JsonValue.Create(b),
                { Style: ScalarStyle.Plain } when long.TryParse(scalar.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => JsonValue.Create(l),
                { Style: ScalarStyle.Plain } when double.TryParse(scalar.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => JsonValue.Create(d),
                _ => JsonValue.Create(scalar.Value)
            };

        // Reusing an anchor in sibling branches is valid. Only a reference to an
        // active ancestor would make the JSON representation recursive.
        path ??= new(ReferenceEqualityComparer.Instance);
        if (!path.Add(node))
            throw Invalid("xhttp-opts.extra", "Circular YAML reference in XHTTP extra.");
        if (path.Count > 64) // JsonDocument's default maximum depth for server.Extra.
            throw Invalid("xhttp-opts.extra", "XHTTP extra exceeds the JSON nesting limit.");

        JsonNode result = node switch
        {
            YamlMappingNode mapping => new JsonObject(Fields.JsonEntries(mapping).Select(pair =>
                new KeyValuePair<string, JsonNode?>(pair.Key, YamlToJsonNode(pair.Value, path)))),
            YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(child => YamlToJsonNode(child, path)).ToArray()),
            _ => throw Invalid("xhttp-opts.extra", "Unsupported YAML value in XHTTP extra.")
        };
        path.Remove(node);
        return result;
    }

    private static bool IsInterfaceAddress(string value, AddressFamily family, int maxPrefix)
    {
        var parts = value.Split('/', 2);
        return IPAddress.TryParse(parts[0], out var address) && address.AddressFamily == family &&
            (parts.Length == 1 || int.TryParse(parts[1], out var prefix) && prefix >= 0 && prefix <= maxPrefix);
    }

    private static string ReadUuid(Fields fields, bool allowCustomId = false)
    {
        var value = fields.Required("uuid");
        if (Guid.TryParse(value, out var id) && (allowCustomId || id != Guid.Empty))
            return id.ToString();
        if (allowCustomId)
            return value;
        throw Invalid("uuid", "Expected a nonempty TUIC UUID.");
    }

    private static YamlNode? GetRootField(YamlMappingNode root, string key)
    {
        if (root.Children.TryGetValue(new YamlScalarNode(key), out var node))
            return node;
        return root.Children.ContainsKey(new YamlScalarNode("<<")) ? new Fields(root, "root").TakeNode(key) : null;
    }

    private static bool IsYamlNull(YamlNode node) =>
        node is YamlScalarNode scalar && (scalar.Tag.IsEmpty
            ? scalar.Style == ScalarStyle.Plain && scalar.Value is null or "" or "~" or "null" or "Null" or "NULL"
            : scalar.Tag.Value == "tag:yaml.org,2002:null");

    private sealed class Fields
    {
        private readonly string _context;
        private readonly Dictionary<string, YamlNode> _nodes;

        internal Fields(YamlNode? node, string context = "option")
        {
            _context = context;
            _nodes = node switch
            {
                null => [],
                YamlMappingNode mapping => ReadMap(mapping),
                _ => throw Invalid(context, "Expected a YAML mapping.")
            };
        }

        private Dictionary<string, YamlNode> ReadMap(YamlMappingNode mapping,
            Dictionary<YamlMappingNode, Dictionary<string, YamlNode>?>? aliases = null)
        {
            // Mihomo matches option names case-insensitively and treats '_' as '-'.
            // Provider names and arbitrary keys in XHTTP extra are not option names.
            var verbatim = _context is "xhttp-opts.extra" or "provider names";
            var nodes = new Dictionary<string, YamlNode>(verbatim ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            YamlNode? merge = null;
            foreach (var (key, value) in mapping.Children)
            {
                if (key is YamlScalarNode { Value: "<<", Style: ScalarStyle.Plain })
                {
                    merge = value;
                    continue;
                }
                var name = Scalar(key);
                if (!verbatim && _context is not ("headers" or "root"))
                    name = name.Replace('_', '-');
                if (_context == "option")
                {
                    if (name.Equals("alter-id", StringComparison.OrdinalIgnoreCase)) name = "alterId";
                    if (name.Equals("packetEncoding", StringComparison.OrdinalIgnoreCase)) name = "packet-encoding";
                }
                if (!nodes.TryAdd(name, value) && (_context == "headers" || value is not YamlScalarNode scalar || !scalar.Equals(nodes[name])))
                    throw Invalid(_context, "Conflicting aliases for a YAML field.");
            }

            if (merge == null)
                return nodes;

            // Explicit fields win, then the first map in a merge sequence. YamlDotNet
            // resolves anchors to shared nodes, so track each source by reference.
            aliases ??= new(ReferenceEqualityComparer.Instance);
            aliases[mapping] = null;
            IEnumerable<YamlNode> sources = merge is YamlSequenceNode sequence ? sequence.Children : [merge];
            foreach (var source in sources)
            {
                if (source is not YamlMappingNode parent)
                    throw Invalid("<<", "A YAML merge source must be a mapping.");
                if (!aliases.TryGetValue(parent, out var inherited))
                    aliases[parent] = inherited = ReadMap(parent, aliases);
                if (inherited == null)
                    throw Invalid("<<", "Circular YAML merge.");
                foreach (var pair in inherited)
                    nodes.TryAdd(pair.Key, pair.Value);
            }
            aliases[mapping] = nodes;
            return nodes;
        }

        internal static IEnumerable<KeyValuePair<string, YamlNode>> JsonEntries(YamlMappingNode mapping) =>
            new Fields(mapping, "xhttp-opts.extra")._nodes;

        internal static IEnumerable<YamlNode> ProviderEntries(YamlMappingNode mapping) =>
            new Fields(mapping, "provider names")._nodes.Values;

        internal bool IsEmpty => _nodes.Count == 0;
        internal void EnsureEmpty()
        {
            if (!IsEmpty)
                throw Unsupported(_context, "YAML mapping contains unsupported fields.");
        }

        internal string? PeekText(string key) => _nodes.TryGetValue(key, out var node) ? Scalar(node, key) : null;
        internal string? Text(string key) => Take(key) is { } node ? Scalar(node, key) : null;
        internal string Required(string key) =>
            Text(key) is { } value && !string.IsNullOrWhiteSpace(value) ? value :
                throw Missing(key, "Required YAML field is missing or empty.");
        internal Fields Map(string key) => new(Take(key), key);
        internal YamlNode? TakeNode(string key) => Take(key);
        internal string[] List(string key) => Take(key) switch
        {
            null => [],
            YamlSequenceNode sequence => sequence.Select(node => Scalar(node, key)).ToArray(),
            _ => throw Invalid(key, "Expected a YAML sequence.")
        };

        internal string[] ListOrScalar(string key) => Take(key) switch
        {
            null => [],
            YamlSequenceNode sequence => sequence.Select(node => Scalar(node, key)).ToArray(),
            YamlScalarNode { Value: { } value } => string.IsNullOrWhiteSpace(value) ? [] : [value],
            _ => throw Invalid(key, "Expected a YAML sequence or scalar.")
        };

        internal bool? FlagOptional(string key) => Text(key) switch
        {
            null => null,
            "1" => true,
            "0" => false,
            var text when bool.TryParse(text, out var value) => value,
            _ => throw Invalid(key, "Expected true, false, 1 or 0.")
        };

        internal bool Flag(string key) => FlagOptional(key) ?? false;

        internal int? Number(string key) => Text(key) is { } text
            ? int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value :
                throw Invalid(key, "Expected a YAML integer.")
            : null;

        internal int? NonNegativeNumber(string key)
        {
            var value = Number(key);
            return value is < 0 ? throw Invalid(key, "Expected a nonnegative integer.") : value;
        }

        internal void ValidateWebSocketHeaders(string field)
        {
            foreach (var (name, node) in _nodes)
                if (!SubscriptionTransport.IsHeaderName(name) || Scalar(node, field).Any(c => char.IsControl(c) && c != '\t'))
                    throw Invalid(field, "Invalid WebSocket header name or value.");
        }

        internal void ReadTcpHttpHeaders(Server server)
        {
            var headers = new List<string>();
            foreach (var (name, node) in _nodes)
            {
                string[] values = node is YamlSequenceNode sequence ? sequence.Select(Scalar).ToArray() : [Scalar(node)];
                if (!SubscriptionTransport.IsHeaderName(name) || values.Any(v => v.Contains('\r') || v.Contains('\n')))
                    throw Invalid("http-opts.headers", "Invalid HTTP header name or value.");
                if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
                {
                    if (values.Any(v => string.IsNullOrWhiteSpace(v) || v.Contains(',')))
                        throw Invalid("http-opts.headers.Host", "Expected individual HTTP host names.");
                    server.RequestHost = string.Join(",", values);
                }
                else
                    headers.AddRange(values.Select(value => $"{name}: {value}"));
            }
            if (headers.Count > 0)
                server.ProtoExtra.TcpHttpHeaders = string.Join("\n", headers);
        }

        internal JsonObject XhttpHeaders()
        {
            var headers = new JsonObject();
            foreach (var (name, node) in _nodes)
            {
                var value = Scalar(node, "xhttp-opts.headers");
                if (!SubscriptionTransport.IsHeaderName(name) || name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                    value.Any(c => char.IsControl(c) && c != '\t'))
                    throw Invalid("xhttp-opts.headers", "Invalid XHTTP header. Specify the host separately.");
                headers[name] = value;
            }
            return headers;
        }

        internal void ReadWebSocketHeaders(Server server)
        {
            ValidateWebSocketHeaders("ws-opts.headers");
            var host = _nodes.Keys.FirstOrDefault(key => key.Equals("Host", StringComparison.OrdinalIgnoreCase));
            if (host != null)
                server.RequestHost = Text(host);
            if (!IsEmpty)
                server.ProtoExtra.WsHeaders = HttpHeaders();
        }

        internal string HttpHeaders() => string.Join("\n", _nodes.Select(pair => $"{pair.Key}: {Scalar(pair.Value)}"));

        private YamlNode? Take(string key) => _nodes.Remove(key, out var node) ? node : null;
        internal static string Scalar(YamlNode node) => Scalar(node, "option");
        private static string Scalar(YamlNode node, string key) =>
            node is YamlScalarNode { Value: { } value } ? value : throw Invalid(key, "Expected a YAML scalar.");
    }
}
