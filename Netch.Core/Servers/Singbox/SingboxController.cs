using System.Globalization;
using System.Net;
using Netch.Enums;
using Netch.Manager;
using System.Text.Json;
using Netch.Controllers;
using Netch.Interfaces;
using Netch.Models;
using Netch.Utils;

namespace Netch.Servers;

public sealed class SingboxController : Guard, IServerController
{
    public SingboxController(string? executablePath = null) : base(ResolveExecutable(executablePath))
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var dir = Path.GetDirectoryName(ExecutablePath);
            if (!string.IsNullOrEmpty(dir))
                Instance.StartInfo.WorkingDirectory = dir;
        }
    }

    private static string ResolveExecutable(string? executablePath) =>
        string.IsNullOrWhiteSpace(executablePath) ? FindExecutable() : CustomCoreHelper.ResolveExecutablePath(executablePath);

    public override string Name => "sing-box";
    protected override IEnumerable<string> StartedKeywords => ["sing-box started"];
    protected override IEnumerable<string> FailedKeywords => ["FATAL"];

    public ushort? Socks5LocalPort { get; set; }

    public string? LocalAddress { get; set; }

    public async Task<SocksServer> StartAsync(Server server)
    {
        if (CoreSelector.UsesXhttp(server))
            throw new MessageException(i18N.Translate("XHTTP nodes require Xray."));

        var serverAddress = await server.AutoResolveHostnameAsync();
        var config = BuildConfig(server, serverAddress);
        var configPath = Path.Combine(Global.NetchDir, Constants.TempConfig);
        Directory.CreateDirectory(Path.Combine(Global.NetchDir, "data"));
        await using (var fileStream = new FileStream(configPath, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            await JsonSerializer.SerializeAsync(fileStream, config, Global.NewCustomJsonSerializerOptions());
        }

        Log.Information("Starting sing-box for {ConfigType}: {Address}:{Port}", server.ConfigType, server.Address, server.Port);
        try
        {
            await StartGuardAsync($"run --disable-color -c \"{configPath}\"");
        }
        catch (MessageException error)
        {
            var hint = server.ConfigType switch
            {
                Enums.EConfigType.MASQUE => " " + i18N.Translate("MASQUE requires sing-box 1.15.0-alpha.7 or newer with masque-client support."),
                Enums.EConfigType.Naive => " " + i18N.Translate("On Windows, keep libcronet.dll from the official package next to sing-box.exe."),
                _ => string.Empty
            };
            throw new MessageException(i18N.TranslateFormat("{0} See logging\\sing-box.log.{1}", error.Message, hint));
        }

        return new SocksServer(this.LocalAddress ?? Global.Settings.LocalAddress, this.Socks5LocalPort ?? Global.Settings.Socks5LocalPort, serverAddress);
    }

    protected override void OnStartFailed() { }

    private static object BuildLocalDnsConfig() =>
        new { servers = new[] { new { type = "local", tag = "bootstrap" } } };

    private Dictionary<string, object?> BuildConfig(Server server, string? serverAddress)
    {
        var builtOutbounds = BuildOutbounds(server, serverAddress: serverAddress);
        var direct = new Dictionary<string, object?> { ["type"] = "direct", ["tag"] = "direct" };
        var endpoint = server.ConfigType is EConfigType.MASQUE or EConfigType.WireGuard;
        var config = new Dictionary<string, object?>
        {
            ["log"] = new Dictionary<string, object?>
            {
                ["level"] = "debug",
                ["timestamp"] = true
            },
            ["inbounds"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "mixed",
                    ["tag"] = "socks-in",
                    ["listen"] = this.LocalAddress ?? Global.Settings.LocalAddress,
                    ["listen_port"] = this.Socks5LocalPort ?? Global.Settings.Socks5LocalPort
                }
            },
            ["dns"] = BuildLocalDnsConfig(),
            ["outbounds"] = endpoint ? new[] { direct } : builtOutbounds.Append(direct).ToArray(),
            ["route"] = new Dictionary<string, object?>
            {
                // WireGuard opens both IPv4 and IPv6 sockets. Windows interface binding can reject its IPv6 socket.
                ["auto_detect_interface"] = server.ConfigType != EConfigType.WireGuard,
                ["default_domain_resolver"] = "bootstrap",
                ["rules"] = new[] { new Dictionary<string, string> { ["inbound"] = "socks-in", ["action"] = "sniff" } },
                ["final"] = "proxy"
            }
        };

        if (endpoint)
        {
            config["endpoints"] = builtOutbounds.ToArray();
        }

        return config;
    }

    internal static Dictionary<string, object?> BuildBatchProbeConfig(
        IReadOnlyList<(string Tag, Server Server)> entries,
        ushort listenPort,
        string secret)
    {
        var built = entries.Select(e => (e.Tag, e.Server, Outbounds: BuildOutbounds(e.Server, e.Tag))).ToList();
        return BuildBatchProbeConfig(built, listenPort, secret);
    }

    internal static Dictionary<string, object?> BuildBatchProbeConfig(
        IReadOnlyList<(string Tag, Server Server, Dictionary<string, object?> Proxy)> entries,
        ushort listenPort,
        string secret)
    {
        var built = entries.Select(e => (e.Tag, e.Server, (IReadOnlyList<Dictionary<string, object?>>)[e.Proxy])).ToList();
        return BuildBatchProbeConfig(built, listenPort, secret);
    }

    internal static Dictionary<string, object?> BuildBatchProbeConfig(
        IReadOnlyList<(string Tag, Server Server, IReadOnlyList<Dictionary<string, object?>> Outbounds)> entries,
        ushort listenPort,
        string secret)
    {
        var endpoints = new List<Dictionary<string, object?>>();
        var outbounds = new List<Dictionary<string, object?>>();
        foreach (var (_, server, serverOutbounds) in entries)
        {
            if (server.ConfigType is EConfigType.MASQUE or EConfigType.WireGuard)
                endpoints.AddRange(serverOutbounds);
            else
                outbounds.AddRange(serverOutbounds);
        }
        outbounds.Add(new Dictionary<string, object?> { ["type"] = "block", ["tag"] = "block" });

        var config = new Dictionary<string, object?>
        {
            ["log"] = new Dictionary<string, object?>
            {
                ["level"] = "info",
                ["timestamp"] = true
            },
            ["inbounds"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "socks",
                    ["tag"] = "probe-in",
                    ["listen"] = "127.0.0.1",
                    ["listen_port"] = listenPort,
                    ["users"] = entries.Select(e => new Dictionary<string, object?>
                    {
                        ["username"] = e.Tag,
                        ["password"] = secret
                    }).ToArray()
                }
            },
            ["dns"] = BuildLocalDnsConfig(),
            ["outbounds"] = outbounds,
            ["route"] = new Dictionary<string, object?>
            {
                ["auto_detect_interface"] = !entries.Any(e => e.Server.ConfigType == EConfigType.WireGuard),
                ["default_domain_resolver"] = "bootstrap",
                ["rules"] = entries.Select(e => new Dictionary<string, object?>
                {
                    ["auth_user"] = new[] { e.Tag },
                    ["outbound"] = e.Tag
                }).ToArray(),
                ["final"] = "block"
            }
        };

        if (endpoints.Count > 0)
            config["endpoints"] = endpoints;

        return config;
    }

    internal static Dictionary<string, object?> BuildProxy(Server server, string tag = "proxy", string? serverAddress = null)
        => BuildOutbounds(server, tag, serverAddress)[0];

    internal static IReadOnlyList<Dictionary<string, object?>> BuildOutbounds(Server server, string tag = "proxy", string? serverAddress = null)
    {
        SubscriptionTransport.EnsureCoreSupport(server, CoreSelector.CoreKind.Singbox);
        var extra = server.ProtoExtra;
        void SetDialOptions(Dictionary<string, object?> target)
        {
            if (extra.TcpFastOpen == true) target["tcp_fast_open"] = true;
            if (extra.MultiPathTcp == true) target["tcp_multi_path"] = true;
        }
        if (server.ConfigType == EConfigType.WireGuard)
        {
            var endpoint = BuildWireGuard(server, tag, serverAddress);
            SetDialOptions(endpoint);
            return [endpoint];
        }

        var dialAddress = string.IsNullOrWhiteSpace(serverAddress) ? server.Address : serverAddress;
        if (server.ConfigType == EConfigType.ShadowTLS)
        {
            var version = extra.ShadowTlsVersion is 1 or 2 or 3 ? extra.ShadowTlsVersion.Value : 3;
            if (version >= 2 && extra.ShadowTlsPassword.IsNullOrEmpty())
                throw new MessageException(i18N.Translate("Check the required protocol fields."));
            if (!ShadowsocksUtil.IsSupportedCipher(extra.SsMethod) ||
                !ServerValidator.IsValidShadowsocksPassword(extra.SsMethod, server.Password))
                throw new MessageException(i18N.Translate("Check the Shadowsocks encryption method and password."));

            var shadowTlsTag = $"{tag}-shadowtls";
            var shadowTlsOutbound = new Dictionary<string, object?>
            {
                ["type"] = "shadowtls",
                ["tag"] = shadowTlsTag,
                ["server"] = dialAddress,
                ["server_port"] = server.Port,
                ["version"] = version,
                ["tls"] = BuildTls(server, fallbackToAddress: true)
            };
            if (version >= 2 && extra.ShadowTlsPassword.IsNotEmpty())
                shadowTlsOutbound["password"] = extra.ShadowTlsPassword;

            var ssOutbound = new Dictionary<string, object?>
            {
                ["type"] = "shadowsocks",
                ["tag"] = tag,
                ["method"] = ShadowsocksUtil.NormalizeCipherName(extra.SsMethod),
                ["password"] = server.Password,
                ["detour"] = shadowTlsTag
            };
            if (extra.Uot == true)
                ssOutbound["udp_over_tcp"] = true;

            SetDialOptions(shadowTlsOutbound);
            if (extra.Udp == false) ssOutbound["network"] = "tcp";
            return [ssOutbound, shadowTlsOutbound];
        }

        if (server.ConfigType == EConfigType.SSH)
        {
            var ssh = new Dictionary<string, object?>
            {
                ["type"] = "ssh",
                ["tag"] = tag,
                ["server"] = dialAddress,
                ["server_port"] = server.Port,
                ["user"] = server.Username
            };
            if (server.Password.IsNotEmpty())
                ssh["password"] = server.Password;
            if (extra.SshPrivateKey.IsNotEmpty())
                ssh["private_key"] = ServerValidator.NormalizeSshPrivateKey(extra.SshPrivateKey);
            if (extra.SshPrivateKeyPassphrase.IsNotEmpty())
                ssh["private_key_passphrase"] = extra.SshPrivateKeyPassphrase;
            if (ServerValidator.SplitSshValues(extra.SshHostKey) is { Count: > 0 } hostKeys)
                ssh["host_key"] = hostKeys;
            if (ServerValidator.SplitSshValues(extra.SshHostKeyAlgorithms) is { Count: > 0 } algorithms)
                ssh["host_key_algorithms"] = algorithms;
            if (extra.SshClientVersion.IsNotEmpty())
                ssh["client_version"] = extra.SshClientVersion.Trim();

            SetDialOptions(ssh);
            return [ssh];
        }

        var tls = BuildTls(server);

        if (server.ConfigType == Enums.EConfigType.MASQUE)
        {
            var endpoint = new Dictionary<string, object?>
            {
                ["type"] = "masque-client",
                ["tag"] = tag,
                ["server"] = dialAddress,
                ["server_port"] = server.Port,
                ["username"] = server.Username,
                ["password"] = server.Password,
                ["path"] = extra.MasquePath.IsNullOrEmpty() ? null : extra.MasquePath,
                ["tls"] = tls
            };
            var headers = BuildHeaders(extra.MasqueHeaders);
            if (headers.Count > 0) endpoint["headers"] = headers;
            SetDialOptions(endpoint);
            return [endpoint];
        }

        var outbound = new Dictionary<string, object?>
        {
            ["tag"] = tag,
            ["server"] = dialAddress,
            ["server_port"] = server.Port,
            ["tls"] = tls
        };

        switch (server.ConfigType)
        {
            case EConfigType.SOCKS:
            case EConfigType.HTTP:
                outbound["type"] = server.ConfigType == EConfigType.HTTP ? "http" : "socks";
                outbound["username"] = server.Username;
                outbound["password"] = server.Password;
                if (server.ConfigType == EConfigType.HTTP)
                {
                    var headers = BuildHeaders(extra.HttpHeaders);
                    if (headers.Count > 0) outbound["headers"] = headers;
                }
                else
                {
                    outbound.Remove("tls");
                    if (extra.Uot == true) outbound["udp_over_tcp"] = true;
                }
                break;
            case EConfigType.VLESS:
            case EConfigType.VMess:
            case EConfigType.Trojan:
                ConfigureV2rayProtocol(outbound, server, serverAddress);
                break;
            case EConfigType.Shadowsocks:
                ConfigureShadowsocks(outbound, server);
                break;
            case EConfigType.Hysteria2:
                ConfigureHysteria(outbound, server);
                break;
            case EConfigType.TUIC:
                outbound["type"] = "tuic";
                outbound["uuid"] = server.Username;
                outbound["password"] = server.Password;
                outbound["congestion_control"] = extra.CongestionControl.IsNullOrEmpty() ? "bbr" : extra.CongestionControl;
                if (extra.TuicHeartbeatMs is { } heartbeat)
                    outbound["heartbeat"] = heartbeat.ToString(CultureInfo.InvariantCulture) + "ms";
                if (extra.TuicUdpOverStream == true) outbound["udp_over_stream"] = true;
                else if (extra.TuicUdpRelayMode.IsNotEmpty()) outbound["udp_relay_mode"] = extra.TuicUdpRelayMode;
                if (extra.TuicReduceRtt == true) outbound["zero_rtt_handshake"] = true;
                if (extra.TuicDisableSni == true && tls != null) tls["disable_sni"] = true;
                break;
            case Enums.EConfigType.AnyTLS:
                outbound["type"] = "anytls";
                outbound["password"] = server.Password;
                if (extra.AnyTlsIdleSessionCheckIntervalSeconds is { } checkInterval)
                    outbound["idle_session_check_interval"] = checkInterval.ToString(CultureInfo.InvariantCulture) + "s";
                if (extra.AnyTlsIdleSessionTimeoutSeconds is { } timeout)
                    outbound["idle_session_timeout"] = timeout.ToString(CultureInfo.InvariantCulture) + "s";
                if (extra.AnyTlsMinIdleSession is { } minIdle) outbound["min_idle_session"] = minIdle;
                break;
            case Enums.EConfigType.Naive:
                outbound["type"] = "naive";
                outbound["username"] = server.Username;
                outbound["password"] = server.Password;
                if (extra.NaiveQuic == true)
                {
                    outbound["quic"] = true;
                    if (extra.CongestionControl.IsNotEmpty()) outbound["quic_congestion_control"] = extra.CongestionControl;
                }
                if (extra.InsecureConcurrency is > 0) outbound["insecure_concurrency"] = extra.InsecureConcurrency;
                if (extra.Uot == true) outbound["udp_over_tcp"] = true;
                break;
            default:
                throw new MessageException(i18N.TranslateFormat("Unknown sing-box node type {0}.", server.ConfigType));
        }

        SetDialOptions(outbound);
        if (extra.Udp == false && server.ConfigType is EConfigType.SOCKS or EConfigType.VLESS or EConfigType.VMess or
            EConfigType.Trojan or EConfigType.Shadowsocks or EConfigType.Hysteria2 or EConfigType.TUIC)
            outbound["network"] = "tcp";
        return [outbound];
    }

    private static void ConfigureV2rayProtocol(Dictionary<string, object?> outbound, Server server, string? serverAddress = null)
    {
        var extra = server.ProtoExtra;
        outbound["type"] = server.ConfigType.ToString().ToLowerInvariant();
        var transport = BuildTransport(server, serverAddress);
        if (transport != null)
            outbound["transport"] = transport;
        if (server.ConfigType == EConfigType.Trojan)
        {
            if (extra.Flow.IsNotEmpty() && extra.Flow != "none")
                throw new MessageException(i18N.Translate("Remove the unsupported flow setting from this sing-box Trojan node."));
            outbound["password"] = server.Password;
        }
        else
        {
            if (server.Password.IsNullOrWhiteSpace())
                throw new MessageException(i18N.TranslateFormat("The {0} node is missing a UUID.", server.ConfigType));
            outbound["uuid"] = Guid.TryParse(server.Password, out var id) ? id.ToString() : server.Password.GenerateUUIDv5();
            if (extra.PacketEncoding.IsNotEmpty())
                outbound["packet_encoding"] = extra.PacketEncoding switch
                {
                    "packet" => "packetaddr",
                    "none" => "",
                    _ => extra.PacketEncoding
                };
            if (server.ConfigType == EConfigType.VLESS)
            {
                if (extra.VlessEncryption.IsNotEmpty() && extra.VlessEncryption != "none")
                    throw new MessageException(i18N.Translate("sing-box does not support this VLESS encryption setting."));
                if (extra.Flow.IsNotEmpty() && extra.Flow != "none")
                    outbound["flow"] = extra.Flow;
            }
            else
            {
                outbound["security"] = extra.VmessSecurity.IsNullOrEmpty() ? "auto" : extra.VmessSecurity;
                outbound["alter_id"] = extra.AlterId ?? 0;
            }
        }
        if (server.ConfigType is EConfigType.VLESS or EConfigType.VMess && server.MuxEnabled == true)
        {
            throw new MessageException(i18N.Translate("Disable legacy V2Ray Mux for this sing-box node."));
        }
    }

    private static Dictionary<string, object?>? BuildTransport(Server server, string? serverAddress = null)
    {
        var network = server.Network?.Trim().ToLowerInvariant();
        var host = server.RequestHost?.Trim();
        var hasDialOverride = !string.IsNullOrWhiteSpace(serverAddress) &&
                              !string.IsNullOrWhiteSpace(server.Address) &&
                              !IPAddress.TryParse(server.Address.Trim(), out _);
        var fallbackHost = hasDialOverride ? server.Address.Trim() : null;
        var path = server.Path.IsNullOrEmpty() ? "/" : server.Path;
        switch (network)
        {
            case null or "" or "tcp" or "raw":
                if (server.HeaderType.IsNullOrEmpty() || server.HeaderType == "none")
                    return null;
                throw new MessageException(i18N.Translate("sing-box cannot preserve legacy TCP camouflage. Update the server transport."));
            case "ws":
                var options = SubscriptionTransport.WebSocketOptions(server);
                var ws = new Dictionary<string, object?> { ["type"] = "ws", ["path"] = options.Path };
                var headers = SubscriptionTransport.WebSocketHeaders(server, host.IsNotEmpty() ? host : fallbackHost);
                if (headers.Count > 0) ws["headers"] = headers;
                if (options.Size > 0) ws["max_early_data"] = options.Size;
                if (options.Header.IsNotEmpty()) ws["early_data_header_name"] = options.Header;
                return ws;
            case "httpupgrade":
                var upgrade = new Dictionary<string, object?>
                {
                    ["type"] = "httpupgrade", ["host"] = host.IsNotEmpty() ? host : fallbackHost ?? host, ["path"] = path
                };
                if (server.ProtoExtra.WsHeaders.IsNotEmpty())
                    upgrade["headers"] = SubscriptionTransport.WebSocketHeaders(server, null);
                return upgrade;
            case "http" or "h2":
                var httpHosts = Utils.Utils.String2List(host);
                if ((httpHosts == null || httpHosts.Count == 0) && fallbackHost != null)
                    httpHosts = [fallbackHost];
                return new() { ["type"] = "http", ["host"] = httpHosts, ["path"] = path };
            case "grpc":
                if (server.HeaderType == Constants.GrpcMultiMode || host.IsNotEmpty())
                    throw new MessageException(i18N.Translate("sing-box cannot preserve this gRPC multi or custom authority setting."));
                return new() { ["type"] = "grpc", ["service_name"] = server.Path ?? string.Empty };
            case "quic" when (host.IsNullOrEmpty() || host == "none")
                && (server.HeaderType.IsNullOrEmpty() || server.HeaderType == "none") && server.Path.IsNullOrEmpty():
                return new() { ["type"] = "quic" };
            default:
                throw new MessageException(i18N.TranslateFormat("sing-box does not support the {0} transport for this node. Update the server transport.", network));
        }
    }

    private static void ConfigureShadowsocks(Dictionary<string, object?> outbound, Server server)
    {
        var extra = server.ProtoExtra;
        outbound["type"] = "shadowsocks";
        outbound["method"] = ShadowsocksUtil.NormalizeCipherName(extra.SsMethod);
        outbound["password"] = server.Password;
        outbound.Remove("tls");
        var plugin = extra.SsPlugin;
        var options = extra.SsPluginOptions;
        if (plugin.IsNullOrEmpty())
        {
            var network = server.Network?.Trim().ToLowerInvariant();
            if (network is not (null or "" or "tcp" or "raw" or "ws" or "quic") ||
                (network == "quic" && (server.HeaderType.IsNotEmpty() && server.HeaderType != "none"
                    || server.RequestHost.IsNotEmpty() && server.RequestHost != "none" || server.Path.IsNotEmpty())))
                throw new MessageException(i18N.TranslateFormat("sing-box does not support the Shadowsocks transport {0}.", network));

            if (server.HeaderType == Constants.TcpHeaderHttp)
            {
                plugin = "obfs-local";
                options = $"obfs=http;obfs-host={server.RequestHost}";
            }
            else if (network is "ws" or "quic" || server.StreamSecurity == "tls")
            {
                plugin = "v2ray-plugin";
                options = $"mode={(network == "quic" ? "quic" : "websocket")};mux=0";
                if (server.RequestHost.IsNotEmpty()) options += $";host={server.RequestHost}";
                if (server.Path.IsNotEmpty() && network != "quic") options += $";path={server.Path}";
                if (server.StreamSecurity == "tls") options += ";tls";
            }
            else
            {
                BuildTransport(server);
            }
        }
        if (plugin.IsNotEmpty())
        {
            if (plugin is not ("obfs-local" or "v2ray-plugin"))
                throw new MessageException(i18N.TranslateFormat("sing-box does not support the Shadowsocks plugin {0}.", plugin));
            if (server.Cert.IsNotEmpty() || options?.Contains("certRaw=", StringComparison.OrdinalIgnoreCase) == true)
                throw new MessageException(i18N.Translate("The sing-box Shadowsocks plugin cannot preserve the custom TLS certificate."));
            outbound["plugin"] = plugin;
            outbound["plugin_opts"] = options;
        }
        if (extra.Uot == true) outbound["udp_over_tcp"] = true;
    }

    private static Dictionary<string, object?> BuildWireGuard(Server server, string tag = "proxy", string? serverAddress = null)
    {
        var dialAddress = string.IsNullOrWhiteSpace(serverAddress) ? server.Address : serverAddress;
        var extra = server.ProtoExtra;
        var addresses = Utils.Utils.String2List(extra.WgInterfaceAddress);
        if (addresses is not { Count: > 0 })
            throw new MessageException(i18N.Translate("The WireGuard node is missing a local interface address."));
        var peer = new Dictionary<string, object?>
        {
            ["address"] = dialAddress,
            ["port"] = server.Port,
            ["public_key"] = extra.WgPublicKey.IsNullOrEmpty() ? server.PublicKey : extra.WgPublicKey,
            ["pre_shared_key"] = extra.WgPresharedKey,
            ["allowed_ips"] = WireGuardConfig.AllowedIPs(extra.WgAllowedIPs) ?? ["0.0.0.0/0", "::/0"]
        };
        if (extra.WgPersistentKeepalive is { } keepalive)
            peer["persistent_keepalive_interval"] = keepalive;
        if (Utils.Utils.String2List(extra.WgReserved) is { Count: > 0 } reserved)
        {
            if (reserved.Count != 3 || reserved.Any(value => !byte.TryParse(value, out _)))
                throw new MessageException(i18N.Translate("WireGuard reserved must contain three values between 0 and 255."));
            peer["reserved"] = reserved.Select(int.Parse).ToArray();
        }

        return new()
        {
            ["type"] = "wireguard",
            ["tag"] = tag,
            ["address"] = addresses.Select(WireGuardConfig.InterfacePrefix).ToArray(),
            ["private_key"] = server.Password,
            ["mtu"] = extra.WgMtu is > 0 ? extra.WgMtu : 1280,
            ["peers"] = new[] { peer }
        };
    }

    private static void ConfigureHysteria(Dictionary<string, object?> outbound, Server server)
    {
        var extra = server.ProtoExtra;
        var defaults = Global.Settings.V2RayConfig.HysteriaItem;
        outbound["type"] = "hysteria2";
        outbound["password"] = server.Password;
        var up = extra.UpMbps ?? defaults.UpMbps;
        var down = extra.DownMbps ?? defaults.DownMbps;
        if (up > 0) outbound["up_mbps"] = up;
        if (down > 0) outbound["down_mbps"] = down;
        if (Utils.Utils.String2List(extra.Ports) is { Count: > 0 } ports)
        {
            outbound.Remove("server_port");
            outbound["server_ports"] = ports.Select(port =>
            {
                var range = port.Trim().Replace('-', ':');
                return range.Contains(':') ? range : $"{range}:{range}";
            }).ToArray();

            var (min, max) = Hysteria2Util.ResolveHopInterval(extra, defaults.HopInterval);
            outbound["hop_interval"] = $"{min.ToString(CultureInfo.InvariantCulture)}s";
            if (max is { } end)
                outbound["hop_interval_max"] = $"{end.ToString(CultureInfo.InvariantCulture)}s";
        }
        if (extra.BbrProfile.IsNotEmpty())
        {
            var normalizedBbr = extra.BbrProfile.Trim().ToLowerInvariant();
            if (!Constants.Hysteria2BbrProfiles.Contains(normalizedBbr))
                throw new MessageException(i18N.Translate("BBR profile must be standard, conservative, or aggressive."));
            outbound["bbr_profile"] = normalizedBbr;
        }
        if (extra.SalamanderPass.IsNotEmpty())
        {
            var type = extra.Obfs == "gecko" ? "gecko" : "salamander";
            var obfs = new Dictionary<string, object?> { ["type"] = type, ["password"] = extra.SalamanderPass };
            if (type == "gecko")
            {
                if (int.TryParse(extra.GeckoMinPacketSize, out var min)) obfs["min_packet_size"] = min;
                if (int.TryParse(extra.GeckoMaxPacketSize, out var max)) obfs["max_packet_size"] = max;
            }
            outbound["obfs"] = obfs;
        }
        if (extra.Hy2RealmUrl.IsNotEmpty())
            throw new MessageException(i18N.Translate("This Hysteria2 Realm configuration is missing separate credentials required by sing-box."));
    }

    private static Dictionary<string, object?>? BuildTls(Server server, bool fallbackToAddress = false)
    {
        var security = server.StreamSecurity?.Trim().ToLowerInvariant();
        var reality = security == Constants.StreamSecurityReality;
        var required = server.ConfigType is EConfigType.TUIC or EConfigType.AnyTLS or EConfigType.Naive
            or EConfigType.MASQUE or EConfigType.Hysteria2 or EConfigType.ShadowTLS;
        if (server.ConfigType == EConfigType.ShadowTLS && reality)
            throw new MessageException(i18N.Translate("ShadowTLS does not support REALITY."));
        if (security is not (null or "" or "none" or "tls" or "reality"))
            throw new MessageException(i18N.TranslateFormat("sing-box does not support TLS type {0}.", security));

        var certs = CertPemManager.ParsePemChain(server.Cert);
        if (server.CertSha.IsNotEmpty() && certs.Count == 0)
            throw new MessageException(i18N.Translate("sing-box 1.14.4 cannot pin the full certificate SHA-256. Import the corresponding PEM certificate."));
        if (!ServerValidator.CanPreserveEch(server, !reality && (required || security == "tls")))
            throw new MessageException(i18N.Translate("sing-box cannot preserve this custom ECH configuration."));
        if (!required && !reality && security != "tls")
        {
            if (certs.Count != 0)
                throw new MessageException(i18N.Translate("The node specifies a TLS certificate but TLS is disabled."));
            return null;
        }

        var host = Utils.Utils.String2List(server.RequestHost)?.FirstOrDefault()?.Trim();
        var tls = new Dictionary<string, object?>
        {
            ["enabled"] = true,
            ["server_name"] = server.Sni.IsNotEmpty() ? server.Sni : host ?? (fallbackToAddress ? server.Address : server.Address)
        };
        if (certs.Count > 0) tls["certificate"] = certs;
        if (server.ConfigType == EConfigType.Naive)
            return tls;

        if (!string.IsNullOrWhiteSpace(server.EchConfigList))
        {
            var echConfig = Convert.FromBase64String(server.EchConfigList);
            tls["ech"] = new { enabled = true, config = System.Security.Cryptography.PemEncoding.WriteString("ECH CONFIGS", echConfig).Split('\n') };
        }
        else if (server.EchEnabled)
        {
            var ech = new Dictionary<string, object?> { ["enabled"] = true };
            if (!string.IsNullOrWhiteSpace(server.EchQueryServerName))
                ech["query_server_name"] = server.EchQueryServerName;
            tls["ech"] = ech;
        }
        tls["insecure"] = !reality && certs.Count == 0 &&
            (server.AllowInsecure ?? Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure);
        if (server.GetAlpn() is { Count: > 0 } alpn) tls["alpn"] = alpn;
        if (reality)
        {
            if ((server.SpiderX.IsNotEmpty() && server.SpiderX != "/") || server.Mldsa65Verify.IsNotEmpty())
                throw new MessageException(i18N.Translate("sing-box cannot preserve this REALITY extension."));
            tls["reality"] = new Dictionary<string, object?>
            {
                ["enabled"] = true, ["public_key"] = server.PublicKey, ["short_id"] = server.ShortId ?? string.Empty
            };
        }

        var fp = reality ? ServerHelper.GetRealityFingerprint(server) : server.Fingerprint;
        if (fp.IsNotEmpty() && fp != "none")
            tls["utls"] = new { enabled = true, fingerprint = fp };
        return tls;
    }

    internal static Dictionary<string, List<string>> BuildHeaders(string? value)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (value.IsNullOrWhiteSpace()) return result;

        char[] separators = value.Contains('\r') || value.Contains('\n') ? ['\r', '\n'] : [';', '|'];
        foreach (var line in value.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0) continue;
            var name = line[..separator].Trim();
            var headerValue = line[(separator + 1)..].Trim();
            if (!result.TryGetValue(name, out var values))
            {
                values = [];
                result[name] = values;
            }
            values.Add(headerValue);
        }
        return result;
    }

    internal static string FindExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(Global.NetchDir, "bin", "sing-box.exe"),
            Path.Combine(Global.NetchDir, "bin", "sing_box", "sing-box.exe")
        };
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }
}
