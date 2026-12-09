using System.Net;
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
        v2rayConfig.dns = new Dns4Ray()
        {
            servers = [BuildOutboundDnsServer([$"domain:{server.Address}"], skipFallback: true)]

        };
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
        var domains = entries
            .Select(e => e.Server.Address)
            .Where(address => !string.IsNullOrWhiteSpace(address))
            .Select(address => $"domain:{address}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var dnsServers = new List<object>();
        if (DnsEndpoint.TryParse(Global.Settings.OutboundDNS, out var endpoint) && endpoint.Transport != DnsTransport.Tls)
            dnsServers.Add(BuildOutboundDnsServer(domains.Count > 0 ? domains : null, skipFallback: false));
        dnsServers.Add("localhost");

        var v2rayConfig = new V2rayConfig
        {
            log = new Log4Ray
            {
                loglevel = Constants.LogLevels[2]
            },
            dns = new Dns4Ray
            {
                servers = dnsServers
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

    private static DnsServer4Ray BuildOutboundDnsServer(List<string>? domains, bool skipFallback)
    {
        var server = new DnsServer4Ray { address = "localhost", domains = domains, skipFallback = skipFallback };
        if (!DnsEndpoint.TryParse(Global.Settings.OutboundDNS, out var endpoint))
            return server;

        switch (endpoint.Transport)
        {
            case DnsTransport.Udp when endpoint.IsIpAddress:
                server.address = endpoint.Host;
                server.port = endpoint.Port;
                break;
            case DnsTransport.Tcp:
            case DnsTransport.Https:
                server.address = endpoint.Normalized.Insert(endpoint.Normalized.IndexOf(':'), "+local");
                break;
        }
        return server;
    }

    internal static Outbounds4Ray GenerateOutbound(Server server, string tag = "proxy", string? serverAddress = null)
    {
        var dialAddress = string.IsNullOrWhiteSpace(serverAddress) ? server.Address : serverAddress;
        var outbound = new Outbounds4Ray
        {
            tag = tag,
            settings = new Outboundsettings4Ray(),
        };

        var muxEnabled = server.MuxEnabled ?? Global.Settings.V2RayConfig.CoreBasicItem.MuxEnabled;
        GenOutboundMux(outbound);
        switch (server)
        {
            case SocksServer socks:
            case HttpServer http:
                {
                    outbound.protocol = server is SocksServer ? "socks" : "http";
                    var authServer = server as dynamic;
                    outbound.settings.servers = [
                        new ServersItem4Ray
                        {
                            address = dialAddress,
                            port = server.Port,
                            users = authServer.Auth() ? [
                            new SocksUsersItem4Ray
                            {
                                    user = server.Username,
                                    pass = server.Password,
                                    level = 1
                            }]: null
                        }
                    ];
                    //没有mux选项，强制关闭
                    GenOutboundMux(outbound);
                    break;
                }
            case VLESSServer vless:
                {
                    outbound.protocol = "vless";
                    outbound.settings.vnext = [

                        new VnextItem4Ray
                        {
                            address = dialAddress,
                            port = server.Port,
                            users =[
                                new UsersItem4Ray
                                {
                                    id = vless.Password,
                                    encryption = string.IsNullOrWhiteSpace(vless.ProtoExtra.VlessEncryption) ? Constants.None : vless.ProtoExtra.VlessEncryption
                                }
                            ]
                        }
                    ];

                    if (!string.IsNullOrWhiteSpace(vless.ProtoExtra.Flow))
                    {
                        outbound.settings.vnext[0].users[0].flow = vless.ProtoExtra.Flow;
                    }

                    GenOutboundMux(outbound, false, muxEnabled);
                    break;
                }
            case VMessServer vmess:
                {
                    outbound.protocol = "vmess";
                    var vmessSecurity = vmess.ProtoExtra.VmessSecurity;
                    if (vmessSecurity == "auto" && vmess.StreamSecurity != "none" && !Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure)
                    {
                        vmessSecurity = "zero";
                    }
                    outbound.settings.vnext = [
                        new VnextItem4Ray
                        {
                            address = dialAddress,
                            port = server.Port,
                            users = [
                                new UsersItem4Ray()
                                {
                                    id = vmess.Password,
                                    alterId = vmess.ProtoExtra.AlterId??0,
                                    security = vmessSecurity
                                }
                            ]
                        }
                    ];

                    GenOutboundMux(outbound, muxEnabled, muxEnabled);
                    break;
                }
            case ShadowsocksServer ss:
                outbound.protocol = "shadowsocks";
                outbound.settings.servers =
                [
                    new ServersItem4Ray
                    {
                        address = dialAddress,
                        port = server.Port,
                        password = ss.Password,
                        method = Constants.SsSecuritiesInXray.Contains( ss.ProtoExtra.SsMethod)?ss.ProtoExtra.SsMethod:"none",
                        ota = false,
                        level = 1
                    }
                ];
                //没有mux选项，强制关闭
                GenOutboundMux(outbound);
                break;
            case TrojanServer trojan:
                outbound.protocol = "trojan";
                outbound.settings.servers = [

                    new ServersItem4Ray() // I'm not serious
                    {
                        address = dialAddress,
                        port = server.Port,
                        password = trojan.Password,
                        ota = false,
                        level = 1
                    }
                ];

                if (!string.IsNullOrWhiteSpace(trojan.ProtoExtra.Flow))
                {
                    outbound.settings.servers[0].flow = trojan.ProtoExtra.Flow;
                }

                //没有mux选项，强制关闭
                GenOutboundMux(outbound);
                break;
            case WireGuardServer wg:
                outbound.protocol = "wireguard";
                var address = dialAddress;
                if (Utils.Utils.IsIpv6(address))
                {
                    address = $"[{address}]";
                }
                outbound.settings.address = Utils.Utils.String2List(wg.ProtoExtra.WgInterfaceAddress);
                outbound.settings.secretKey = wg.Password;
                outbound.settings.reserved = Utils.Utils.String2List(wg.ProtoExtra.WgReserved)?.Select(int.Parse).ToList();
                outbound.settings.mtu = wg.ProtoExtra.WgMtu > 0 ? wg.ProtoExtra.WgMtu : Constants.TunMtus.First();
                outbound.settings.peers = [
                    new WireguardPeer4Ray
                    {
                        publicKey = wg.ProtoExtra.WgPublicKey.IsNullOrEmpty() ? wg.PublicKey : wg.ProtoExtra.WgPublicKey,
                        endpoint = address + ":" + server.Port.ToString()
                    }
                ];
                break;
            case Hysteria2Server hysteria2Server:
                outbound.protocol = "hysteria";
                outbound.settings.address = dialAddress;
                outbound.settings.port = server.Port;
                outbound.settings.version = 2;
                break;
            case MASQUEServer masque:
                outbound.protocol = "masque";
                outbound.settings.address = dialAddress;
                outbound.settings.port = server.Port;
                break;
            default:
                throw new MessageException(i18N.TranslateFormat("Xray does not support node type {0}.", server.ConfigType));
        }

        outbound.streamSettings = GenBoundStreamSettings(server, outbound, !string.IsNullOrWhiteSpace(serverAddress));

        return outbound;
    }

    private static StreamSettings4Ray GenBoundStreamSettings(Server server, Outbounds4Ray outbound, bool preserveDomainFromAddress = false)
    {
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
                    fingerprint = server.Fingerprint.IsNullOrEmpty() ? Global.Settings.V2RayConfig.CoreBasicItem.DefFingerprint : server.Fingerprint,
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
                    tlsSettings.pinnedPeerCertSha256 = server.CertSha;
                    tlsSettings.allowInsecure = false;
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

            //streamSettings
            switch (network)
            {
                case nameof(ETransport.kcp):
                    KcpSettings4Ray kcpSettings = new()
                    {
                        mtu = Global.Settings.V2RayConfig.KcpItem.Mtu,
                        tti = Global.Settings.V2RayConfig.KcpItem.Tti
                    };

                    kcpSettings.uplinkCapacity = Global.Settings.V2RayConfig.KcpItem.UplinkCapacity;
                    kcpSettings.downlinkCapacity = Global.Settings.V2RayConfig.KcpItem.DownlinkCapacity;

                    kcpSettings.congestion = Global.Settings.V2RayConfig.KcpItem.Congestion;
                    kcpSettings.readBufferSize = Global.Settings.V2RayConfig.KcpItem.ReadBufferSize;
                    kcpSettings.writeBufferSize = Global.Settings.V2RayConfig.KcpItem.WriteBufferSize;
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

                    if (!string.IsNullOrWhiteSpace(host))
                    {
                        wsSettings.host = host;
                    }
                    else if (fallbackDomain != null)
                    {
                        wsSettings.host = fallbackDomain;
                    }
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
                    if (!string.IsNullOrWhiteSpace(host))
                    {
                        httpupgradeSettings.host = host;
                    }
                    else if (fallbackDomain != null)
                    {
                        httpupgradeSettings.host = fallbackDomain;
                    }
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
                    if (!string.IsNullOrWhiteSpace(host))
                    {
                        xhttpSettings.host = host;
                    }
                    else if (fallbackDomain != null)
                    {
                        xhttpSettings.host = fallbackDomain;
                    }
                    if (!string.IsNullOrWhiteSpace(server.HeaderType) && Constants.XhttpMode.Contains(server.HeaderType))
                    {
                        xhttpSettings.mode = server.HeaderType;
                    }
                    if (!string.IsNullOrWhiteSpace(server.Extra))
                    {
                        xhttpSettings.extra = JsonUtils.ParseJson(server.Extra);
                    }

                    streamSettings.xhttpSettings = xhttpSettings;
                    GenOutboundMux(outbound);

                    break;
                //h2
                case nameof(ETransport.h2):
                case nameof(ETransport.http):
                    HttpSettings4Ray httpSettings = new();

                    if (host.IsNotEmpty())
                    {
                        httpSettings.host = Utils.Utils.String2List(host);
                    }
                    else if (fallbackDomain != null)
                    {
                        httpSettings.host = [fallbackDomain];
                    }
                    httpSettings.path = path;

                    streamSettings.httpSettings = httpSettings;

                    break;
                //quic
                case nameof(ETransport.quic):
                    QuicSettings4Ray quicsettings = new()
                    {
                        security = host,
                        key = path,
                        header = new Header4Ray
                        {
                            type = server.HeaderType
                        }
                    };
                    streamSettings.quicSettings = quicsettings;
                    if (server.StreamSecurity == Constants.StreamSecurity)
                    {
                        if (!string.IsNullOrWhiteSpace(sni))
                        {
                            streamSettings.tlsSettings.serverName = sni;
                        }
                        else
                        {
                            streamSettings.tlsSettings.serverName = server.Address;
                        }
                    }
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
                    if (server.ProtoExtra.MasqueHeaders.IsNotEmpty())
                    {
                        foreach (var line in server.ProtoExtra.MasqueHeaders.Split(['\r', '\n', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var index = line.IndexOf(':');
                            if (index > 0 && index < line.Length - 1)
                            {
                                masqueHeaders[line[..index].Trim()] = line[(index + 1)..].Trim();
                            }
                        }
                    }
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

                        //request Host
                        var request = EmbedUtils.GetEmbedText(Constants.V2raySampleHttpRequestFileName);
                        var arrHost = host.Split(',');
                        var host2 = string.Join(",".AppendQuotes(), arrHost);
                        request = request.Replace("$requestHost$", $"{host2.AppendQuotes()}");
                        request = request.Replace("$requestUserAgent$", $"{useragent.AppendQuotes()}");
                        //Path
                        var pathHttp = @"/";
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            var arrPath = path.Split(',');
                            pathHttp = string.Join(",".AppendQuotes(), arrPath);
                        }
                        request = request.Replace("$requestPath$", $"{pathHttp.AppendQuotes()}");
                        tcpSettings.header.request = JsonUtils.Deserialize<object>(request);

                        streamSettings.tcpSettings = tcpSettings;
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex.ToString());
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

    private static void GenOutboundMux(Outbounds4Ray outbound, bool enabledTCP = false, bool enabledUDP = false)
    {
        try
        {
            outbound.mux = new Mux4Ray();
            outbound.mux.enabled = false;
            outbound.mux.concurrency = -1;

            if (enabledTCP)
            {
                outbound.mux.enabled = true;
                outbound.mux.concurrency = Global.Settings.V2RayConfig.Mux4RayItem.Concurrency;
            }
            else if (enabledUDP)
            {
                outbound.mux.enabled = true;
                outbound.mux.xudpConcurrency = Global.Settings.V2RayConfig.Mux4RayItem.XudpConcurrency;
                outbound.mux.xudpProxyUDP443 = Global.Settings.V2RayConfig.Mux4RayItem.XudpProxyUDP443;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex.ToString());
        }
    }
}
