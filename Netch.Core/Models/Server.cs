using Netch.Enums;
using Netch.Servers;
using Netch.Utils;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace Netch.Models;

public abstract class Server : ICloneable
{
    /// <summary>
    ///     延迟
    /// </summary>
    [JsonIgnore]
    public int Delay { get; private set; } = DelayStatus.Untested;

    [JsonIgnore]
    public DelayTestMode? LastDelayMode { get; private set; }

    internal int SetDelay(int delay, DelayTestMode? mode = null)
    {
        LastDelayMode = delay == DelayStatus.Untested ? null : mode;
        return Delay = delay;
    }

    /// <summary>
    ///     稳定标识，场景按它引用节点；订阅更新时由 <see cref="SubscriptionUtil" /> 沿用
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    ///     组
    /// </summary>
    public string Group { get; set; } = Constants.DefaultGroup;

    public int ConfigVersion { get; set; }
    public string Subid { get; set; }
    public bool IsSub { get; set; } = true;
    public int? PreSocksPort { get; set; }
    public bool DisplayLog { get; set; } = true;
    public string Remarks { get; set; }
    public string Address { get; set; }
    public int Port { get; set; }
    public string Password { get; set; }
    public string Username { get; set; }
    public string Network { get; set; }
    public string HeaderType { get; set; }
    public string RequestHost { get; set; }
    public string Path { get; set; }
    public string StreamSecurity { get; set; }
    public bool? AllowInsecure { get; set; }
    public string Sni { get; set; }
    public string Alpn { get; set; } = string.Empty;
    public string Fingerprint { get; set; }
    public string PublicKey { get; set; }
    public string ShortId { get; set; }
    public string SpiderX { get; set; }
    public string Mldsa65Verify { get; set; }
    public string Extra { get; set; }
    public bool? MuxEnabled { get; set; }
    public string Cert { get; set; }
    public string CertSha { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EchEnabled { get; set; }
    public string? EchQueryServerName { get; set; }
    public string EchConfigList { get; set; }
    public string EchForceQuery { get; set; }

    public ProtocolExtraItem ProtoExtra { get; set; } = new ProtocolExtraItem();

    /// <summary>
    ///     倍率
    /// </summary>
    public double Rate { get; } = 1.0;

    /// <summary>
    ///     代理类型
    /// </summary>
    [JsonPropertyOrder(int.MinValue)]
    public abstract EConfigType ConfigType { get; }

    public object Clone()
    {
        return MemberwiseClone();
    }

    /// <summary>
    ///     获取备注
    /// </summary>
    /// <returns>备注</returns>
    public override string ToString()
    {
        var remark = string.IsNullOrWhiteSpace(Remarks) ? $"{Address}:{Port}" : Remarks;

        var shortName = ServerHelper.GetUtilByTypeName(ConfigType.ToString()).ShortName;

        return $"[{shortName}][{Group}] {remark}";
    }

    public abstract string MaskedData();

    public bool SupportsTcpPreScreen()
    {
        if (ConfigType is EConfigType.Hysteria2 or EConfigType.TUIC or EConfigType.WireGuard or EConfigType.MASQUE
            or EConfigType.ShadowQUIC or EConfigType.AmneziaWG or EConfigType.ExternalCli)
            return false;

        if (ConfigType == EConfigType.Naive && ProtoExtra.NaiveQuic == true)
            return false;

        if (ConfigType == EConfigType.TrustTunnel && ProtoExtra.TrustTunnelQuic == true)
            return false;

        if (ConfigType == EConfigType.Mieru && string.Equals(ProtoExtra.MieruTransport?.Trim(), "UDP", StringComparison.OrdinalIgnoreCase))
            return false;

        if (GetNetwork() is "quic" or "kcp" or "hysteria")
            return false;

        if (ConfigType == EConfigType.Shadowsocks &&
            ProtoExtra.SsPluginOptions?.Split(';', StringSplitOptions.TrimEntries)
                .Contains("mode=quic", StringComparer.OrdinalIgnoreCase) == true)
            return false;

        return true;
    }

    /// <summary>
    ///     测试延迟
    /// </summary>
    /// <returns>延迟</returns>
    public Task<int> PingAsync() => PingAsync(CancellationToken.None);

    public async Task<int> PingAsync(CancellationToken ct)
    {
        if (ConfigType == EConfigType.ExternalCli)
            return SetDelay(DelayStatus.Untested);

        var mode = Global.Settings.DelayTestMode == DelayTestMode.ICMPing ? DelayTestMode.ICMPing : DelayTestMode.TCPing;

        try
        {
            var timeout = Math.Clamp(Global.Settings.DelayTestTimeout, Constants.MinDelayTestTimeout, Constants.MaxDelayTestTimeout);
            var ips = await DnsUtils.LookupAllAsync(Address, dns: Global.Settings.OutboundDNS, timeout: Math.Min(timeout, 3000), ct: ct);
            if (ips.Length == 0)
                return SetDelay(DelayStatus.DnsFailed, mode);

            var delay = await DelayTestHelper.ProbeRawEndpointAsync(ips, Port, timeout, mode == DelayTestMode.ICMPing, ct);
            return SetDelay(delay, mode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return SetDelay(DelayStatus.Unreachable, mode);
        }
    }

    public List<string>? GetAlpn()
    {
        return Alpn.IsNullOrEmpty() ? null : Utils.Utils.String2List(Alpn);
    }

    public string GetNetwork()
    {
        if (Network.IsNullOrEmpty())
        {
            return Constants.DefaultNetwork;
        }

        var network = Network.TrimEx().ToLowerInvariant() switch
        {
            "raw" => nameof(ETransport.tcp),
            "splithttp" => nameof(ETransport.xhttp),
            var value => value
        };

        return Constants.Networks.Contains(network) ? network : Constants.DefaultNetwork;
    }
}

public record ProtocolExtraItem
{
    public bool? Udp { get; set; }
    public bool? TcpFastOpen { get; set; }
    public bool? MultiPathTcp { get; set; }
    public string? PacketEncoding { get; set; }
    public bool? RealitySupportX25519Mlkem768 { get; set; }
    // Native Clash XHTTP options use the same JSON as Xray extra but prefer Mihomo when supported.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PreferMihomoXhttp { get; set; }
    public string? GrpcUserAgent { get; set; }
    public string? WsHeaders { get; set; }
    public int? WsEarlyData { get; set; }
    public string? WsEarlyDataHeader { get; set; }
    public bool? WsUpgradeFastOpen { get; set; }
    public NodeKcpOptions? Kcp { get; set; }
    // TCP HTTP camouflage keeps the first path and Host on Server. Other values use one line per entry.
    public string? TcpHttpMethod { get; set; }
    public string? TcpHttpExtraPaths { get; set; }
    public string? TcpHttpHeaders { get; set; }

    // sing-box common
    public bool? Uot { get; set; }
    public string? CongestionControl { get; set; }

    // HTTP / MASQUE headers are stored as one header per line: Name: Value
    public string? HttpHeaders { get; set; }

    // vmess
    public int? AlterId { get; set; }
    public string? VmessSecurity { get; set; }

    // vless
    public string? Flow { get; set; }
    public string? VlessEncryption { get; set; }
    
    // SS
    public string? SsMethod { get; set; }
    public string? SsPlugin { get; set; }
    public string? SsPluginOptions { get; set; }
    public string? SsPluginHeaders { get; set; }

    // wireguard
    public string? WgPublicKey { get; set; }
    public string? WgPresharedKey { get; set; }
    public string? WgInterfaceAddress { get; set; }
    public string? WgReserved { get; set; }
    public int? WgMtu { get; set; }
    public string? WgAllowedIPs { get; set; }
    public int? WgPersistentKeepalive { get; set; }
    public string? WgDns { get; set; }

    // hysteria2
    /// <summary>
    /// 混淆类型,支持 none、salamander、gecko
    /// </summary>
    public string Obfs { get; set; } = Constants.None;
    public string? SalamanderPass { get; set; }
    public int? UpMbps { get; set; }
    public int? DownMbps { get; set; }
    public string? Ports { get; set; }
    public string? HopInterval { get; set; }
    public string? Hy2RealmUrl { get; set; }
    public string? GeckoMinPacketSize { get; set; }
    public string? GeckoMaxPacketSize { get; set; }
    public string? HopIntervalMax { get; set; }
    public string? BbrProfile { get; set; }

    // tuic
    public string? TuicUdpRelayMode { get; set; }
    public bool? TuicReduceRtt { get; set; }
    public bool? TuicDisableSni { get; set; }
    public int? TuicHeartbeatMs { get; set; }
    public bool? TuicUdpOverStream { get; set; }
    public int? TuicUdpOverStreamVersion { get; set; }

    // AnyTLS
    public int? AnyTlsIdleSessionCheckIntervalSeconds { get; set; }
    public int? AnyTlsIdleSessionTimeoutSeconds { get; set; }
    public int? AnyTlsMinIdleSession { get; set; }

    // NaiveProxy
    public int? InsecureConcurrency { get; set; }
    public bool? NaiveQuic { get; set; }

    // MASQUE
    public string? MasquePath { get; set; }
    public string? MasqueHeaders { get; set; }

    // ShadowTLS
    public int? ShadowTlsVersion { get; set; }
    public string? ShadowTlsPassword { get; set; }

    // SSH
    public string? SshPrivateKey { get; set; }
    public string? SshPrivateKeyPassphrase { get; set; }
    public string? SshHostKey { get; set; }
    public string? SshHostKeyAlgorithms { get; set; }
    public string? SshClientVersion { get; set; }

    // TrustTunnel
    public bool? TrustTunnelQuic { get; set; }
    public bool? TrustTunnelHealthCheck { get; set; }
    public string? TrustTunnelNameCertVerify { get; set; }
    public int? TrustTunnelMaxConnections { get; set; }
    public int? TrustTunnelMinStreams { get; set; }
    public int? TrustTunnelMaxStreams { get; set; }

    // Mieru
    public string? MieruProfile { get; set; }
    public int? MieruMtu { get; set; }
    public string? MieruTransport { get; set; }
    public string? MieruPortRange { get; set; }
    // Protobuf enum zero and an omitted option both mean to use the Mieru default.
    public string? MieruMultiplexing
    {
        get;
        set => field = string.Equals(value?.Trim(), "MULTIPLEXING_DEFAULT", StringComparison.OrdinalIgnoreCase) ? null : value;
    }
    public string? MieruHandshakeMode
    {
        get;
        set => field = string.Equals(value?.Trim(), "HANDSHAKE_DEFAULT", StringComparison.OrdinalIgnoreCase) ? null : value;
    }
    public string? MieruTrafficPattern { get; set; }

    // ShadowQUIC
    public string? ShadowQuicVersions { get; set; }
    public bool? ShadowQuicUdpOverStream { get; set; }
    public bool? ShadowQuicZeroRtt { get; set; }
    public int? ShadowQuicKeepAliveInterval { get; set; }
    public int? ShadowQuicCwnd { get; set; }
    public int? ShadowQuicMaxDatagramFrameSize { get; set; }
    public int? ShadowQuicMaxOpenStreams { get; set; }
    public int? ShadowQuicRecvWindowConn { get; set; }
    public int? ShadowQuicRecvWindow { get; set; }
    public bool? ShadowQuicDisableMtuDiscovery { get; set; }

    // AmneziaWG
    public int? AwgVersion { get; set; }
    public int? AwgJc { get; set; }
    public int? AwgJmin { get; set; }
    public int? AwgJmax { get; set; }
    public int? AwgS1 { get; set; }
    public int? AwgS2 { get; set; }
    public int? AwgS3 { get; set; }
    public int? AwgS4 { get; set; }
    public string? AwgH1 { get; set; }
    public string? AwgH2 { get; set; }
    public string? AwgH3 { get; set; }
    public string? AwgH4 { get; set; }
    public string? AwgI1 { get; set; }
    public string? AwgI2 { get; set; }
    public string? AwgI3 { get; set; }
    public string? AwgI4 { get; set; }
    public string? AwgI5 { get; set; }
    public string? AwgHeaderProtectionKey { get; set; }
    public string? AwgContentPaddingAddition { get; set; }
    public string? AwgRekeyAfterTime { get; set; }
    public string? AwgRekeyTimeout { get; set; }
    public string? AwgRejectAfterTime { get; set; }
    public string? AwgKeepaliveTimeout { get; set; }
    public string? AwgMaxHandshakeAttempts { get; set; }
    public bool? AwgRandomTrailers { get; set; }
    public bool? AwgDisableCookies { get; set; }

    // Custom outbound compatibility marker used by v2rayN profiles.
    public bool? IsSingboxEndpoint { get; set; }

    // ExternalCli & protocol custom core override
    public string? CliExecutable { get; set; }
    public string? CliArguments { get; set; }
    public string? CustomCoreId { get; set; }

    // group profile
    public string? GroupType { get; set; }
    public string? ChildItems { get; set; }
    public string? SubChildItems { get; set; }
    public string? Filter { get; set; }
}

public static class ServerExtension
{
    public static async Task<string> AutoResolveHostnameAsync(this Server server, AddressFamily inet = AddressFamily.Unspecified)
    {
        var address = await DnsUtils.LookupAsync(server.Address, inet, dns: Global.Settings.OutboundDNS);
        return address?.ToString() ?? throw new MessageException(i18N.Translate("Lookup Server hostname failed"));
    }

    public static bool IsInGroup(this Server server)
    {
        return server.Group is not Constants.DefaultGroup;
    }
}
