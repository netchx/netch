using System.Collections.Specialized;
using System.Globalization;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public class WireGuardUtil : ServerUtilBase, IServerUtil
{
    public ushort Priority { get; } = 4;

    public string TypeName { get; } = "WireGuard";

    public string FullName { get; } = "WireGuard";

    public string ShortName { get; } = "WG";

    public string[] UriScheme { get; } = { "wireguard", "wg" };

    public Type ServerType { get; } = typeof(WireGuardServer);

    public string GetShareLink(Server s)
    {
        if (s is not WireGuardServer item)
        {
            return string.Empty;
        }

        var remark = string.Empty;
        if (item.Remarks.IsNotEmpty())
        {
            remark = "#" + Utils.Utils.UrlEncode(item.Remarks);
        }

        return ToUri(EConfigType.WireGuard, item.Address, item.Port, item.Password, ShareQuery(item), remark);
    }

    internal static Dictionary<string, string> ShareQuery(WireGuardServer server)
    {
        var extra = server.ProtoExtra;
        var result = new Dictionary<string, string>();
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                result.Add(key, Utils.Utils.UrlEncode(value));
        }
        Add("publickey", extra.WgPublicKey.IsNullOrEmpty() ? server.PublicKey : extra.WgPublicKey);
        Add("reserved", extra.WgReserved);
        Add("presharedkey", extra.WgPresharedKey);
        Add("address", extra.WgInterfaceAddress);
        Add("allowedips", extra.WgAllowedIPs);
        Add("keepalive", extra.WgPersistentKeepalive?.ToString(CultureInfo.InvariantCulture));
        Add("dns", extra.WgDns);
        Add("mtu", extra.WgMtu > 0 ? extra.WgMtu.Value.ToString(CultureInfo.InvariantCulture) : "1280");
        return result;
    }

    public IEnumerable<Server> ParseUri(string str) => ParseLink(str, false);

    internal static IEnumerable<Server> ParseLink(string text, bool amnezia)
    {
        // A raw Base64 private key may contain '/' in the userinfo segment.
        var start = text.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = text.IndexOfAny(['?', '#']);
        var at = text.AsSpan(0, end < 0 ? text.Length : end).LastIndexOf('@');
        if (at > start && text.AsSpan(start, at - start).Contains('/'))
            text = text[..start] + text[start..at].Replace("/", "%2F", StringComparison.Ordinal) + text[at..];
        var uri = Utils.Utils.TryUri(text);
        if (uri == null || uri.IdnHost.IsNullOrEmpty() || !ServerValidator.IsValidPort(uri.Port))
            return [];
        var options = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
        if (uri.UserInfo.Length != 0)
            WireGuardConfig.AddOption(options, "privatekey", Utils.Utils.UrlDecode(uri.UserInfo));
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = WireGuardConfig.OptionName(Utils.Utils.UrlDecode(parts[0]));
            var value = parts.Length == 2 ? Utils.Utils.UrlDecode(parts[1]) : string.Empty;
            WireGuardConfig.AddOption(options, key, value);
        }

        var server = WireGuardConfig.CreateServer(uri, options, amnezia);
        if (server == null)
            return [];
        server.Remarks = uri.GetComponents(UriComponents.Fragment, UriFormat.Unescaped);
        return [server];
    }

    public bool CheckServer(Server s) => s is WireGuardServer && ServerValidator.Validate(s) == null;
}
