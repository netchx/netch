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

        var extra = item.ProtoExtra;
        var query = WireGuardUtil.ShareQuery(item);
        query.AddNumber("version", extra.AwgVersion, minimum: 1);
        query.AddNumber("jc", extra.AwgJc);
        query.AddNumber("jmin", extra.AwgJmin);
        query.AddNumber("jmax", extra.AwgJmax);
        query.AddNumber("s1", extra.AwgS1);
        query.AddNumber("s2", extra.AwgS2);
        query.AddNumber("s3", extra.AwgS3);
        query.AddNumber("s4", extra.AwgS4);
        query.Add("h1", extra.AwgH1);
        query.Add("h2", extra.AwgH2);
        query.Add("h3", extra.AwgH3);
        query.Add("h4", extra.AwgH4);
        query.Add("i1", extra.AwgI1);
        query.Add("i2", extra.AwgI2);
        query.Add("i3", extra.AwgI3);
        query.Add("i4", extra.AwgI4);
        query.Add("i5", extra.AwgI5);
        query.Add("header-protection-key", extra.AwgHeaderProtectionKey);
        query.Add("content-padding-addition", extra.AwgContentPaddingAddition);
        query.Add("rekey-after-time", extra.AwgRekeyAfterTime);
        query.Add("rekey-timeout", extra.AwgRekeyTimeout);
        query.Add("reject-after-time", extra.AwgRejectAfterTime);
        query.Add("keepalive-timeout", extra.AwgKeepaliveTimeout);
        query.Add("max-handshake-attempts", extra.AwgMaxHandshakeAttempts);
        if (extra.AwgRandomTrailers == true) query.Add("random-trailers", "1");
        if (extra.AwgDisableCookies == true) query.Add("disable-cookies", "1");
        return query.BuildWithToken(item.Password);
    }

    public IEnumerable<Server> ParseUri(string str) => WireGuardUtil.ParseLink(str, true);

    public bool CheckServer(Server s) => s is AmneziaWGServer && ServerValidator.Validate(s) == null;

    internal static bool HasAwgQueryParams(NameValueCollection query) =>
        AwgQueryKeys.Any(key => !string.IsNullOrEmpty(query[key]));

    internal static bool IsAwgField(string key) => AwgQueryKeys.Contains(key, StringComparer.OrdinalIgnoreCase);

    internal static bool TryPopulateAwgQuery(NameValueCollection query, AmneziaWGServer item)
    {
        var valid = true;
        int? Number(string key)
        {
            var raw = query[key];
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return value;
            valid = false;
            return null;
        }

        bool? Flag(string key)
        {
            if (query[key] is not { } raw) return null;
            var value = ParseBoolFlag(raw);
            valid &= value.HasValue;
            return value;
        }

        // Legacy share links use an empty string for omitted H/I values.
        string? Text(string key) => key is ['h' or 'i', _] ? GetQueryValue(query, key) : query[key];
        PopulateOptions(item.ProtoExtra, Number, Text, Flag);
        return valid;
    }

    // Keep the mapping in one place while URI/INI and Clash retain their own type checks.
    internal static void PopulateOptions(ProtocolExtraItem extra, Func<string, int?> number,
        Func<string, string?> text, Func<string, bool?> flag)
    {
        extra.AwgVersion = number("version");
        extra.AwgJc = number("jc");
        extra.AwgJmin = number("jmin");
        extra.AwgJmax = number("jmax");
        extra.AwgS1 = number("s1");
        extra.AwgS2 = number("s2");
        extra.AwgS3 = number("s3");
        extra.AwgS4 = number("s4");
        extra.AwgH1 = text("h1");
        extra.AwgH2 = text("h2");
        extra.AwgH3 = text("h3");
        extra.AwgH4 = text("h4");
        extra.AwgI1 = text("i1");
        extra.AwgI2 = text("i2");
        extra.AwgI3 = text("i3");
        extra.AwgI4 = text("i4");
        extra.AwgI5 = text("i5");
        extra.AwgHeaderProtectionKey = text("header-protection-key");
        extra.AwgContentPaddingAddition = text("content-padding-addition");
        extra.AwgRekeyAfterTime = text("rekey-after-time");
        extra.AwgRekeyTimeout = text("rekey-timeout");
        extra.AwgRejectAfterTime = text("reject-after-time");
        extra.AwgKeepaliveTimeout = text("keepalive-timeout");
        extra.AwgMaxHandshakeAttempts = text("max-handshake-attempts");
        extra.AwgRandomTrailers = flag("random-trailers");
        extra.AwgDisableCookies = flag("disable-cookies");
    }
}
