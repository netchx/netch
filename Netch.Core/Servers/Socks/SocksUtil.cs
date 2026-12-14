using System.Collections.Specialized;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public class SocksUtil : ServerUtilBase, IServerUtil
{
    public ushort Priority { get; } = 0;

    public string TypeName { get; } = "SOCKS";

    public string FullName { get; } = "SOCKS";

    public string ShortName { get; } = "SOCKS";

    public string[] UriScheme { get; } = { "socks", "socks5", "socks5h" };

    public Type ServerType { get; } = typeof(SocksServer);

    public string GetShareLink(Server s)
    {
        // Base64(user:pass) cannot distinguish a colon in the username. Use the lossless Netch link.
        if (s is not SocksServer item || item.Username?.Contains(':') == true)
        {
            return string.Empty;
        }
        var remark = item.Remarks.IsNotEmpty()
            ? "#" + Utils.Utils.UrlEncode(item.Remarks)
            : string.Empty;
        var pw = item.Username.IsNotEmpty() || item.Password.IsNotEmpty()
            ? Utils.Utils.Base64Encode($"{item.Username}:{item.Password}", true)
            : string.Empty;
        Dictionary<string, string>? dicQuery = item.ProtoExtra.Uot == true
            ? new() { ["uot"] = "1" }
            : null;
        return ToUri(EConfigType.SOCKS, item.Address, item.Port, pw, dicQuery, remark);
    }

    public IEnumerable<Server> ParseUri(string str)
    {
        if (str.StartsWith("tg://socks?", StringComparison.OrdinalIgnoreCase) ||
            str.StartsWith("https://t.me/socks?", StringComparison.OrdinalIgnoreCase))
        {
            var tg = ResolveTelegramSocks(str);
            return tg != null && CheckServer(tg) ? [tg] : [];
        }

        // Escape a legacy password's raw '?' before Uri can interpret a numeric
        // password prefix as the port of an anonymous proxy.
        var start = str.IndexOf("://", StringComparison.Ordinal) + 3;
        var query = str.IndexOf('?');
        var at = str.IndexOf('@');
        if (start >= 3 && query > start && at > query && str.AsSpan(start, query - start).Contains(':') &&
            !str.AsSpan(start, at - start).ContainsAny("/#") &&
            !str.AsSpan(query + 1, at - query - 1).ContainsAny('=', '&'))
            str = str[..at].Replace("?", "%3F") + str[at..];

        var item = ResolveSocksNew(str) ?? ResolveSocks(str);
        if (item == null || item.Address.IsNullOrEmpty() || !ServerValidator.IsValidPort(item.Port))
        {
            return [];
        }

        return [item];
    }

    public bool CheckServer(Server s)
    {
        return s.Address.IsNotEmpty()
            && ServerValidator.IsValidPort(s.Port)
            && string.IsNullOrWhiteSpace(s.Username) == string.IsNullOrWhiteSpace(s.Password);
    }

    private static SocksServer? ResolveTelegramSocks(string str)
    {
        var url = Utils.Utils.TryUri(str);
        if (url == null)
            return null;

        var query = Utils.Utils.ParseQueryString(url.Query);
        var server = GetQueryValue(query, "server");
        if (string.IsNullOrWhiteSpace(server) ||
            !int.TryParse(GetQueryValue(query, "port"), out var port) ||
            !ServerValidator.IsValidPort(port))
        {
            return null;
        }

        return new SocksServer
        {
            Address = server.Trim('[', ']'),
            Port = port,
            Username = GetQueryValue(query, "user"),
            Password = GetQueryValue(query, "pass"),
            Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped),
            ProtoExtra = { Uot = ParseSocksOptions(query) }
        };
    }

    private static SocksServer? ResolveSocks(string result)
    {
        var schemeIndex = result.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex < 0)
            return null;

        SocksServer item = new();
        result = result[(schemeIndex + 3)..];
        var indexRemark = result.IndexOf('#');
        if (indexRemark >= 0)
        {
            item.Remarks = Utils.Utils.UrlDecode(result[(indexRemark + 1)..]);
            result = result[..indexRemark];
        }
        var query = result.IndexOf('?');
        if (query >= 0)
        {
            item.ProtoExtra.Uot = ParseSocksOptions(Utils.Utils.ParseQueryString(result[query..]));
            result = result[..query];
        }
        if (result.EndsWith('/'))
            result = result[..^1];
        if (!result.Contains('@'))
            result = Utils.Utils.Base64Decode(result);
        else if (result.Contains('/'))
            return null;

        var at = result.LastIndexOf('@');
        var colon = result.IndexOf(':');
        var port = result.LastIndexOf(':');
        if (colon < 0 || colon >= at || port <= at + 1)
            return null;
        item.Address = result[(at + 1)..port].Trim('[', ']');
        item.Port = result[(port + 1)..].ToInt();
        item.Username = result[..colon];
        item.Password = result[(colon + 1)..at];
        return item;
    }

    private static SocksServer? ResolveSocksNew(string result)
    {
        var parsedUrl = Utils.Utils.TryUri(result);
        if (parsedUrl == null || parsedUrl.IdnHost.IsNullOrEmpty() || !ServerValidator.IsValidPort(parsedUrl.Port))
        {
            return null;
        }

        SocksServer item = new()
        {
            Remarks = parsedUrl.GetComponents(UriComponents.Fragment, UriFormat.Unescaped),
            Address = parsedUrl.IdnHost,
            Port = parsedUrl.Port,
        };
        if (parsedUrl.UserInfo.IsNotEmpty())
        {
            if (parsedUrl.UserInfo.Contains(':'))
            {
                var (user, pass, _) = SplitUserInfo(parsedUrl.UserInfo);
                item.Username = user;
                item.Password = pass;
            }
            else
            {
                var decodedUserInfo = Utils.Utils.UrlDecode(parsedUrl.UserInfo);
                var userInfo = decodedUserInfo.Contains(':')
                    ? decodedUserInfo
                    : Utils.Utils.Base64Decode(decodedUserInfo);
                var userInfoParts = userInfo.Split([':'], 2);
                if (userInfoParts.Length == 2)
                {
                    item.Username = userInfoParts[0];
                    item.Password = userInfoParts[1];
                }
                else
                {
                    return null;
                }
            }
        }

        item.ProtoExtra.Uot = ParseSocksOptions(Utils.Utils.ParseQueryString(parsedUrl.Query));
        return item;
    }

    private static bool? ParseSocksOptions(NameValueCollection query)
    {
        if (query["tls"] is { Length: > 0 } tls && ParseBoolFlag(tls) != false ||
            query["security"] is { Length: > 0 } mode && !mode.Equals("none", StringComparison.OrdinalIgnoreCase))
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "tls", "SOCKS over TLS cannot be preserved.");
        return ParseUdpOverTcp(query);
    }
}
