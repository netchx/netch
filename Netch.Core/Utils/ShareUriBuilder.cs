using System.Globalization;
using Netch.Models;

namespace Netch.Utils;

// Protocol writers supply raw values. Escape each component once, keeping URI
// delimiters separate from colons, ampersands and percent signs in credentials.
internal sealed class ShareUriBuilder(Server server, bool includePort = true)
{
    private readonly List<string> _parameters = [];

    public void Add(string key, string? value, bool includeEmpty = false)
    {
        if (includeEmpty || !string.IsNullOrEmpty(value))
            _parameters.Add($"{key}={Uri.EscapeDataString(value ?? string.Empty)}");
    }

    public void AddNumber(string key, int? value, int minimum = int.MinValue)
    {
        if (value is { } number && number >= minimum)
            Add(key, number.ToString(CultureInfo.InvariantCulture));
    }

    public void AddFlag(string key, bool? value)
    {
        if (value.HasValue)
            Add(key, value.Value ? "1" : "0");
    }

    public string BuildWithToken(string? token, string? scheme = null) =>
        Build(Uri.EscapeDataString(token ?? string.Empty), scheme);

    public string BuildWithCredentials(string? scheme = null)
    {
        var user = Uri.EscapeDataString(server.Username ?? string.Empty);
        var password = Uri.EscapeDataString(server.Password ?? string.Empty);
        return Build(user.Length == 0 && password.Length == 0 ? string.Empty : $"{user}:{password}", scheme);
    }

    private string Build(string userInfo, string? scheme)
    {
        var auth = userInfo.Length == 0 ? string.Empty : userInfo + "@";
        var port = includePort ? ":" + server.Port.ToString(CultureInfo.InvariantCulture) : string.Empty;
        var query = _parameters.Count == 0 ? string.Empty : "?" + string.Join("&", _parameters);
        var remark = string.IsNullOrEmpty(server.Remarks) ? string.Empty : "#" + Uri.EscapeDataString(server.Remarks);
        return $"{scheme ?? Constants.ProtocolShares[server.ConfigType]}{auth}{ProxyUri.Host(server.Address)}{port}{query}{remark}";
    }
}
