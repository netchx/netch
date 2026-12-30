using System.Globalization;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;

namespace Netch.Utils;

/// <summary>
///     Shared node-editor defaults, normalization, and validation rules.
/// </summary>
public static class ServerEditorHelper
{
    private static readonly string[] WizardFeaturedProtocolNames =
    [
        nameof(EConfigType.SOCKS),
        nameof(EConfigType.Shadowsocks),
        nameof(EConfigType.ShadowsocksR),
        nameof(EConfigType.AnyTLS),
        nameof(EConfigType.VLESS)
    ];

    public static IReadOnlyList<IServerUtil> GetOrderedProtocols() =>
        ServerHelper.ServerUtilDictionary.Values
            .OrderBy(util => util.Priority)
            .ThenBy(util => util.TypeName, StringComparer.Ordinal)
            .ToArray();

    public static (IReadOnlyList<IServerUtil> Featured, IReadOnlyList<IServerUtil> More) GetWizardManualProtocols()
    {
        var ordered = GetOrderedProtocols();
        var byName = ordered.ToDictionary(util => util.TypeName, StringComparer.OrdinalIgnoreCase);
        var featured = new List<IServerUtil>(WizardFeaturedProtocolNames.Length);
        var featuredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in WizardFeaturedProtocolNames)
        {
            if (byName.TryGetValue(name, out var util) && featuredSet.Add(util.TypeName))
                featured.Add(util);
        }

        var more = ordered.Where(util => !featuredSet.Contains(util.TypeName)).ToArray();
        return (featured, more);
    }

    public static Server CreateDefault(IServerUtil util)
    {
        ArgumentNullException.ThrowIfNull(util);
        if (NodeJson.Default.GetTypeInfo(util.ServerType)?.CreateObject?.Invoke() is not Server server)
            throw new InvalidOperationException($"Could not create server for {util.TypeName}.");

        switch (server.ConfigType)
        {
            case EConfigType.Trojan:
                server.StreamSecurity = Constants.StreamSecurity;
                server.Network = Constants.DefaultNetwork;
                break;
            case EConfigType.VLESS:
                server.MuxEnabled = false;
                server.Network = Constants.DefaultNetwork;
                server.ProtoExtra.VlessEncryption = Constants.None;
                break;
            case EConfigType.VMess:
                server.MuxEnabled = false;
                server.Network = Constants.DefaultNetwork;
                server.ProtoExtra.VmessSecurity = Constants.DefaultSecurity;
                server.ProtoExtra.AlterId = 0;
                break;
            case EConfigType.Hysteria2:
                server.StreamSecurity = Constants.StreamSecurity;
                server.ProtoExtra.Obfs = Constants.None;
                break;
            case EConfigType.Shadowsocks:
                server.ProtoExtra.SsMethod = Constants.SsCiphers[0];
                break;
            case EConfigType.ShadowTLS:
                server.StreamSecurity = Constants.StreamSecurity;
                server.ProtoExtra.SsMethod = Constants.SsCiphers[0];
                server.ProtoExtra.ShadowTlsVersion = 3;
                break;
            case EConfigType.SSH:
                server.Port = 22;
                break;
            case EConfigType.TrustTunnel:
                server.Port = 443;
                server.StreamSecurity = Constants.StreamSecurity;
                server.ProtoExtra.TrustTunnelHealthCheck = true;
                break;
            case EConfigType.Mieru:
                server.ProtoExtra.MieruTransport = "TCP";
                server.ProtoExtra.MieruMultiplexing = "MULTIPLEXING_LOW";
                server.ProtoExtra.MieruHandshakeMode = "HANDSHAKE_STANDARD";
                break;
            case EConfigType.ShadowQUIC:
                server.Port = 443;
                server.Alpn = "h3";
                server.ProtoExtra.ShadowQuicVersions = "v1";
                server.ProtoExtra.CongestionControl = "cubic";
                break;
            case EConfigType.AmneziaWG:
                server.ProtoExtra.WgMtu = 1280;
                break;
            case EConfigType.ExternalCli:
                server.Address = "127.0.0.1";
                server.Port = 1080;
                break;
        }

        return server;
    }

    public static void ResetShadowsocksTransport(Server server)
    {
        ArgumentNullException.ThrowIfNull(server);
        server.Network = Constants.DefaultNetwork;
        server.HeaderType = string.Empty;
        server.RequestHost = string.Empty;
        server.Path = string.Empty;
        server.StreamSecurity = Constants.None;
    }

    public static bool HasTlsEditor(EConfigType protocol) =>
        protocol != EConfigType.Shadowsocks && ServerValidator.SupportsTls(protocol);

    public static void PrepareForSave(Server server, bool resetShadowsocksTransport = false)
    {
        ArgumentNullException.ThrowIfNull(server);
        var extra = server.ProtoExtra;
        var protocol = server.ConfigType;

        switch (protocol)
        {
            case EConfigType.Hysteria2:
                server.StreamSecurity = Constants.StreamSecurity;
                if (extra.Obfs == Constants.None)
                    extra.SalamanderPass = string.Empty;
                if (extra.Obfs != "gecko")
                {
                    extra.GeckoMinPacketSize = string.Empty;
                    extra.GeckoMaxPacketSize = string.Empty;
                }
                if (string.IsNullOrWhiteSpace(extra.Ports))
                {
                    extra.HopInterval = string.Empty;
                    extra.HopIntervalMax = string.Empty;
                }
                extra.BbrProfile = extra.BbrProfile?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(server.Cert))
                    server.CertSha = string.Empty;
                break;

            case EConfigType.Naive:
                server.StreamSecurity = Constants.StreamSecurity;
                Servers.NaiveUtil.ClearLegacyTlsOverrides(server);
                if (extra.NaiveQuic != true)
                    extra.CongestionControl = string.Empty;
                break;

            case EConfigType.TUIC:
            case EConfigType.AnyTLS:
                server.StreamSecurity = Constants.StreamSecurity;
                break;

            case EConfigType.MASQUE:
                server.StreamSecurity = Constants.StreamSecurity;
                NormalizeMultilineHeaders(extra.MasqueHeaders, value => extra.MasqueHeaders = value);
                break;

            case EConfigType.ShadowTLS:
                server.StreamSecurity = Constants.StreamSecurity;
                if (extra.ShadowTlsVersion is not (1 or 2 or 3))
                    extra.ShadowTlsVersion = 3;
                if (extra.ShadowTlsVersion == 1)
                    extra.ShadowTlsPassword = string.Empty;
                if (!string.IsNullOrEmpty(server.Cert))
                    server.CertSha = string.Empty;
                break;

            case EConfigType.SSH:
                server.StreamSecurity = string.Empty;
                server.Cert = string.Empty;
                server.CertSha = string.Empty;
                server.Sni = string.Empty;
                server.Alpn = string.Empty;
                server.Fingerprint = string.Empty;
                server.AllowInsecure = null;
                if (!string.IsNullOrWhiteSpace(extra.SshPrivateKey))
                    extra.SshPrivateKey = ServerValidator.NormalizeSshPrivateKey(extra.SshPrivateKey);
                break;

            case EConfigType.HTTP:
                NormalizeMultilineHeaders(extra.HttpHeaders, value => extra.HttpHeaders = value);
                break;

            case EConfigType.Shadowsocks:
                if (extra.SsPlugin != "v2ray-plugin")
                    server.AllowInsecure = null;
                if (extra.SsPlugin != "v2ray-plugin" || SubscriptionTransport.PluginMode(extra.SsPluginOptions) == "quic")
                    extra.SsPluginHeaders = null;
                if (resetShadowsocksTransport)
                    ResetShadowsocksTransport(server);
                break;

            case EConfigType.VLESS:
                if (string.IsNullOrWhiteSpace(extra.VlessEncryption))
                    extra.VlessEncryption = Constants.None;
                if (server.StreamSecurity is not (Constants.StreamSecurity or Constants.StreamSecurityReality) ||
                    server.GetNetwork() is not nameof(ETransport.tcp))
                    extra.Flow = string.Empty;
                break;

            case EConfigType.TrustTunnel:
                server.StreamSecurity = Constants.StreamSecurity;
                if (extra.TrustTunnelQuic != true)
                {
                    extra.CongestionControl = string.Empty;
                    extra.BbrProfile = string.Empty;
                }
                else
                {
                    extra.CongestionControl = extra.CongestionControl?.Trim().ToLowerInvariant();
                    extra.BbrProfile = extra.BbrProfile?.Trim().ToLowerInvariant();
                    if (extra.CongestionControl != "bbr")
                        extra.BbrProfile = string.Empty;
                }
                if (!string.IsNullOrWhiteSpace(server.Cert))
                    server.CertSha = string.Empty;
                break;

            case EConfigType.Mieru:
                ClearTlsFields(server);
                extra.MieruProfile = extra.MieruProfile?.Trim();
                extra.MieruTransport = string.IsNullOrWhiteSpace(extra.MieruTransport)
                    ? "TCP"
                    : extra.MieruTransport.Trim().ToUpperInvariant();
                extra.MieruMultiplexing = extra.MieruMultiplexing?.Trim().ToUpperInvariant();
                extra.MieruHandshakeMode = extra.MieruHandshakeMode?.Trim().ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(extra.MieruPortRange))
                {
                    extra.MieruPortRange = extra.MieruPortRange.Trim().Replace(':', '-');
                    if (ServerValidator.IsValidSinglePortRange(extra.MieruPortRange, out var startPort, out var endPort))
                    {
                        extra.MieruPortRange = $"{startPort.ToString(CultureInfo.InvariantCulture)}-{endPort.ToString(CultureInfo.InvariantCulture)}";
                        server.Port = startPort;
                    }
                }
                break;

            case EConfigType.ShadowQUIC:
                server.StreamSecurity = string.Empty;
                server.Cert = string.Empty;
                server.CertSha = string.Empty;
                server.Fingerprint = string.Empty;
                server.AllowInsecure = null;
                server.EchConfigList = string.Empty;
                server.EchForceQuery = string.Empty;
                if (!string.IsNullOrWhiteSpace(extra.ShadowQuicVersions))
                {
                    extra.ShadowQuicVersions = string.Join(",",
                        extra.ShadowQuicVersions
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(v => v.ToLowerInvariant())
                            .Distinct(StringComparer.Ordinal));
                }
                extra.CongestionControl = extra.CongestionControl?.Trim().ToLowerInvariant();
                extra.BbrProfile = extra.BbrProfile?.Trim().ToLowerInvariant();
                if (extra.CongestionControl != "bbr")
                    extra.BbrProfile = string.Empty;
                break;

            case EConfigType.AmneziaWG:
                ClearTlsFields(server);
                if (ServerValidator.TryNormalizeWireGuardReserved(extra.WgReserved, out var normalizedAwgReserved))
                    extra.WgReserved = normalizedAwgReserved;
                if (extra.AwgVersion == null && HasAwgV3Options(extra))
                    extra.AwgVersion = 3;
                if (extra.AwgVersion != 3)
                    ClearAwgV3Options(extra);
                break;

            case EConfigType.ExternalCli:
                ClearTlsFields(server);
                if (string.IsNullOrWhiteSpace(server.Address))
                    server.Address = "127.0.0.1";
                extra.CliExecutable = CustomCoreHelper.NormalizeExecutableInput(extra.CliExecutable);
                extra.CliArguments = CustomCoreHelper.NormalizeArgumentsInput(extra.CliArguments);
                extra.CustomCoreId = null;
                break;
        }

        if (protocol is EConfigType.VLESS or EConfigType.VMess or EConfigType.Trojan)
        {
            var network = server.GetNetwork();
            if (network == "tcp" && string.Equals(server.HeaderType?.Trim(), Constants.TcpHeaderHttp, StringComparison.OrdinalIgnoreCase))
                server.HeaderType = Constants.TcpHeaderHttp;
            if (network != nameof(ETransport.xhttp))
                server.Extra = string.Empty;
            if (string.IsNullOrWhiteSpace(server.Extra))
                extra.PreferMihomoXhttp = false;
            if (network != nameof(ETransport.grpc))
                extra.GrpcUserAgent = null;
            if (!SubscriptionTransport.IsTcpHttp(server))
            {
                extra.TcpHttpMethod = null;
                extra.TcpHttpExtraPaths = null;
                extra.TcpHttpHeaders = null;
            }
            if (network != nameof(ETransport.kcp))
                extra.Kcp = null;
            if (network is not ("ws" or "httpupgrade"))
            {
                extra.WsHeaders = null;
                extra.WsEarlyData = null;
                extra.WsEarlyDataHeader = null;
            }
            if (network != "httpupgrade")
                extra.WsUpgradeFastOpen = null;
        }

        if (server.StreamSecurity != Constants.StreamSecurity || !string.IsNullOrWhiteSpace(server.EchConfigList))
            server.EchEnabled = false;
        if (!server.EchEnabled)
            server.EchQueryServerName = null;

        if (HasTlsEditor(protocol) && server.StreamSecurity != Constants.StreamSecurity)
        {
            server.Cert = string.Empty;
            server.CertSha = string.Empty;
            server.EchConfigList = string.Empty;
            server.EchForceQuery = string.Empty;
        }

        if (protocol is EConfigType.VLESS or EConfigType.VMess or EConfigType.Trojan &&
            server.StreamSecurity != Constants.StreamSecurityReality)
        {
            server.PublicKey = string.Empty;
            extra.RealitySupportX25519Mlkem768 = null;
            server.ShortId = string.Empty;
            server.SpiderX = string.Empty;
            server.Mldsa65Verify = string.Empty;
        }

        if (protocol is EConfigType.HTTP or EConfigType.VLESS or EConfigType.VMess or EConfigType.Trojan &&
            server.StreamSecurity is not (Constants.StreamSecurity or Constants.StreamSecurityReality))
        {
            server.Sni = string.Empty;
            server.Alpn = string.Empty;
            server.Fingerprint = string.Empty;
            server.AllowInsecure = null;
        }
    }

    public static bool HasAwgV3Options(ProtocolExtraItem extra) =>
        !string.IsNullOrWhiteSpace(extra.AwgHeaderProtectionKey) ||
        !string.IsNullOrWhiteSpace(extra.AwgContentPaddingAddition) ||
        !string.IsNullOrWhiteSpace(extra.AwgRekeyAfterTime) ||
        !string.IsNullOrWhiteSpace(extra.AwgRekeyTimeout) ||
        !string.IsNullOrWhiteSpace(extra.AwgRejectAfterTime) ||
        !string.IsNullOrWhiteSpace(extra.AwgKeepaliveTimeout) ||
        !string.IsNullOrWhiteSpace(extra.AwgMaxHandshakeAttempts) ||
        extra.AwgRandomTrailers == true ||
        extra.AwgDisableCookies == true;

    public static void ClearAwgV3Options(ProtocolExtraItem extra)
    {
        extra.AwgHeaderProtectionKey = string.Empty;
        extra.AwgContentPaddingAddition = string.Empty;
        extra.AwgRekeyAfterTime = string.Empty;
        extra.AwgRekeyTimeout = string.Empty;
        extra.AwgRejectAfterTime = string.Empty;
        extra.AwgKeepaliveTimeout = string.Empty;
        extra.AwgMaxHandshakeAttempts = string.Empty;
        extra.AwgRandomTrailers = null;
        extra.AwgDisableCookies = null;
    }

    private static void ClearTlsFields(Server server)
    {
        server.StreamSecurity = string.Empty;
        server.Cert = string.Empty;
        server.CertSha = string.Empty;
        server.Sni = string.Empty;
        server.Alpn = string.Empty;
        server.Fingerprint = string.Empty;
        server.AllowInsecure = null;
        server.EchConfigList = string.Empty;
        server.EchForceQuery = string.Empty;
    }

    public static string? ValidateForSave(Server server, IServerUtil util)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(util);
        try
        {
            SubscriptionTransport.ValidateFields(server);
            // Address-dependent core checks and CLI templates need a complete endpoint.
            if (ServerValidator.Validate(server) is { } validationError)
                return validationError;
            var xhttp = XhttpOptions.ForServer(server);
            var core = Servers.CoreSelector.SelectCore(server, xhttp: xhttp);
            TransportCompatibility.Validate(server, core, xhttp: xhttp);
        }
        catch (SubscriptionParseException e)
        {
            return e.Kind == SubscriptionIssueKind.UnsupportedOption
                ? "The selected core cannot preserve the node's transport settings."
                : "Check the transport settings.";
        }
        return util.CheckServer(server) ? null : "Check the required protocol fields.";
    }

    // A subscription may replace the row objects while a menu or confirmation is open.
    // Resolve the selection inside the same configuration lock used by publication.
    public static Task AssignCoreAsync(IReadOnlyList<Server> selection, string? coreId)
    {
        var ids = selection.Select(s => s.Id).ToHashSet();
        var previous = new List<(Server Node, string? Core)>();
        return Configuration.ApplyChangeAsync(() =>
        {
            var builtIn = CustomCoreHelper.IsBuiltInCoreId(coreId);
            var core = builtIn ? null : CustomCoreHelper.FindById(coreId);
            if (!builtIn && !string.IsNullOrWhiteSpace(coreId) && core == null)
                throw new MessageException(i18N.Translate("The node changed. Reopen the editor and try again."));

            foreach (var node in Global.Settings.Server)
            {
                if (!ids.Contains(node.Id) || node.ConfigType == EConfigType.ExternalCli ||
                    core != null && node.ConfigType != core.Protocol)
                    continue;
                previous.Add((node, node.ProtoExtra.CustomCoreId));
                node.ProtoExtra.CustomCoreId = builtIn ? CustomCoreHelper.BuiltInCoreId : core?.Id;
            }
        }, () =>
        {
            foreach (var (node, original) in previous)
                node.ProtoExtra.CustomCoreId = original;
        });
    }

    public static Task DeleteNodesAsync(IReadOnlyList<Server> selection, Subscription? subscription = null)
    {
        var ids = selection.Select(s => s.Id).ToHashSet();
        var settings = Global.Settings;
        var index = -1;
        var removed = new List<(int Position, Server Node)>();
        return Configuration.ApplyChangeAsync(() =>
        {
            if (subscription != null)
            {
                index = settings.Subscription.IndexOf(subscription);
                if (index < 0)
                    return;
                settings.Subscription.RemoveAt(index);
            }

            var position = 0;
            settings.Server.RemoveAll(node =>
            {
                var remove = subscription == null ? ids.Contains(node.Id) :
                    node.IsSub && NodeGroupHelper.GroupEquals(node.Group, subscription.Remark);
                if (remove)
                    removed.Add((position, node));
                position++;
                return remove;
            });
        }, () =>
        {
            if (index >= 0 && subscription != null)
                settings.Subscription.Insert(index, subscription);
            foreach (var (position, node) in removed)
                settings.Server.Insert(position, node);
        });
    }

    public static Task SaveNodeAsync(Server server, Server? existing)
    {
        var nodes = Global.Settings.Server;
        if (existing == null)
        {
            server.Group = Constants.DefaultGroup;
            server.IsSub = false;
            return Configuration.ApplyChangeAsync(() => nodes.Add(server), () => nodes.Remove(server));
        }

        return Configuration.ApplyChangeAsync(() =>
        {
            var index = nodes.IndexOf(existing);
            if (index < 0)
                throw new MessageException(i18N.Translate("The node changed. Reopen the editor and try again."));
            nodes[index] = server;
        }, () =>
        {
            var index = nodes.IndexOf(server);
            if (index >= 0)
                nodes[index] = existing;
        });
    }

    private static void NormalizeMultilineHeaders(string? headers, Action<string> assign)
    {
        if (!string.IsNullOrWhiteSpace(headers) && !headers.Contains('\n') && !headers.Contains('\r'))
            assign(headers.Trim() + "\n");
    }
}
