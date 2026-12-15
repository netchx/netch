using Netch.Enums;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public class TrojanUtil : ServerUtilBase, IServerUtil
{
    public ushort Priority { get; } = 3;

    public string TypeName { get; } = "Trojan";

    public string FullName { get; } = "Trojan";

    public string ShortName { get; } = "TR";

    public string[] UriScheme { get; } = { "trojan" };

    public Type ServerType { get; } = typeof(TrojanServer);

    public string GetShareLink(Server s) => V2RayShareLink(s);

    public IEnumerable<Server> ParseUri(string str)
    {
        TrojanServer item = new();

        var url = Utils.Utils.TryUri(str);
        if (url == null || url.IdnHost.IsNullOrEmpty())
        {
            return [];
        }

        item.Address = url.IdnHost;
        item.Port = url.Port < 0 ? 443 : url.Port;
        item.Remarks = url.GetComponents(UriComponents.Fragment, UriFormat.Unescaped);
        item.Password = Utils.Utils.UrlDecode(url.UserInfo);

        var query = Utils.Utils.ParseQueryString(url.Query);
        item.ProtoExtra.Flow = GetQueryValue(query, "flow");
        ResolveUriQuery(query, item);
        if (item.Sni.IsNullOrEmpty())
        {
            item.Sni = GetQueryValue(query, "peer");
        }
        if (item.StreamSecurity.IsNullOrEmpty())
            item.StreamSecurity = Constants.StreamSecurity;
        return [item];
    }

    public bool CheckServer(Server s)
    {
        return s.Address.IsNotEmpty() && ServerValidator.IsValidPort(s.Port) && s.Password.IsNotEmpty();
    }
}
