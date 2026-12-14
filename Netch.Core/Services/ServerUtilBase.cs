using Netch.Enums;
using Netch.Models;
using Netch.Utils;
using System.Collections.Specialized;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Netch.Services;

public class ServerUtilBase
{
    private static readonly string[] _allowInsecureArray =
        ["insecure", "allowInsecure", "allow_insecure", "allow-insecure", "skip-cert-verify", "skipCertVerify", "skip_cert_verify"];

    protected static bool IsCertificateFlag(string key) => _allowInsecureArray.Contains(key, StringComparer.OrdinalIgnoreCase);

    protected static string GetIpv6(string address)
    {
        if (Utils.Utils.IsIpv6(address))
        {
            // Check if the address is already surrounded by square brackets, if not, add square brackets
            return address.StartsWith('[') && address.EndsWith(']') ? address : $"[{address}]";
        }
        else
        {
            return address;
        }
    }

    protected static int ToUriQuery(Server item, string? securityDef, ref Dictionary<string, string> dicQuery)
    {
        var security = item.StreamSecurity.IsNotEmpty() ? item.StreamSecurity : securityDef;
        if (security != null)
            dicQuery.Add("security", security);
        if (item.Sni.IsNotEmpty())
        {
            dicQuery.Add("sni", Utils.Utils.UrlEncode(item.Sni));
        }
        if (item.Fingerprint.IsNotEmpty())
        {
            dicQuery.Add("fp", Utils.Utils.UrlEncode(item.Fingerprint));
        }
        if (item.PublicKey.IsNotEmpty())
        {
            dicQuery.Add("pbk", Utils.Utils.UrlEncode(item.PublicKey));
        }
        if (item.ProtoExtra.RealitySupportX25519Mlkem768 is { } hybrid)
            dicQuery["support-x25519mlkem768"] = hybrid ? "true" : "false";
        if (item.ShortId.IsNotEmpty())
        {
            dicQuery.Add("sid", Utils.Utils.UrlEncode(item.ShortId));
        }
        if (item.SpiderX.IsNotEmpty())
        {
            dicQuery.Add("spx", Utils.Utils.UrlEncode(item.SpiderX));
        }
        if (item.Mldsa65Verify.IsNotEmpty())
        {
            dicQuery.Add("pqv", Utils.Utils.UrlEncode(item.Mldsa65Verify));
        }

        if (security == Constants.StreamSecurity)
        {
            if (item.Alpn.IsNotEmpty())
            {
                dicQuery.Add("alpn", Utils.Utils.UrlEncode(item.Alpn));
            }
            ToUriQueryAllowInsecure(item, ref dicQuery);
        }
        if (item.EchConfigList.IsNotEmpty())
        {
            dicQuery.Add("ech", Utils.Utils.UrlEncode(item.EchConfigList));
        }
        if (item.EchForceQuery.IsNotEmpty())
        {
            dicQuery.Add("echForceQuery", Utils.Utils.UrlEncode(item.EchForceQuery));
        }
        if (item.CertSha.IsNotEmpty())
        {
            dicQuery.Add("pcs", Utils.Utils.UrlEncode(item.CertSha));
        }

        dicQuery.Add("type", item.Network.IsNotEmpty() ? item.Network : nameof(ETransport.tcp));
        var transport = item.ProtoExtra;
        if (!string.IsNullOrEmpty(transport.PacketEncoding))
            dicQuery["packetEncoding"] = transport.PacketEncoding;
        if (transport.Udp.HasValue) dicQuery["udp"] = transport.Udp.Value ? "1" : "0";
        if (transport.TcpFastOpen == true) dicQuery["tfo"] = "1";
        if (transport.MultiPathTcp == true) dicQuery["mptcp"] = "1";

        switch (item.Network)
        {
            case nameof(ETransport.tcp):
                dicQuery.Add("headerType", item.HeaderType.IsNotEmpty() ? item.HeaderType : Constants.None);
                if (item.HeaderType == Constants.TcpHeaderHttp && transport.TcpHttpMethod.IsNotEmpty())
                    dicQuery["method"] = Utils.Utils.UrlEncode(transport.TcpHttpMethod);
                if (item.RequestHost.IsNotEmpty())
                {
                    dicQuery.Add("host", Utils.Utils.UrlEncode(item.RequestHost));
                }
                if (item.Path.IsNotEmpty())
                {
                    dicQuery.Add("path", Utils.Utils.UrlEncode(item.Path));
                }
                break;

            case nameof(ETransport.kcp):
                dicQuery.Add("headerType", item.HeaderType.IsNotEmpty() ? item.HeaderType : Constants.None);
                if (transport.Kcp?.Mtu is { } mtu)
                    dicQuery["mtu"] = mtu.ToString(CultureInfo.InvariantCulture);
                if (transport.Kcp?.Tti is { } tti)
                    dicQuery["tti"] = tti.ToString(CultureInfo.InvariantCulture);
                if (item.RequestHost.IsNotEmpty())
                {
                    dicQuery.Add("host", Utils.Utils.UrlEncode(item.RequestHost));
                }
                if (item.Path.IsNotEmpty())
                {
                    dicQuery.Add("seed", Utils.Utils.UrlEncode(item.Path));
                }
                break;

            case nameof(ETransport.ws):
            case nameof(ETransport.httpupgrade):
                if (transport.WsEarlyData is > 0)
                    dicQuery["ed"] = transport.WsEarlyData.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(transport.WsEarlyDataHeader))
                    dicQuery["eh"] = Utils.Utils.UrlEncode(transport.WsEarlyDataHeader);
                if (item.RequestHost.IsNotEmpty())
                {
                    dicQuery.Add("host", Utils.Utils.UrlEncode(item.RequestHost));
                }
                if (item.Path.IsNotEmpty())
                {
                    dicQuery.Add("path", Utils.Utils.UrlEncode(item.Path));
                }
                break;

            case nameof(ETransport.xhttp):
                if (item.RequestHost.IsNotEmpty())
                {
                    dicQuery.Add("host", Utils.Utils.UrlEncode(item.RequestHost));
                }
                if (item.Path.IsNotEmpty())
                {
                    dicQuery.Add("path", Utils.Utils.UrlEncode(item.Path));
                }
                if (item.HeaderType.IsNotEmpty() && Constants.XhttpMode.Contains(item.HeaderType))
                {
                    dicQuery.Add("mode", Utils.Utils.UrlEncode(item.HeaderType));
                }
                if (item.Extra.IsNotEmpty())
                {
                    var node = JsonUtils.ParseJson(item.Extra);
                    var extra = node != null
                        ? JsonUtils.Serialize(node, new JsonSerializerOptions
                        {
                            WriteIndented = false,
                            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
                            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                        })
                        : item.Extra;
                    dicQuery.Add("extra", Utils.Utils.UrlEncode(extra));
                }
                break;

            case nameof(ETransport.http):
            case nameof(ETransport.h2):
                dicQuery["type"] = nameof(ETransport.http);
                if (item.RequestHost.IsNotEmpty())
                {
                    dicQuery.Add("host", Utils.Utils.UrlEncode(item.RequestHost));
                }
                if (item.Path.IsNotEmpty())
                {
                    dicQuery.Add("path", Utils.Utils.UrlEncode(item.Path));
                }
                break;

            case nameof(ETransport.quic):
                dicQuery.Add("headerType", item.HeaderType.IsNotEmpty() ? item.HeaderType : Constants.None);
                dicQuery.Add("quicSecurity", Utils.Utils.UrlEncode(item.RequestHost));
                dicQuery.Add("key", Utils.Utils.UrlEncode(item.Path));
                break;

            case nameof(ETransport.grpc):
                if (transport.GrpcUserAgent.IsNotEmpty())
                    dicQuery["grpc-user-agent"] = Utils.Utils.UrlEncode(transport.GrpcUserAgent);
                if (item.RequestHost.IsNotEmpty())
                {
                    dicQuery.Add("authority", Utils.Utils.UrlEncode(item.RequestHost));
                }
                if (item.Path.IsNotEmpty())
                {
                    dicQuery.Add("serviceName", Utils.Utils.UrlEncode(item.Path));
                }
                if (item.HeaderType is Constants.GrpcGunMode or Constants.GrpcMultiMode)
                {
                    dicQuery.Add("mode", Utils.Utils.UrlEncode(item.HeaderType));
                }
                break;
        }
        return 0;
    }

    protected static int ToUriQueryLite(Server item, ref Dictionary<string, string> dicQuery)
    {
        if (item.Sni.IsNotEmpty())
        {
            dicQuery.Add("sni", Utils.Utils.UrlEncode(item.Sni));
        }
        if (item.Alpn.IsNotEmpty())
        {
            dicQuery.Add("alpn", Utils.Utils.UrlEncode(item.Alpn));
        }
        if (item.Fingerprint.IsNotEmpty() && item.Fingerprint != Constants.None)
        {
            dicQuery.Add("fp", Utils.Utils.UrlEncode(item.Fingerprint));
        }

        ToUriQueryAllowInsecure(item, ref dicQuery);

        return 0;
    }

    private static int ToUriQueryAllowInsecure(Server item, ref Dictionary<string, string> dicQuery)
    {
        if (item.AllowInsecure == true)
        {
            // Add two for compatibility
            dicQuery.Add("insecure", "1");
            dicQuery.Add("allowInsecure", "1");
        }
        else if (item.AllowInsecure == false)
        {
            dicQuery.Add("insecure", "0");
            dicQuery.Add("allowInsecure", "0");
        }

        return 0;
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
        if (item.StreamSecurity == Constants.StreamSecurityReality &&
            item.ConfigType is not (EConfigType.VLESS or EConfigType.VMess or EConfigType.Trojan))
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "security", "This protocol cannot use REALITY.");
        if (!string.IsNullOrEmpty(query["vcn"]) && item.ConfigType is not (EConfigType.VLESS or EConfigType.VMess or EConfigType.Trojan))
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "vcn", "This protocol does not support a certificate name override.");
        if (query["sni"] is { Length: > 0 } sni && query["servername"] is { Length: > 0 } name &&
            !string.Equals(sni, name, StringComparison.OrdinalIgnoreCase))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "sni", "Conflicting SNI and servername values.");
        item.Sni = GetFirstQueryValue(query, "sni", "servername");
        item.Alpn = GetQueryDecoded(query, "alpn");
        item.Fingerprint = GetQueryDecoded(query, "fp");
        item.PublicKey = GetQueryDecoded(query, "pbk");
        item.ShortId = GetQueryDecoded(query, "sid");
        item.SpiderX = GetQueryDecoded(query, "spx");
        item.Mldsa65Verify = GetQueryDecoded(query, "pqv");
        ReadRealityFlag(item, QueryAlias(query, "support-x25519mlkem768", "support_x25519mlkem768", "supportX25519Mlkem768"));
        item.EchConfigList = GetQueryDecoded(query, "ech");
        if (item.ConfigType is EConfigType.Hysteria2 or EConfigType.TUIC && item.EchConfigList is "0" or "1")
        {
            item.EchEnabled = item.EchConfigList == "1";
            item.EchConfigList = string.Empty;
        }
        item.EchForceQuery = GetFirstQueryValue(query, "echForceQuery", "ech_force_query");
        item.CertSha = GetQueryDecoded(query, "pcs");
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

    protected static int ResolveUriQuery<T>(NameValueCollection query, ref T item) where T : Server
    {
        ResolveTlsQueryOnly(query, item);

        var rawType = GetQueryValue(query, "type", nameof(ETransport.tcp));
        item.Network = rawType.Trim().ToLowerInvariant() switch
        {
            "raw" => nameof(ETransport.tcp),
            "websocket" => nameof(ETransport.ws),
            "mkcp" => nameof(ETransport.kcp),
            "splithttp" => nameof(ETransport.xhttp),
            var value => value
        };
        bool? Flag(string key) => string.IsNullOrWhiteSpace(query[key]) ? null :
            ParseBoolFlag(query[key]) ?? throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, key, "Expected a boolean flag.");
        item.ProtoExtra.Udp = Flag("udp");
        item.ProtoExtra.TcpFastOpen = Flag("tfo");
        item.ProtoExtra.MultiPathTcp = Flag("mptcp");
        if (QueryAlias(query, "grpc-user-agent", "grpc_user_agent", "grpcUserAgent") is { Length: > 0 } agent)
            item.ProtoExtra.GrpcUserAgent = agent;
        if (item.ConfigType is EConfigType.VLESS or EConfigType.VMess)
            item.ProtoExtra.PacketEncoding = SubscriptionTransport.PacketEncoding(query["packetEncoding"], Flag("packetAddr"), Flag("xudp"));
        switch (item.Network)
        {
            case nameof(ETransport.tcp):
                item.HeaderType = GetQueryValue(query, "headerType", Constants.None);
                if (item.HeaderType.Equals(Constants.TcpHeaderHttp, StringComparison.OrdinalIgnoreCase))
                    item.HeaderType = Constants.TcpHeaderHttp;
                item.RequestHost = GetQueryDecoded(query, "host");
                item.Path = GetQueryDecoded(query, "path");
                break;

            case nameof(ETransport.kcp):
                item.HeaderType = GetQueryValue(query, "headerType", Constants.None);
                item.RequestHost = GetQueryDecoded(query, "host");
                item.Path = GetQueryDecoded(query, "seed");
                break;

            case nameof(ETransport.ws):
            case nameof(ETransport.httpupgrade):
                item.RequestHost = GetQueryDecoded(query, "host");
                item.Path = GetQueryDecoded(query, "path", "/");
                SubscriptionTransport.ReadUriEarlyData(item, query["ed"], query["eh"]);
                break;

            case nameof(ETransport.xhttp):
                item.RequestHost = GetQueryDecoded(query, "host");
                item.Path = GetQueryDecoded(query, "path", "/");
                item.HeaderType = GetQueryDecoded(query, "mode");
                var extraDecoded = GetQueryDecoded(query, "extra");
                if (extraDecoded.IsNotEmpty())
                {
                    var node = JsonUtils.ParseJson(extraDecoded);
                    if (node != null)
                    {
                        extraDecoded = JsonUtils.Serialize(node, new JsonSerializerOptions
                        {
                            WriteIndented = true,
                            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
                            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                        });
                    }
                }
                item.Extra = extraDecoded;
                break;

            case nameof(ETransport.http):
            case nameof(ETransport.h2):
                item.Network = nameof(ETransport.h2);
                item.RequestHost = GetQueryDecoded(query, "host");
                item.Path = GetQueryDecoded(query, "path", "/");
                break;

            case nameof(ETransport.quic):
                item.HeaderType = GetQueryValue(query, "headerType", Constants.None);
                item.RequestHost = GetQueryValue(query, "quicSecurity", Constants.None);
                item.Path = GetQueryDecoded(query, "key");
                break;

            case nameof(ETransport.grpc):
                item.RequestHost = GetQueryDecoded(query, "authority");
                item.Path = GetQueryDecoded(query, "serviceName");
                item.HeaderType = GetQueryDecoded(query, "mode", Constants.GrpcGunMode);
                break;

            default:
                break;
        }

        if (query["method"] is { Length: > 0 } method)
        {
            if (!SubscriptionTransport.IsTcpHttp(item))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "method", "An HTTP method requires HTTP camouflage.");
            item.ProtoExtra.TcpHttpMethod = method;
        }
        ReadKcpQuery(item, query["mtu"], query["tti"], QueryAlias(query, "fm", "finalmask"));
        ApplyCertificateName(item, query["vcn"], query["peer"]);
        AddServerCommon(item);
        return 0;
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

    /// <summary>
    /// Common server addition logic used by all server types
    /// Sets common properties and handles sorting and persistence
    /// </summary>
    /// <param name="profileItem">Profile item to add</param>
    /// <returns>0 if successful</returns>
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

    protected static string ToUri(EConfigType eConfigType, string address, object port, string userInfo, Dictionary<string, string>? dicQuery, string? remark)
    {
        var query = dicQuery is { Count: > 0 }
            ? ("?" + string.Join("&", dicQuery.Select(x => x.Key + "=" + x.Value).ToArray()))
            : string.Empty;

        var auth = string.IsNullOrEmpty(userInfo) ? string.Empty : $"{Utils.Utils.UrlEncode(userInfo)}@";
        var url = $"{auth}{GetIpv6(address)}:{port}";
        return $"{Constants.ProtocolShares[eConfigType]}{url}{query}{remark}";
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

    protected static string GetQueryValue(NameValueCollection query, string key, string defaultValue = "")
    {
        return query[key] ?? defaultValue;
    }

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

    protected static string GetQueryDecoded(NameValueCollection query, string key, string defaultValue = "")
    {
        // ParseQueryString already URL-decodes query values once.
        return GetQueryValue(query, key, defaultValue);
    }
}
