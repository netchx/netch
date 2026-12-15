using System.Globalization;
using System.Web;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public sealed class MieruUtil : ServerUtilBase, IServerUtil
{
    internal const int DefaultMtu = 1400;

    // Mihomo creates a profile without an MTU option. Mieru uses MTU only over UDP.
    internal static bool NeedsCustomMtu(ProtocolExtraItem extra) =>
        string.Equals(extra.MieruTransport?.Trim(), "UDP", StringComparison.OrdinalIgnoreCase) &&
        extra.MieruMtu is not (null or 0 or DefaultMtu);

    public ushort Priority { get; } = 12;
    public string TypeName { get; } = nameof(EConfigType.Mieru);
    public string FullName { get; } = "Mieru";
    public string ShortName { get; } = "Mieru";
    public string[] UriScheme { get; } = ["mierus", "mieru"];
    public Type ServerType { get; } = typeof(MieruServer);

    public string GetShareLink(Server s)
    {
        if (s is not MieruServer server)
            return string.Empty;

        var extra = server.ProtoExtra;
        var query = new ShareUriBuilder(server, includePort: false);
        var name = !string.IsNullOrWhiteSpace(server.Remarks) ? server.Remarks : server.Address;
        query.Add("profile", string.IsNullOrWhiteSpace(extra.MieruProfile) ? name : extra.MieruProfile);
        query.Add("port", string.IsNullOrWhiteSpace(extra.MieruPortRange)
            ? server.Port.ToString(CultureInfo.InvariantCulture)
            : extra.MieruPortRange.Trim().Replace(':', '-'));
        query.Add("protocol", string.IsNullOrWhiteSpace(extra.MieruTransport) ? "TCP" : extra.MieruTransport.Trim().ToUpperInvariant());
        query.AddNumber("mtu", extra.MieruMtu, minimum: 1);
        query.Add("multiplexing", extra.MieruMultiplexing?.Trim().ToUpperInvariant());
        query.Add("handshake-mode", extra.MieruHandshakeMode?.Trim().ToUpperInvariant());
        query.Add("traffic-pattern", extra.MieruTrafficPattern?.Trim());
        return query.BuildWithCredentials();
    }

    public IEnumerable<Server> ParseUri(string text) => ParseNodes(text, null, 0);

    internal IEnumerable<Server> ParseNodes(string text, NodeImportIssues? issues, int line)
    {
        // A standard mieru:// link carries a protobuf ClientConfig. Older Netch
        // links also used that scheme for the username:password@host syntax.
        var marker = text.IndexOfAny(['@', '#']);
        if (text.StartsWith("mieru://", StringComparison.OrdinalIgnoreCase) &&
            (marker < 0 || text[marker] == '#'))
            return MieruProfileReader.Parse(text[8..], issues, line);

        var url = Utils.Utils.TryUri(text);
        if (url == null || url.IdnHost.IsNullOrEmpty()) return [];
        var (user, pass, hasSeparator) = SplitUserInfo(url.UserInfo);
        if (!hasSeparator || user.IsNullOrEmpty() || pass.IsNullOrEmpty()) return [];

        // The official format pairs the nth port with the nth protocol. Keep both
        // arrays in source order even when identical ports are used for TCP and UDP.
        var query = HttpUtility.ParseQueryString(url.Query);
        if (query.GetValues(null) is { } bare && bare.Any(field => field is "port" or "protocol" or "mtu" or "transport"))
            throw Invalid("query", "Missing a Mieru option value.");
        string? Single(params string[] keys)
        {
            string? result = null;
            foreach (var key in keys)
            foreach (var value in query.GetValues(key) ?? [])
            {
                if (result != null && result != value)
                    throw Invalid(keys[0], "Conflicting Mieru options.");
                result = value;
            }
            return result;
        }

        var ports = query.GetValues("port");
        var range = Single("port-range", "port_range");
        if (range != null && (ports != null || !ServerValidator.IsValidSinglePortRange(range, out _, out _)))
            throw Invalid("port-range", "Invalid or conflicting Mieru port range.");
        ports ??= [range ?? url.Port.ToString(CultureInfo.InvariantCulture)];
        var protocols = query.GetValues("protocol");
        var transport = query.GetValues("transport");
        if (transport != null && protocols != null && !protocols.SequenceEqual(transport, StringComparer.OrdinalIgnoreCase))
            throw Invalid("protocol", "Conflicting Mieru transport aliases.");
        protocols ??= transport ?? ["TCP"];
        if (ports.Length != protocols.Length)
            throw Invalid("port/protocol", "Mieru requires one protocol for each port or range.");

        var mtu = Single("mtu");
        var extra = new ProtocolExtraItem
        {
            MieruProfile = Single("profile"),
            MieruMtu = mtu == null ? null : int.TryParse(mtu, NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                ? size : throw Invalid("mtu", "Expected a numeric Mieru MTU."),
            MieruMultiplexing = Single("multiplexing")?.Trim().ToUpperInvariant(),
            MieruHandshakeMode = Single("handshake-mode", "handshake_mode")?.Trim().ToUpperInvariant(),
            MieruTrafficPattern = Single("traffic-pattern", "traffic_pattern")?.Replace(' ', '+')
        };
        var remark = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped);
        var nodes = new List<Server>();
        for (var i = 0; i < ports.Length; i++)
        {
            try
            {
                nodes.Add(CreateNode(url.IdnHost, user, pass, remark, extra, ports[i], protocols[i], ports.Length > 1));
            }
            catch (SubscriptionParseException e)
            {
                issues?.Record($"Mieru line {line}, binding", i + 1, TypeName, e);
            }
        }
        return nodes;
    }

    internal static MieruServer CreateNode(string address, string user, string password, string remark,
        ProtocolExtraItem profile, string port, string protocol, bool distinguish)
    {
        var network = protocol.Trim().ToUpperInvariant();
        if (network is not ("TCP" or "UDP"))
            throw Invalid("protocol", "Mieru requires TCP or UDP.");
        var extra = profile with { MieruTransport = network };
        if (ServerValidator.IsValidSinglePortRange(port, out var first, out var last))
        {
            if (first != last)
                extra.MieruPortRange = FormattableString.Invariant($"{first}-{last}");
        }
        else if (!int.TryParse(port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out first) ||
                 !ServerValidator.IsValidPort(first))
            throw Invalid("port", "Invalid Mieru port or range.");

        var name = remark.IsNotEmpty() ? remark : profile.MieruProfile ?? "";
        if (distinguish)
            name = $"{(name.IsNotEmpty() ? name : address)} · {network} {extra.MieruPortRange ?? first.ToString(CultureInfo.InvariantCulture)}";
        return new MieruServer
        {
            Address = address, Port = first, Username = user, Password = password, Remarks = name, ProtoExtra = extra
        };
    }

    internal static SubscriptionParseException Invalid(string field, string detail) =>
        new(SubscriptionIssueKind.InvalidValue, field, detail);

    public bool CheckServer(Server s) => s is MieruServer && ServerValidator.Validate(s) == null;
}
