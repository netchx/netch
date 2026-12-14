using System.Globalization;
using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public class VLESSUtil : ServerUtilBase, IServerUtil
{
    public ushort Priority { get; } = 2;

    public string TypeName { get; } = "VLESS";

    public string FullName { get; } = "VLESS";

    public string ShortName { get; } = "VL";

    public string[] UriScheme { get; } = { "vless" };

    public Type ServerType { get; } = typeof(VLESSServer);

    public string GetShareLink(Server s)
    {

        var item = (VLESSServer)s;

        if (item == null)
        {
            return null;
        }

        var remark = string.Empty;
        if (item.Remarks.IsNotEmpty())
        {
            remark = "#" + Utils.Utils.UrlEncode(item.Remarks);
        }
        var dicQuery = new Dictionary<string, string>();
        dicQuery.Add("encryption", !item.ProtoExtra.VlessEncryption.IsNullOrWhiteSpace() ? item.ProtoExtra.VlessEncryption : Constants.None);
        if (!item.ProtoExtra.Flow.IsNullOrWhiteSpace())
        {
            dicQuery.Add("flow", item.ProtoExtra.Flow);
        }
        ToUriQuery(item, Constants.None, ref dicQuery);

        return ToUri(EConfigType.VLESS, item.Address, item.Port, item.Password, dicQuery, remark);
    }

    public IEnumerable<Server> ParseUri(string str)
    {
        VLESSServer item = new();

        var url = Utils.Utils.TryUri(str);
        if (url == null || url.Port < 0)
            url = DecodeEndpoint(str);
        if (url == null || url.IdnHost.IsNullOrEmpty() || !ServerValidator.IsValidPort(url.Port))
        {
            return [];
        }

        item.Address = url.IdnHost;
        item.Port = url.Port;
        item.Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped);
        item.Password = Utils.Utils.UrlDecode(url.UserInfo);

        var query = Utils.Utils.ParseQueryString(url.Query);
        item.ProtoExtra.VlessEncryption = GetQueryValue(query, "encryption", Constants.None);
        item.ProtoExtra.Flow = GetQueryValue(query, "flow");
        ResolveUriQuery(query, ref item);
        return [item];
    }

    private static Uri? DecodeEndpoint(string link)
    {
        // Some VLESS links encode just host:port. Uri.Host lowercases the Base64 text.
        const string prefix = "vless://";
        var end = link.AsSpan().IndexOfAny('?', '#');
        if (end < 0) end = link.Length;
        var at = link.IndexOf('@', 0, end);
        if (at <= prefix.Length || !link.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            link.AsSpan(prefix.Length, at - prefix.Length).ContainsAny('/', '\\'))
            return null;

        var encoded = Utils.Utils.UrlDecode(link[(at + 1)..end].TrimEnd('/'));
        if (encoded.Contains(':') || encoded.Any(char.IsWhiteSpace)) return null;
        string endpoint;
        try { endpoint = ShareLink.URLSafeBase64Decode(encoded); }
        catch (FormatException) { return null; }

        // Reject embedded credentials, paths and query parameters before rebuilding the URI.
        var colon = endpoint.LastIndexOf(':');
        if (colon < 1 || endpoint.Contains('\uFFFD') || Uri.CheckHostName(endpoint[..colon]) == UriHostNameType.Unknown ||
            !ushort.TryParse(endpoint.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
            return null;
        return Utils.Utils.TryUri(link[..(at + 1)] + endpoint + link[end..]);
    }

    public bool CheckServer(Server s)
    {
        return s.Address.IsNotEmpty() && ServerValidator.IsValidPort(s.Port) && s.Password.IsNotEmpty();
    }
}
