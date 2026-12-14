using Netch.Enums;
using Netch.Models;
using Netch.Utils;
using System.Collections.Specialized;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Netch.Services;

public class ServerUtilBase
{
    private static readonly string[] _allowInsecureArray =
        ["insecure", "allowInsecure", "allow_insecure", "allow-insecure", "skip-cert-verify", "skipCertVerify", "skip_cert_verify"];

    protected static bool IsCertificateFlag(string key) => _allowInsecureArray.Contains(key, StringComparer.OrdinalIgnoreCase);

    protected static string GetIpv6(string address) => ProxyUri.Host(address);

    // Hysteria2 and V2Ray clients accept both spellings, TUIC uses an underscore.
    private static void AddCertificateFlags(ShareUriBuilder query, Server server)
    {
        query.AddFlag("insecure", server.AllowInsecure);
        if (server.ConfigType is EConfigType.VLESS or EConfigType.Trojan or EConfigType.Hysteria2)
            query.AddFlag("allowInsecure", server.AllowInsecure);
        else if (server.ConfigType == EConfigType.TUIC)
            query.AddFlag("allow_insecure", server.AllowInsecure);
    }

    private protected static ShareUriBuilder TlsQuery(Server server)
    {
        var query = new ShareUriBuilder(server);
        query.Add("sni", server.Sni);
        if (server.ConfigType == EConfigType.Naive) return query;

        query.Add("alpn", server.Alpn);
        if (server.Fingerprint != Constants.None) query.Add("fp", server.Fingerprint);
        AddCertificateFlags(query, server);
        if (server.ConfigType != EConfigType.Hysteria2 && ServerValidator.SupportsStaticEch(server.ConfigType) &&
            !string.IsNullOrWhiteSpace(server.EchConfigList))
            query.Add("ech", server.EchConfigList);
        return query;
    }

    protected static string V2RayShareLink(Server server)
    {
        var query = new ShareUriBuilder(server);
        var extra = server.ProtoExtra;
        var vless = server.ConfigType == EConfigType.VLESS;
        if (vless)
            query.Add("encryption", string.IsNullOrWhiteSpace(extra.VlessEncryption) ? Constants.None : extra.VlessEncryption);
        if (!string.IsNullOrWhiteSpace(extra.Flow)) query.Add("flow", extra.Flow);

        query.Add("security", vless && server.StreamSecurity.IsNullOrEmpty() ? Constants.None : server.StreamSecurity);
        query.Add("sni", server.Sni);
        query.Add("fp", server.Fingerprint);
        query.Add("pbk", server.PublicKey);
        if (extra.RealitySupportX25519Mlkem768 is { } hybrid)
            query.Add("support-x25519mlkem768", hybrid ? "true" : "false");
        query.Add("sid", server.ShortId);
        query.Add("spx", server.SpiderX);
        query.Add("pqv", server.Mldsa65Verify);
        if (server.StreamSecurity is Constants.StreamSecurity or Constants.StreamSecurityReality)
            query.Add("alpn", server.Alpn);
        if (server.StreamSecurity == Constants.StreamSecurity)
            AddCertificateFlags(query, server);
        query.Add("ech", server.EchConfigList);
        query.Add("echForceQuery", server.EchForceQuery);
        query.Add("pcs", server.CertSha);

        AddTransportQuery(query, server);
        return query.BuildWithToken(server.Password);
    }

    // Use the same aliases in both directions. Keep unknown values visible to
    // validation instead of falling back to TCP and losing transport options.
    private static string NormalizeTransport(string? network) => network?.Trim().ToLowerInvariant() switch
    {
        null or "" or "raw" => "tcp",
        "websocket" => "ws",
        "mkcp" => "kcp",
        "splithttp" => "xhttp",
        "http" => "h2",
        var value => value
    };

    private static void AddTransportQuery(ShareUriBuilder query, Server server)
    {
        var extra = server.ProtoExtra;
        var network = NormalizeTransport(server.Network);
        query.Add("type", network == "h2" ? "http" : network);
        query.Add("packetEncoding", extra.PacketEncoding);
        query.AddFlag("udp", extra.Udp);
        if (extra.TcpFastOpen == true) query.Add("tfo", "1");
        if (extra.MultiPathTcp == true) query.Add("mptcp", "1");

        var header = server.HeaderType.IsNotEmpty() ? server.HeaderType : Constants.None;
        void AddHostAndPath()
        {
            query.Add("host", server.RequestHost);
            query.Add("path", server.Path);
        }

        switch (network)
        {
            case "tcp":
                query.Add("headerType", header);
                if (header == Constants.TcpHeaderHttp) query.Add("method", extra.TcpHttpMethod);
                AddHostAndPath();
                break;
            case "kcp":
                query.Add("headerType", header);
                query.AddNumber("mtu", extra.Kcp?.Mtu);
                query.AddNumber("tti", extra.Kcp?.Tti);
                query.Add("host", server.RequestHost);
                query.Add("seed", server.Path);
                break;
            case "ws" or "httpupgrade":
                query.AddNumber("ed", extra.WsEarlyData, minimum: 1);
                query.Add("eh", extra.WsEarlyDataHeader);
                AddHostAndPath();
                break;
            case "xhttp":
                AddHostAndPath();
                if (Constants.XhttpMode.Contains(server.HeaderType)) query.Add("mode", server.HeaderType);
                query.Add("extra", FormatXhttpExtra(server.Extra, indented: false));
                break;
            case "h2":
                AddHostAndPath();
                break;
            case "quic":
                query.Add("headerType", header);
                query.Add("quicSecurity", server.RequestHost, includeEmpty: true);
                query.Add("key", server.Path, includeEmpty: true);
                break;
            case "grpc":
                query.Add("grpc-user-agent", extra.GrpcUserAgent);
                query.Add("authority", server.RequestHost);
                query.Add("serviceName", server.Path);
                if (header is Constants.GrpcGunMode or Constants.GrpcMultiMode) query.Add("mode", header);
                break;
        }
    }

    private static string FormatXhttpExtra(string? value, bool indented)
    {
        if (JsonUtils.ParseJson(value) is not { } node) return value ?? string.Empty;
        return JsonUtils.Serialize(node, new JsonSerializerOptions
        {
            WriteIndented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    protected static string ReadServerName(NameValueCollection query)
    {
        if (query["sni"] is { Length: > 0 } sni && query["servername"] is { Length: > 0 } name &&
            !string.Equals(sni, name, StringComparison.OrdinalIgnoreCase))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "sni", "Conflicting SNI and servername values.");
        return GetFirstQueryValue(query, "sni", "servername");
    }

    protected static void ResolveTlsQueryOnly(NameValueCollection query, Server item)
    {
        item.StreamSecurity = NormalizeSecurity(GetQueryValue(query, "security"));
        if (query["tls"] is { Length: > 0 } tls)
        {
            var mode = NormalizeTlsFlag(tls);
            if (item.StreamSecurity.IsNotEmpty() && mode != item.StreamSecurity)
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "tls", "Conflicting TLS and security modes.");
            item.StreamSecurity = mode;
        }
        var isV2Ray = item.ConfigType is EConfigType.VLESS or EConfigType.VMess or EConfigType.Trojan;
        if (item.StreamSecurity == Constants.StreamSecurityReality && !isV2Ray)
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "security", "This protocol cannot use REALITY.");
        if (!string.IsNullOrEmpty(query["vcn"]) && !isV2Ray)
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "vcn", "This protocol does not support a certificate name override.");
        item.Sni = ReadServerName(query);
        item.Alpn = GetQueryValue(query, "alpn");
        item.Fingerprint = GetQueryValue(query, "fp");
        item.PublicKey = GetQueryValue(query, "pbk");
        item.ShortId = GetQueryValue(query, "sid");
        item.SpiderX = GetQueryValue(query, "spx");
        item.Mldsa65Verify = GetQueryValue(query, "pqv");
        ReadRealityFlag(item, QueryAlias(query, "support-x25519mlkem768", "support_x25519mlkem768", "supportX25519Mlkem768"));
        item.EchConfigList = GetQueryValue(query, "ech");
        if (item.ConfigType is EConfigType.Hysteria2 or EConfigType.TUIC && item.EchConfigList is "0" or "1")
        {
            item.EchEnabled = item.EchConfigList == "1";
            item.EchConfigList = string.Empty;
        }
        item.EchForceQuery = GetFirstQueryValue(query, "echForceQuery", "ech_force_query");
        item.CertSha = GetQueryValue(query, "pcs");
        var pinKey = item.ConfigType switch
        {
            EConfigType.AnyTLS => "hpkp",
            EConfigType.Hysteria2 => "pinSHA256",
            _ => null
        };
        if (pinKey != null && query[pinKey] is { Length: > 0 } pin)
        {
            if (item.CertSha.IsNotEmpty() &&
                !string.Equals(ServerValidator.NormalizeCertificatePin(item.CertSha), ServerValidator.NormalizeCertificatePin(pin), StringComparison.OrdinalIgnoreCase))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, pinKey, "Conflicting certificate fingerprints.");
            item.CertSha = pin;
        }
        item.AllowInsecure = ParseAllowInsecure(query);
        item.ConfigVersion = 3;
    }

    protected static bool? ParseAllowInsecure(NameValueCollection query)
    {
        bool? result = null;
        foreach (var key in _allowInsecureArray)
        {
            if (query[key] is { Length: > 0 } raw)
                result = MergeAllowInsecure(result, raw, key);
        }
        return result;
    }

    protected static bool MergeAllowInsecure(bool? previous, string raw, string key)
    {
        if (ParseBoolFlag(raw) is not { } value || previous.HasValue && previous != value)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, key, "Invalid or conflicting certificate verification flags.");
        return value;
    }

    protected static bool? ParseBoolFlag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (trimmed == "1" || trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (trimmed == "0" || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
            return false;
        return null;
    }

    protected static bool? ParseUdpOverTcp(NameValueCollection query)
    {
        bool? enabled = null;
        foreach (var key in new[] { "uot", "udp-over-tcp", "udp_over_tcp", "udpOverTcp" })
        {
            if (query[key] is not { } raw)
                continue;
            // In URI flags both 1 and 2 enable UoT. A separate version field selects the wire protocol.
            var flag = raw.Trim() == "2" ? true : ParseBoolFlag(raw);
            if (!flag.HasValue || enabled.HasValue && enabled != flag)
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, key, "Invalid or conflicting UDP over TCP flags.");
            enabled = flag;
        }
        var version = QueryAlias(query, "udp-over-tcp-version", "udp_over_tcp_version", "udpOverTcpVersion",
            "uot-version", "uot_version", "uotVersion");
        if (version is not ("" or "2"))
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "udp-over-tcp-version",
                "Only UDP over TCP version 2 is supported.");
        return enabled;
    }

    protected static void ReadRealityFlag(Server item, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            item.ProtoExtra.RealitySupportX25519Mlkem768 = ParseBoolFlag(value)
                ?? throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "support-x25519mlkem768", "Expected a boolean.");
        if (item.StreamSecurity != Constants.StreamSecurityReality &&
            (item.PublicKey.IsNotEmpty() || item.ProtoExtra.RealitySupportX25519Mlkem768 == true))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "security", "REALITY parameters require REALITY security.");
    }

    protected static string QueryAlias(NameValueCollection query, params string[] keys)
    {
        var value = string.Empty;
        foreach (var key in keys)
        {
            if (query[key] is not { Length: > 0 } candidate)
                continue;
            if (value.Length > 0 && candidate != value)
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, keys[0], "Conflicting values for equivalent parameters.");
            value = candidate;
        }
        return value;
    }

    protected static int? ParseDuration(string? value, string field, bool milliseconds)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = value.AsSpan().Trim();
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number;

        // TUIC stores milliseconds, AnyTLS stores seconds. Never silently round a duration down.
        static SubscriptionParseException Invalid(string field) =>
            new(SubscriptionIssueKind.InvalidValue, field, "Expected a nonnegative duration in the supported range and precision.");
        decimal total = 0;
        while (!text.IsEmpty)
        {
            var index = 0;
            while (index < text.Length && (char.IsAsciiDigit(text[index]) || text[index] == '.'))
                index++;
            if (index == text.Length || !decimal.TryParse(text[..index], NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var amount) || amount > int.MaxValue * 1000L)
                throw Invalid(field);
            text = text[index..];
            var multiplier = text.StartsWith("ms", StringComparison.OrdinalIgnoreCase) ? 1 : char.ToLowerInvariant(text[0]) switch
            {
                's' => 1000,
                'm' => 60000,
                'h' => 3600000,
                _ => throw Invalid(field)
            };
            total += amount * multiplier;
            text = text[(multiplier == 1 ? 2 : 1)..];
        }
        if (!milliseconds)
            total /= 1000;
        return total <= int.MaxValue && total == decimal.Truncate(total) ? (int)total : throw Invalid(field);
    }

    protected static void ResolveUriQuery(NameValueCollection query, Server item)
    {
        ResolveTlsQueryOnly(query, item);

        var extra = item.ProtoExtra;
        bool? Flag(string key) => string.IsNullOrWhiteSpace(query[key]) ? null :
            ParseBoolFlag(query[key]) ?? throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, key, "Expected a boolean flag.");
        extra.Udp = Flag("udp");
        extra.TcpFastOpen = Flag("tfo");
        extra.MultiPathTcp = Flag("mptcp");
        if (QueryAlias(query, "grpc-user-agent", "grpc_user_agent", "grpcUserAgent") is { Length: > 0 } agent)
            extra.GrpcUserAgent = agent;
        if (item.ConfigType is EConfigType.VLESS or EConfigType.VMess)
            extra.PacketEncoding = SubscriptionTransport.PacketEncoding(query["packetEncoding"], Flag("packetAddr"), Flag("xudp"));

        ReadTransportQuery(query, item);
        if (query["method"] is { Length: > 0 } method)
        {
            if (!SubscriptionTransport.IsTcpHttp(item))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "method", "An HTTP method requires HTTP camouflage.");
            extra.TcpHttpMethod = method;
        }
        ReadKcpQuery(item, query["mtu"], query["tti"], QueryAlias(query, "fm", "finalmask"));
        ApplyCertificateName(item, query["vcn"], query["peer"]);
    }

    private static void ReadTransportQuery(NameValueCollection query, Server item)
    {
        item.Network = NormalizeTransport(query["type"]);

        switch (item.Network)
        {
            case "tcp" or "kcp":
                item.HeaderType = GetQueryValue(query, "headerType", Constants.None);
                if (item.Network == "tcp" && item.HeaderType.Equals(Constants.TcpHeaderHttp, StringComparison.OrdinalIgnoreCase))
                    item.HeaderType = Constants.TcpHeaderHttp;
                item.RequestHost = GetQueryValue(query, "host");
                item.Path = GetQueryValue(query, item.Network == "kcp" ? "seed" : "path");
                break;
            case "ws" or "httpupgrade" or "xhttp" or "h2":
                item.RequestHost = GetQueryValue(query, "host");
                item.Path = GetQueryValue(query, "path", "/");
                if (item.Network is "ws" or "httpupgrade")
                    SubscriptionTransport.ReadUriEarlyData(item, query["ed"], query["eh"]);
                if (item.Network == "xhttp")
                {
                    item.HeaderType = GetQueryValue(query, "mode");
                    item.Extra = FormatXhttpExtra(query["extra"], indented: true);
                }
                break;
            case "quic":
                item.HeaderType = GetQueryValue(query, "headerType", Constants.None);
                item.RequestHost = GetQueryValue(query, "quicSecurity", Constants.None);
                item.Path = GetQueryValue(query, "key");
                break;
            case "grpc":
                item.RequestHost = GetQueryValue(query, "authority");
                item.Path = GetQueryValue(query, "serviceName");
                item.HeaderType = GetQueryValue(query, "mode", Constants.GrpcGunMode);
                break;
        }
    }

    internal static void ReadKcpQuery(Server server, string? mtu, string? tti, string? finalMask)
    {
        static int? Number(string? text, string field) => string.IsNullOrEmpty(text) ? null :
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number : throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, field, "Expected a nonnegative mKCP value.");
        if (server.Network == "kcp" && (!string.IsNullOrEmpty(mtu) || !string.IsNullOrEmpty(tti)))
            server.ProtoExtra.Kcp = new NodeKcpOptions { Mtu = Number(mtu, "mtu"), Tti = Number(tti, "tti") };

        if (string.IsNullOrWhiteSpace(finalMask))
            return;

        // Keep only Xray masks that the existing mKCP header and seed can represent exactly.
        static SubscriptionParseException Unsupported() => new(SubscriptionIssueKind.UnsupportedOption, "fm",
            "The selected transport cannot preserve this final mask.");
        if (JsonUtils.ParseJson(finalMask) is not JsonObject mask)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "fm", "Expected a JSON final mask object.");
        if (mask.Count == 0)
            return;
        if (server.Network != "kcp" || mask.Count != 1 || mask["udp"] is not JsonArray udp || udp.Count is < 1 or > 2)
            throw Unsupported();
        var header = Constants.None;
        if (udp.Count == 2)
        {
            if (udp[0] is not JsonObject { Count: 1 } first)
                throw Unsupported();
            header = Constants.KcpHeaderMaskMap.FirstOrDefault(pair => pair.Value == first["type"]?.ToString()).Key;
            if (header.IsNullOrEmpty() || header == "dns")
                throw Unsupported();
        }
        if (udp[^1] is not JsonObject last)
            throw Unsupported();
        var seed = last["type"]?.ToString() switch
        {
            "mkcp-original" when last.Count == 1 => string.Empty,
            "mkcp-aes128gcm" when last.Count == 2 && last["settings"] is JsonObject { Count: 1 } settings &&
                settings["password"] is JsonValue password && password.TryGetValue<string>(out var key) &&
                !string.IsNullOrEmpty(key) => key,
            _ => throw Unsupported()
        };
        if (server.Path.IsNotEmpty() && server.Path != seed ||
            server.HeaderType is not (null or "" or Constants.None) && server.HeaderType != header)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "fm", "Conflicting mKCP header or seed.");
        server.HeaderType = header;
        server.Path = seed;
    }

    internal static void PreserveTcpHttpServerName(Server item)
    {
        // HTTP camouflage sends its Host after TLS. Other cores must not use it as the default SNI.
        if (SubscriptionTransport.IsTcpHttp(item) && item.StreamSecurity is Constants.StreamSecurity or Constants.StreamSecurityReality &&
            item.Sni.IsNullOrEmpty() && item.RequestHost.IsNotEmpty())
            item.Sni = item.Address;
    }

    internal static void ApplyCertificateName(Server item, string? value, string? peer = null)
    {
        PreserveTcpHttpServerName(item);
        if (string.IsNullOrEmpty(value))
            return;

        var trojan = item.ConfigType == EConfigType.Trojan;
        if (item.StreamSecurity != Constants.StreamSecurity && !(trojan && item.StreamSecurity.IsNullOrEmpty()) ||
            item.AllowInsecure == true)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "vcn", "Certificate name verification requires verified TLS.");

        // A single name equal to the TLS server name needs no separate override.
        var name = item.Sni.IsNotEmpty() ? item.Sni : trojan && peer.IsNotEmpty() ? peer
            : Utils.Utils.String2List(item.RequestHost)?.FirstOrDefault()?.Trim() ?? item.Address;
        if (value.Contains(',') || !string.Equals(value, name, StringComparison.OrdinalIgnoreCase))
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "vcn", "Cannot preserve a separate certificate verification name or name list.");
        item.AllowInsecure = false;
    }

    /// <summary>Set the node format version and normalize its transport security.</summary>
    public static int AddServerCommon<T>(T profileItem) where T : Server
    {
        profileItem.ConfigVersion = 3;

        profileItem.StreamSecurity = NormalizeSecurity(profileItem.StreamSecurity);

        return 0;
    }

    protected static string NormalizeTlsFlag(string? value) => ParseBoolFlag(value) switch
    {
        true => Constants.StreamSecurity,
        false => Constants.None,
        _ => NormalizeSecurity(value)
    };

    internal static string NormalizeSecurity(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" => string.Empty,
        Constants.None => Constants.None,
        Constants.StreamSecurity => Constants.StreamSecurity,
        Constants.StreamSecurityReality => Constants.StreamSecurityReality,
        _ => throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "security", "Unrecognized transport security mode.")
    };

    protected static bool Contains(string str, params string[] s)
    {
        return s.All(item => str.Contains(item, StringComparison.OrdinalIgnoreCase));
    }

    protected static string WriteAllText(string strData, string ext = "json")
    {
        var fileName = Utils.Utils.GetTempPath($"{Utils.Utils.GetGuid(false)}.{ext}");
        File.WriteAllText(fileName, strData);
        return fileName;
    }

    protected static (string User, string Pass, bool HasSeparator) SplitUserInfo(string rawUserInfo)
    {
        if (string.IsNullOrEmpty(rawUserInfo))
            return (string.Empty, string.Empty, false);

        var idx = rawUserInfo.IndexOf(':');
        if (idx < 0)
            return (Utils.Utils.UrlDecode(rawUserInfo), string.Empty, false);

        return (Utils.Utils.UrlDecode(rawUserInfo[..idx]), Utils.Utils.UrlDecode(rawUserInfo[(idx + 1)..]), true);
    }

    // ParseQueryString has already decoded each value once.
    protected static string GetQueryValue(NameValueCollection query, string key, string defaultValue = "") =>
        query[key] ?? defaultValue;

    protected static string GetFirstQueryValue(NameValueCollection query, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = query[key];
            if (!string.IsNullOrEmpty(value))
                return value;
        }
        return string.Empty;
    }
}
