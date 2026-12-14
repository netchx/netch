using System.Collections.Specialized;
using System.Globalization;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public sealed class AmneziaWGUtil : ServerUtilBase, IServerUtil
{
    private static readonly string[] AwgQueryKeys =
    [
        "version",
        "jc", "jmin", "jmax",
        "s1", "s2", "s3", "s4",
        "h1", "h2", "h3", "h4",
        "i1", "i2", "i3", "i4", "i5",
        "header-protection-key", "content-padding-addition",
        "rekey-after-time", "rekey-timeout", "reject-after-time", "keepalive-timeout",
        "max-handshake-attempts", "random-trailers", "disable-cookies"
    ];

    public ushort Priority { get; } = 14;
    public string TypeName { get; } = nameof(EConfigType.AmneziaWG);
    public string FullName { get; } = "AmneziaWG";
    public string ShortName { get; } = "AWG";
    public string[] UriScheme { get; } = ["amneziawg", "awg"];
    public Type ServerType { get; } = typeof(AmneziaWGServer);

    public string GetShareLink(Server s)
    {
        if (s is not AmneziaWGServer item)
            return string.Empty;

        var remark = item.Remarks.IsNotEmpty() ? "#" + Utils.Utils.UrlEncode(item.Remarks) : string.Empty;
        var extra = item.ProtoExtra;
        var dicQuery = WireGuardUtil.ShareQuery(item);

        if (extra.AwgVersion is > 0)
            dicQuery["version"] = extra.AwgVersion.Value.ToString(CultureInfo.InvariantCulture);
        if (extra.AwgJc.HasValue)
            dicQuery["jc"] = extra.AwgJc.Value.ToString(CultureInfo.InvariantCulture);
        if (extra.AwgJmin.HasValue)
            dicQuery["jmin"] = extra.AwgJmin.Value.ToString(CultureInfo.InvariantCulture);
        if (extra.AwgJmax.HasValue)
            dicQuery["jmax"] = extra.AwgJmax.Value.ToString(CultureInfo.InvariantCulture);
        if (extra.AwgS1.HasValue)
            dicQuery["s1"] = extra.AwgS1.Value.ToString(CultureInfo.InvariantCulture);
        if (extra.AwgS2.HasValue)
            dicQuery["s2"] = extra.AwgS2.Value.ToString(CultureInfo.InvariantCulture);
        if (extra.AwgS3.HasValue)
            dicQuery["s3"] = extra.AwgS3.Value.ToString(CultureInfo.InvariantCulture);
        if (extra.AwgS4.HasValue)
            dicQuery["s4"] = extra.AwgS4.Value.ToString(CultureInfo.InvariantCulture);
        AddIfNotEmpty(dicQuery, "h1", extra.AwgH1);
        AddIfNotEmpty(dicQuery, "h2", extra.AwgH2);
        AddIfNotEmpty(dicQuery, "h3", extra.AwgH3);
        AddIfNotEmpty(dicQuery, "h4", extra.AwgH4);
        AddIfNotEmpty(dicQuery, "i1", extra.AwgI1);
        AddIfNotEmpty(dicQuery, "i2", extra.AwgI2);
        AddIfNotEmpty(dicQuery, "i3", extra.AwgI3);
        AddIfNotEmpty(dicQuery, "i4", extra.AwgI4);
        AddIfNotEmpty(dicQuery, "i5", extra.AwgI5);
        AddIfNotEmpty(dicQuery, "header-protection-key", extra.AwgHeaderProtectionKey);
        AddIfNotEmpty(dicQuery, "content-padding-addition", extra.AwgContentPaddingAddition);
        AddIfNotEmpty(dicQuery, "rekey-after-time", extra.AwgRekeyAfterTime);
        AddIfNotEmpty(dicQuery, "rekey-timeout", extra.AwgRekeyTimeout);
        AddIfNotEmpty(dicQuery, "reject-after-time", extra.AwgRejectAfterTime);
        AddIfNotEmpty(dicQuery, "keepalive-timeout", extra.AwgKeepaliveTimeout);
        AddIfNotEmpty(dicQuery, "max-handshake-attempts", extra.AwgMaxHandshakeAttempts);
        if (extra.AwgRandomTrailers == true)
            dicQuery["random-trailers"] = "1";
        if (extra.AwgDisableCookies == true)
            dicQuery["disable-cookies"] = "1";

        return ToUri(EConfigType.AmneziaWG, item.Address, item.Port, item.Password ?? string.Empty, dicQuery, remark);
    }

    public IEnumerable<Server> ParseUri(string str) => WireGuardUtil.ParseLink(str, true);

    public bool CheckServer(Server s) => s is AmneziaWGServer && ServerValidator.Validate(s) == null;

    internal static bool HasAwgQueryParams(NameValueCollection query) =>
        AwgQueryKeys.Any(key => !string.IsNullOrEmpty(query[key]));

    internal static bool IsAwgField(string key) => AwgQueryKeys.Contains(key, StringComparer.OrdinalIgnoreCase);

    internal static bool TryPopulateAwgQuery(NameValueCollection query, AmneziaWGServer item)
    {
        if (!TryParseOptionalInt(query["version"], out var version) ||
            !TryParseOptionalInt(GetQueryDecoded(query, "jc"), out var jc) ||
            !TryParseOptionalInt(GetQueryDecoded(query, "jmin"), out var jmin) ||
            !TryParseOptionalInt(GetQueryDecoded(query, "jmax"), out var jmax) ||
            !TryParseOptionalInt(GetQueryDecoded(query, "s1"), out var s1) ||
            !TryParseOptionalInt(GetQueryDecoded(query, "s2"), out var s2) ||
            !TryParseOptionalInt(GetQueryDecoded(query, "s3"), out var s3) ||
            !TryParseOptionalInt(GetQueryDecoded(query, "s4"), out var s4))
        {
            return false;
        }

        var extra = item.ProtoExtra;
        extra.AwgVersion = version;
        extra.AwgJc = jc;
        extra.AwgJmin = jmin;
        extra.AwgJmax = jmax;
        extra.AwgS1 = s1;
        extra.AwgS2 = s2;
        extra.AwgS3 = s3;
        extra.AwgS4 = s4;
        extra.AwgH1 = GetQueryDecoded(query, "h1");
        extra.AwgH2 = GetQueryDecoded(query, "h2");
        extra.AwgH3 = GetQueryDecoded(query, "h3");
        extra.AwgH4 = GetQueryDecoded(query, "h4");
        extra.AwgI1 = GetQueryDecoded(query, "i1");
        extra.AwgI2 = GetQueryDecoded(query, "i2");
        extra.AwgI3 = GetQueryDecoded(query, "i3");
        extra.AwgI4 = GetQueryDecoded(query, "i4");
        extra.AwgI5 = GetQueryDecoded(query, "i5");
        extra.AwgHeaderProtectionKey = query["header-protection-key"];
        extra.AwgContentPaddingAddition = query["content-padding-addition"];
        extra.AwgRekeyAfterTime = query["rekey-after-time"];
        extra.AwgRekeyTimeout = query["rekey-timeout"];
        extra.AwgRejectAfterTime = query["reject-after-time"];
        extra.AwgKeepaliveTimeout = query["keepalive-timeout"];
        extra.AwgMaxHandshakeAttempts = query["max-handshake-attempts"];
        extra.AwgRandomTrailers = ParseBoolFlag(query["random-trailers"]);
        extra.AwgDisableCookies = ParseBoolFlag(query["disable-cookies"]);
        return (query["random-trailers"] == null || extra.AwgRandomTrailers.HasValue) &&
               (query["disable-cookies"] == null || extra.AwgDisableCookies.HasValue);
    }

    private static void AddIfNotEmpty(Dictionary<string, string> query, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            query[key] = Utils.Utils.UrlEncode(value);
    }

    private static bool TryParseOptionalInt(string? value, out int? result)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            result = null;
            return true;
        }

        if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            result = parsed;
            return true;
        }

        result = null;
        return false;
    }
}
