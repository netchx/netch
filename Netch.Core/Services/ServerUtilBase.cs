using Netch.Enums;
using Netch.Models;
using Netch.Utils;
using System.Collections.Specialized;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Netch.Services;

public class ServerUtilBase
{
    private static readonly string[] _allowInsecureArray = ["insecure", "allowInsecure", "allow_insecure", "skip-cert-verify"];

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
        item.EchConfigList = GetQueryDecoded(query, "ech");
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
            if (string.IsNullOrEmpty(query[key]))
                continue;
            if (ParseBoolFlag(query[key]) is not { } value || result.HasValue && result != value)
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, key, "Invalid or conflicting certificate verification flags.");
            result = value;
        }
        return result;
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
        if (item.ConfigType is EConfigType.VLESS or EConfigType.VMess)
            item.ProtoExtra.PacketEncoding = SubscriptionTransport.PacketEncoding(query["packetEncoding"], Flag("packetAddr"), Flag("xudp"));
        switch (item.Network)
        {
            case nameof(ETransport.tcp):
                item.HeaderType = GetQueryValue(query, "headerType", Constants.None);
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

        ApplyCertificateName(item, query["vcn"], query["peer"]);
        AddServerCommon(item);
        return 0;
    }

    protected static void ApplyCertificateName(Server item, string? value, string? peer = null)
    {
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
