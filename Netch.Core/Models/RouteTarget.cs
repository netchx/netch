using System.Text.Json.Serialization;

namespace Netch.Models;

public sealed record RouteTarget(string ServerId, string? PreProxyServerId = null)
{
    [JsonIgnore]
    public bool IsDirect => ServerId == string.Empty;

    public static RouteTarget Direct { get; } = new(string.Empty);
}

public sealed record ModeRouteBinding(RouteTarget? Default = null, RouteTarget? Tcp = null, RouteTarget? Udp = null);
