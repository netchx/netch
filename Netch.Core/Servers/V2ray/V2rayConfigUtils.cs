using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Netch.Enums;
using Netch.Manager;
using Netch.Models;
using Netch.Utils;

#pragma warning disable VSTHRD200

namespace Netch.Servers;

public static class V2rayConfigUtils
{
    public static V2rayConfig GenerateClientConfig(Server server, string listen, ushort port, string? serverAddress = null)
    {
        var v2rayConfig = new V2rayConfig();
        v2rayConfig.log = new Log4Ray
        {
            loglevel = Constants.LogLevels[2]
        };
        v2rayConfig.dns = new Dns4Ray { servers = ["localhost"] };
        v2rayConfig.inbounds = [GenerateInbound(listen, port)];

        v2rayConfig.outbounds = [GenerateOutbound(server, serverAddress: serverAddress)];


        return v2rayConfig;
    }

    internal static V2rayConfig GenerateBatchProbeConfig(
        IReadOnlyList<(string Tag, Server Server)> entries,
        ushort listenPort,
        string secret)
    {
        var built = entries.Select(e => (e.Tag, e.Server, Outbound: GenerateOutbound(e.Server, e.Tag))).ToList();
        return GenerateBatchProbeConfig(built, listenPort, secret);
    }

    internal static V2rayConfig GenerateBatchProbeConfig(
        IReadOnlyList<(string Tag, Server Server, Outbounds4Ray Outbound)> entries,
        ushort listenPort,
        string secret)
    {
        var v2rayConfig = new V2rayConfig
        {
            log = new Log4Ray
            {
                loglevel = Constants.LogLevels[2]
            },
            dns = new Dns4Ray
            {
                servers = ["localhost"]
            },
            inbounds =
            [
                new Inbounds4Ray
                {
                    tag = "probe-in",
                    listen = "127.0.0.1",
                    port = listenPort,
                    protocol = "socks",
                    settings = new Inboundsettings4Ray
                    {
                        auth = "password",
                        udp = false,
                        accounts = entries.Select(e => new AccountsItem4Ray { user = e.Tag, pass = secret }).ToList()
                    }
                }
            ],
            outbounds =
            [
                new Outbounds4Ray { tag = "block", protocol = "blackhole" },
                .. entries.Select(e => e.Outbound)
            ],
            routing = new Routing4Ray
            {
                domainStrategy = "AsIs",
                rules = entries.Select(e => new RulesItem4Ray
                {
                    type = "field",
                    user = [e.Tag],
                    outboundTag = e.Tag
                }).ToList()
            }
        };

        return v2rayConfig;
    }

    internal static Outbounds4Ray GenerateOutbound(Server server, string tag = "proxy", string? serverAddress = null,
        XhttpOptions? xhttp = null)
    {
        xhttp = TransportCompatibility.EnsureSupported(server, CoreSelector.CoreKind.Xray, xhttp);
        var dialAddress = string.IsNullOrWhiteSpace(serverAddress) ? server.Address : serverAddress;
        if (dialAddress != server.Address && TransportCompatibility.RequiresXrayEncryption(server, dialAddress))
            throw new MessageException(i18N.Translate("Xray requires encryption for this server."));
        var outbound = new Outbounds4Ray
        {
            tag = tag,
            settings = new Outboundsettings4Ray(),
        };

        var settings = outbound.settings;
        settings.address = dialAddress;
        settings.port = server.Port;
        switch (server)
        {
            case SocksServer or HttpServer:
                outbound.protocol = server is SocksServer ? "socks" : "http";
                if (server is SocksServer socks ? socks.Auth() : ((HttpServer)server).Auth())
                {
                    settings.user = server.Username;
                    settings.pass = server.Password;
                    settings.level = 1;
                }
                if (server is HttpServer && server.ProtoExtra.HttpHeaders.IsNotEmpty())
                    settings.headers = ProxyHeaders.Parse(server.ProtoExtra.HttpHeaders)
                        .ToDictionary(pair => pair.Key, pair => pair.Value.Single());
                break;
            case VLESSServer vless:
                outbound.protocol = "vless";
                settings.id = vless.Password;
                settings.encryption = string.IsNullOrWhiteSpace(vless.ProtoExtra.VlessEncryption)
                    ? Constants.None : vless.ProtoExtra.VlessEncryption;
                if (!string.IsNullOrWhiteSpace(vless.ProtoExtra.Flow))
                    settings.flow = vless.ProtoExtra.Flow;
                break;
            case VMessServer vmess:
                outbound.protocol = "vmess";
                settings.id = vmess.Password;
                settings.security = vmess.ProtoExtra.VmessSecurity;
                if (settings.security == "auto" && vmess.StreamSecurity is Constants.StreamSecurity or Constants.StreamSecurityReality &&
                    !Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure)
                    settings.security = "zero";
                break;
            case ShadowsocksServer ss:
                outbound.protocol = "shadowsocks";
                settings.password = ss.Password;
                settings.method = ShadowsocksUtil.NormalizeCipherName(ss.ProtoExtra.SsMethod);
                settings.level = 1;
                break;
            case TrojanServer trojan:
                outbound.protocol = "trojan";
                settings.password = trojan.Password;
                settings.level = 1;
                break;
            case WireGuardServer wg:
                outbound.protocol = "wireguard";
                settings.port = null;
                var address = dialAddress;
                if (Utils.Utils.IsIpv6(address))
                {
                    address = $"[{address}]";
                }
                outbound.settings.address = Utils.Utils.String2List(wg.ProtoExtra.WgInterfaceAddress)
                    ?.Select(WireGuardConfig.InterfacePrefix).ToList();
                outbound.settings.secretKey = wg.Password;
                outbound.settings.reserved = Utils.Utils.String2List(wg.ProtoExtra.WgReserved)?.Select(int.Parse).ToList();
                outbound.settings.mtu = wg.ProtoExtra.WgMtu > 0 ? wg.ProtoExtra.WgMtu : Constants.TunMtus.First();
                outbound.settings.peers = [
                    new WireguardPeer4Ray
                    {
                        publicKey = wg.ProtoExtra.WgPublicKey.IsNullOrEmpty() ? wg.PublicKey : wg.ProtoExtra.WgPublicKey,
                        preSharedKey = wg.ProtoExtra.WgPresharedKey,
                        allowedIPs = WireGuardConfig.AllowedIPs(wg.ProtoExtra.WgAllowedIPs),
                        keepAlive = wg.ProtoExtra.WgPersistentKeepalive,
                        endpoint = address + ":" + server.Port.ToString()
                    }
                ];
                break;
            case Hysteria2Server hysteria2Server:
                outbound.protocol = "hysteria";
                outbound.settings.version = 2;
                break;
            case MASQUEServer masque:
                outbound.protocol = "masque";
                break;
            default:
                throw new MessageException(i18N.TranslateFormat("Xray does not support node type {0}.", server.ConfigType));
        }

        outbound.streamSettings = GenBoundStreamSettings(server, !string.IsNullOrWhiteSpace(serverAddress), xhttp?.Extra);
        if (server.ProtoExtra.TcpFastOpen == true || server.ProtoExtra.MultiPathTcp == true)
        {
            outbound.streamSettings.sockopt ??= new Sockopt4Ray();
            outbound.streamSettings.sockopt.tcpFastOpen = server.ProtoExtra.TcpFastOpen;
            outbound.streamSettings.sockopt.tcpMptcp = server.ProtoExtra.MultiPathTcp;
        }

        if (server is VMessServer && outbound.streamSettings.network != "xhttp" &&
            (server.MuxEnabled ?? Global.Settings.V2RayConfig.CoreBasicItem.MuxEnabled))
            GenOutboundMux(outbound, server is VLESSServer);

        return outbound;
    }

    private static StreamSettings4Ray GenBoundStreamSettings(Server server,
        bool preserveDomainFromAddress, JsonElement? xhttpExtra)
    {
        if (server.EchEnabled && string.IsNullOrWhiteSpace(server.EchConfigList))
            throw new MessageException(i18N.Translate("Xray cannot preserve this custom ECH configuration."));
        var streamSettings = new StreamSettings4Ray();
        try
        {
            var network = (string.IsNullOrWhiteSpace(server.Network) ? Constants.DefaultNetwork : server.Network).Trim().ToLowerInvariant();
            if (server.ConfigType == EConfigType.Hysteria2)
            {
                network = "hysteria";
            }
            else if (server.ConfigType == EConfigType.MASQUE)
            {
                network = "masque";
            }
            streamSettings.network = network;
            var host = server.RequestHost.TrimEx();
            var path = server.Path.TrimEx();
            var sni = server.Sni.TrimEx();
            if (sni.IsNullOrEmpty() && SubscriptionTransport.IsTcpHttp(server))
                sni = server.Address;
            var fallbackDomain = preserveDomainFromAddress &&
                                 !string.IsNullOrWhiteSpace(server.Address) &&
                                 !IPAddress.TryParse(server.Address.Trim(), out _)
                ? server.Address.Trim()
                : null;
            var useragent = "";
            if (!Global.Settings.V2RayConfig.CoreBasicItem.DefFingerprint.IsNullOrEmpty())
            {
                try
                {
                    useragent = Constants.UserAgentTexts[Global.Settings.V2RayConfig.CoreBasicItem.DefFingerprint];
                }
                catch (KeyNotFoundException)
                {
                    useragent = Constants.UserAgentTexts["chrome"];
                }
            }

            //if tls
            if (server.StreamSecurity == Constants.StreamSecurity)
            {
                streamSettings.security = server.StreamSecurity;

                TlsSettings4Ray tlsSettings = new()
                {
                    allowInsecure = server.AllowInsecure ?? Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure,
                    verifyPeerCertByName = (server.AllowInsecure ?? Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure)
                        ? (sni.IsNotEmpty() ? sni : host.IsNotEmpty() ? Utils.Utils.String2List(host)?.First() : server.Address)
                        : null,
                    alpn = server.GetAlpn(),
                    fingerprint = XrayStreamOptions.TlsFingerprint(server),
                    echConfigList = server.EchConfigList,
                    echForceQuery = server.EchForceQuery
                };
                if (!string.IsNullOrWhiteSpace(sni))
                {
                    tlsSettings.serverName = sni;
                }
                else if (!string.IsNullOrWhiteSpace(host))
                {
                    tlsSettings.serverName = Utils.Utils.String2List(host)?.First();
                }
                else if (fallbackDomain != null)
                {
                    tlsSettings.serverName = fallbackDomain;
                }
                var certs = CertPemManager.ParsePemChain(server.Cert);
                if (certs.Count > 0)
                {
                    var certsettings = new List<CertificateSettings4Ray>();
                    foreach (var cert in certs)
                    {
                        var certPerLine = cert.Split("\n").ToList();
                        certsettings.Add(new CertificateSettings4Ray
                        {
                            certificate = certPerLine,
                            usage = "verify",
                        });
                    }
                    tlsSettings.certificates = certsettings;
                    tlsSettings.disableSystemRoot = true;
                    tlsSettings.allowInsecure = false;
                }
                else if (!server.CertSha.IsNullOrEmpty())
                {
                    tlsSettings.pinnedPeerCertSha256 = ServerValidator.NormalizeCertificatePin(server.CertSha);
                    tlsSettings.allowInsecure = false;
                    tlsSettings.verifyPeerCertByName = null;
                }
                streamSettings.tlsSettings = tlsSettings;
            }

            //if Reality
            if (server.StreamSecurity == Constants.StreamSecurityReality)
            {
                streamSettings.security = server.StreamSecurity;

                TlsSettings4Ray realitySettings = new()
                {
                    fingerprint = ServerHelper.GetRealityFingerprint(server),
                    serverName = !string.IsNullOrWhiteSpace(sni) ? sni : fallbackDomain,
                    publicKey = server.PublicKey,
                    shortId = server.ShortId,
                    spiderX = server.SpiderX,
                    mldsa65Verify = server.Mldsa65Verify,
                    show = false,
                };

                streamSettings.realitySettings = realitySettings;
            }

            // Preserve Xray's Host default when it can use the explicit TLS or REALITY name.
            var useServerName = sni.IsNotEmpty() && (streamSettings.tlsSettings != null ||
                (network == nameof(ETransport.xhttp) && streamSettings.realitySettings != null));
            var httpHost = host.IsNotEmpty() ? host : useServerName ? null : fallbackDomain;

            switch (network)
            {
                case nameof(ETransport.kcp):
                    var kcp = NodeKcpOptions.Resolve(server.ProtoExtra.Kcp);
                    KcpSettings4Ray kcpSettings = new()
                    {
                        mtu = kcp.Mtu,
                        tti = kcp.Tti,
                        uplinkCapacity = kcp.UplinkCapacity,
                        downlinkCapacity = kcp.DownlinkCapacity,
                        congestion = kcp.Congestion,
                        readBufferSize = kcp.ReadBufferSize,
                        writeBufferSize = kcp.WriteBufferSize
                    };
                    streamSettings.finalmask ??= new();
                    if (server.HeaderType is not null && Constants.KcpHeaderMaskMap.TryGetValue(server.HeaderType, out var header))
                    {
                        streamSettings.finalmask.udp =
                        [
                            new Mask4Ray
                            {
                                type = header,
                                settings = server.HeaderType == "dns" && !host.IsNullOrEmpty() ? new MaskSettings4Ray { domain = host } : null
                            }
                        ];
                    }
                    streamSettings.finalmask.udp ??= [];
                    if (path.IsNullOrEmpty())
                    {
                        streamSettings.finalmask.udp.Add(new Mask4Ray
                        {
                            type = "mkcp-original"
                        });
                    }
                    else
                    {
                        streamSettings.finalmask.udp.Add(new Mask4Ray
                        {
                            type = "mkcp-aes128gcm",
                            settings = new MaskSettings4Ray { password = path }
                        });
                    }
                    streamSettings.kcpSettings = kcpSettings;
                    break;
                //ws
                case nameof(ETransport.ws):
                    WsSettings4Ray wsSettings = new();
                    wsSettings.headers = new Headers4Ray();

                    wsSettings.host = httpHost;
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        wsSettings.path = path;
                    }
                    if (!string.IsNullOrWhiteSpace(useragent))
                    {
                        wsSettings.headers.UserAgent = useragent;
                    }
                    streamSettings.wsSettings = wsSettings;

                    break;
                //httpupgrade
                case nameof(ETransport.httpupgrade):
                    HttpupgradeSettings4Ray httpupgradeSettings = new();

                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        httpupgradeSettings.path = path;
                    }
                    httpupgradeSettings.host = httpHost;
                    streamSettings.httpupgradeSettings = httpupgradeSettings;

                    break;
                //xhttp
                case nameof(ETransport.xhttp):
                    streamSettings.network = ETransport.xhttp.ToString();
                    XhttpSettings4Ray xhttpSettings = new();

                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        xhttpSettings.path = path;
                    }
                    xhttpSettings.host = httpHost;
                    if (!string.IsNullOrWhiteSpace(server.HeaderType) && Constants.XhttpMode.Contains(server.HeaderType))
                    {
                        xhttpSettings.mode = server.HeaderType;
                    }
                    if (!string.IsNullOrWhiteSpace(server.Extra))
                    {
                        xhttpSettings.extra = xhttpExtra is { } root ? JsonObject.Create(root) : JsonUtils.ParseJson(server.Extra);
                    }

                    streamSettings.xhttpSettings = xhttpSettings;

                    break;
                case nameof(ETransport.grpc):
                    GrpcSettings4Ray grpcSettings = new()
                    {
                        authority = host ?? string.Empty,
                        serviceName = path,
                        multiMode = server.HeaderType == Constants.GrpcMultiMode,
                        idle_timeout = Global.Settings.V2RayConfig.GrpcItem.IdleTimeout,
                        health_check_timeout = Global.Settings.V2RayConfig.GrpcItem.HealthCheckTimeout,
                        permit_without_stream = Global.Settings.V2RayConfig.GrpcItem.PermitWithoutStream,
                        initial_windows_size = Global.Settings.V2RayConfig.GrpcItem.InitialWindowsSize,
                    };
                    streamSettings.grpcSettings = grpcSettings;
                    break;

                case "hysteria":
                    var protocolExtra = server.ProtoExtra;
                    var ports = protocolExtra?.Ports;
                    int? upMbps = protocolExtra?.UpMbps is { } su and >= 0
                        ? su
                        : Global.Settings.V2RayConfig.HysteriaItem.UpMbps;
                    int? downMbps = protocolExtra?.DownMbps is { } sd and >= 0
                        ? sd
                        : Global.Settings.V2RayConfig.HysteriaItem.DownMbps;
                    var hopInterval = !protocolExtra.HopInterval.IsNullOrEmpty()
                        ? protocolExtra.HopInterval
                        : (Global.Settings.V2RayConfig.HysteriaItem.HopInterval >= 5
                            ? Global.Settings.V2RayConfig.HysteriaItem.HopInterval
                            : Constants.Hysteria2DefaultHopInt).ToString();
                    HysteriaUdpHop4Ray? udpHop = null;
                    if (!ports.IsNullOrEmpty() &&
                        (ports.Contains(':') || ports.Contains('-') || ports.Contains(',')))
                    {
                        udpHop = new HysteriaUdpHop4Ray
                        {
                            ports = ports.Replace(':', '-'),
                            interval = hopInterval,
                        };
                    }
                    streamSettings.hysteriaSettings = new()
                    {
                        version = 2,
                        auth = server.Password,
                        up = upMbps > 0 ? $"{upMbps}mbps" : null,
                        down = downMbps > 0 ? $"{downMbps}mbps" : null,
                        udphop = udpHop,
                    };
                    if (!protocolExtra.SalamanderPass.IsNullOrEmpty())
                    {
                        streamSettings.finalmask ??= new();
                        streamSettings.finalmask.udp =
                        [
                            new Mask4Ray
                            {
                                type = "salamander",
                                settings = new MaskSettings4Ray { password = protocolExtra.SalamanderPass.TrimEx(), }
                            }
                        ];
                    }
                    break;

                case "masque":
                    var masqueHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = $"Basic {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{server.Username}:{server.Password}"))}"
                    };
                    foreach (var (name, values) in ProxyHeaders.Parse(server.ProtoExtra.MasqueHeaders))
                        masqueHeaders[name] = values.Single();
                    streamSettings.masqueSettings = new MasqueSettings4Ray
                    {
                        path = server.ProtoExtra.MasquePath.IsNullOrEmpty() ? "/" : server.ProtoExtra.MasquePath,
                        headers = masqueHeaders
                    };
                    break;

                default:
                    //tcp
                    if (server.HeaderType == Constants.TcpHeaderHttp)
                    {
                        TcpSettings4Ray tcpSettings = new()
                        {
                            header = new Header4Ray
                            {
                                type = server.HeaderType
                            }
                        };

                        var http = SubscriptionTransport.ReadTcpHttp(server) ??
                            throw new MessageException(i18N.Translate("Check the transport settings."));
                        var sample = EmbedUtils.GetEmbedText(Constants.V2raySampleHttpRequestFileName);
                        if (JsonNode.Parse(sample, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) is not JsonObject request ||
                            request["headers"] is not JsonObject headers)
                            throw new InvalidOperationException("Invalid embedded HTTP request.");
                        request["method"] = http.Method;
                        request["path"] = JsonSerializer.SerializeToNode(http.Paths, CoreJson.Default.ListString);
                        http.Headers.TryAdd("User-Agent", [useragent]);
                        foreach (var (name, values) in http.Headers)
                            headers[name] = JsonSerializer.SerializeToNode(values, CoreJson.Default.ListString);
                        tcpSettings.header.request = request;

                        streamSettings.tcpSettings = tcpSettings;
                    }
                    break;
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            throw new MessageException(i18N.Translate("Check the transport settings."));
        }

        return streamSettings;
    }

    public static string getUUID(string uuid)
    {
        if (uuid.Length == 36 || uuid.Length == 32)
        {
            return uuid;
        }
        return uuid.GenerateUUIDv5();
    }

    private static Inbounds4Ray GenerateInbound(string listen, ushort port)
    {
        var inbound = new Inbounds4Ray();
        var protocol = EInboundProtocol.mixed;
        inbound.tag = protocol.ToString();
        inbound.port = port;
        inbound.protocol = protocol.ToString();
        inbound.listen = listen;

        inbound.settings = new Inboundsettings4Ray();
        inbound.settings.auth = "noauth";
        inbound.settings.udp = true;

        return inbound;
    }

    private static void GenOutboundMux(Outbounds4Ray outbound, bool udpOnly)
    {
        var options = Global.Settings.V2RayConfig.Mux4RayItem;
        // Xray 26.12 uses zero to disable a pool. VLESS only multiplexes UDP.
        outbound.settings.multiplex = new Multiplex4Ray
        {
            maxInnerConns = udpOnly ? 0 : Math.Max(0, options.Concurrency ?? 8),
            xudpMaxInnerConns = udpOnly ? Math.Max(0, options.XudpConcurrency ?? 16) : 0,
            xudpProxyUDP443 = udpOnly ? options.XudpProxyUDP443 : null
        };
        // Previously installed Xray 26.11 only reads the top-level mux object.
        outbound.mux = new Mux4Ray
        {
            enabled = true,
            concurrency = udpOnly ? -1 : options.Concurrency,
            xudpConcurrency = udpOnly ? options.XudpConcurrency : null,
            xudpProxyUDP443 = udpOnly ? options.XudpProxyUDP443 : null
        };
    }
}
