using System.Collections.Specialized;
using System.Globalization;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public abstract class SingboxUtilBase : ServerUtilBase
{
    // List each canonical key once. Normalization also covers snake_case and camelCase.
    private static readonly Dictionary<string, string> TransportKeys = new[]
    {
        "quic", "health-check", "zero-rtt", "disable-mtu-discovery", "udp-over-stream",
        "congestion-controller", "bbr-profile", "name-cert-verify", "quic-versions", "keep-alive-interval",
        "max-connections", "min-streams", "max-streams", "max-open-streams", "cwnd",
        "max-datagram-frame-size", "recv-window-conn", "recv-window", "up", "down",
        "mport", "hop-interval", "hop-interval-max", "obfs-min-packet-size", "obfs-max-packet-size"
    }.ToDictionary(Utils.Utils.NormalizeQueryKey);

    protected static NameValueCollection ParseTransportQuery(string query) =>
        Utils.Utils.ParseQueryString(query, static key => Utils.Utils.NormalizeQueryKey(key) switch
        {
            "congestioncontrol" => "congestion-controller",
            "upmbps" => "up",
            "downmbps" => "down",
            "minpacketsize" => "obfs-min-packet-size",
            "maxpacketsize" => "obfs-max-packet-size",
            var canonical => TransportKeys.GetValueOrDefault(canonical)
        });

    protected static T? QueryOption<T>(NameValueCollection query, string field, Func<string, T> parse,
        IEqualityComparer<T>? comparer = null)
    {
        var values = query.GetValues(field);
        if (values == null) return default;
        var result = parse(values[0]);
        for (var i = 1; i < values.Length; i++)
        {
            if (!(comparer ?? EqualityComparer<T>.Default).Equals(result, parse(values[i])))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, field, "Conflicting transport options.");
        }
        return result;
    }

    protected static bool? QueryFlag(NameValueCollection query, string key) =>
        QueryOption<bool?>(query, key, raw => ParseBoolFlag(raw) ??
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, key, "Expected a boolean flag."));

    protected static bool TryQueryNumber(NameValueCollection query, string key, out int? value)
    {
        value = QueryOption<int?>(query, key, raw => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : null);
        return value.HasValue || string.IsNullOrWhiteSpace(query[key]);
    }

    protected static string QueryMode(NameValueCollection query, string key) =>
        QueryOption(query, key, raw => raw.Trim().ToLowerInvariant()) ?? string.Empty;

    protected static bool TryQueryBandwidth(NameValueCollection query, string key, out int? value)
    {
        value = QueryOption(query, key, Hysteria2Util.TryParseMbps);
        return value.HasValue || string.IsNullOrWhiteSpace(query[key]);
    }

    protected static void ResolveTlsQuery(NameValueCollection query, Server server)
    {
        ResolveTlsQueryOnly(query, server);
        if (server.StreamSecurity.IsNullOrEmpty() || server.StreamSecurity == Constants.None)
        {
            server.StreamSecurity = Constants.StreamSecurity;
        }
    }
}
