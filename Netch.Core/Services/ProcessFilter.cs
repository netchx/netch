using System.Net;
using Netch.Models;
using Netch.Models.Modes.ProcessMode;
using Netch.Utils;

namespace Netch.Services;

internal sealed record ProcessFilter(bool Tcp, bool Udp, bool Parent, bool Icmp, int IcmpDelay,
    bool Dns, bool DnsOnly, bool DnsProxy, string DnsHost)
{
    public static ProcessFilter Resolve(Redirector mode, RedirectorConfig defaults, SceneRoutePlan? plan = null) =>
        new(mode.FilterTCP ?? defaults.FilterTCP,
            mode.FilterUDP ?? defaults.FilterUDP,
            mode.FilterParent ?? defaults.FilterParent,
            mode.FilterICMP ?? defaults.FilterICMP,
            mode.FilterICMP != null ? mode.ICMPDelay ?? 10 : defaults.ICMPDelay,
            mode.FilterDNS ?? defaults.FilterDNS,
            mode.HandleOnlyDNS ?? defaults.HandleOnlyDNS,
            (mode.DNSProxy ?? defaults.DNSProxy) && plan is not { DnsRoute: 0 },
            (mode.FilterDNS != null ? mode.DNSHost : defaults.DNSHost).ValueOrDefault()
                ?? $"{Constants.DefaultPrimaryDNS}:53");

    public IPEndPoint DnsEndpoint()
    {
        var endpoint = IPEndPoint.Parse(DnsHost);
        if (endpoint.Port == 0)
            endpoint.Port = 53;
        return endpoint;
    }
}
