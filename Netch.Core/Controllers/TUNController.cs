using Netch.Interfaces;
using Netch.Interops;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.TunMode;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Netch.Controllers;

public class TUNController : IModeController
{
    private const uint ErrorObjectAlreadyExists = 5010;

    private readonly DNSController _aioDnsController = new();
    private TunMode _mode = new();
    private SocksServer? _socksServer;
    private string? _resolvedProxyAddress;
    internal IReadOnlyList<IPAddress>? FirstHops { get; set; }
    private IPAddress[] _serverRemoteAddresses = [];
    private TUNConfig _tunConfig = new();

    private NetRoute _tun;
    private NetRoute _tun6;
    private NetRoute _outbound;
    private NetRoute? _outbound6;
    private readonly Stack<Action> _restoreMetrics = new();
    private bool _ipv6Configured;
    private bool _tun2SocksInitialized;
    private bool _dnsInitialized;
    private readonly List<(NetRoute Route, AddressFamily Family)> _createdRoutes = new();

    public string Name => "tun2socks";
    public string InterfaceName => "Netch";

    public ModeFeature Features => ModeFeature.SupportIPv6 | ModeFeature.SupportSocks5Auth;

    public async Task StartAsync(SocksServer server, Mode mode)
    {
        if (mode is not TunMode tunMode)
            throw new InvalidOperationException();

        await CoreVersion.RequireStableAsync(Path.Combine(Global.NetchDir, Constants.TUN2SocksFile));
        await CoreVersion.RequireStableAsync(Path.Combine(Global.NetchDir, Constants.WintunDllFile));
        _mode = tunMode;
        _socksServer = server;
        _tunConfig = tunMode.Network ?? Global.Settings.TUNTAP;
        ValidateConfiguration(_mode, _tunConfig);

        var hops = FirstHops;
        if (hops == null)
        {
            var resolved = await ResolveProxyAsync(server);
            _resolvedProxyAddress = resolved.ProxyAddress;
            hops = [resolved.BypassAddress];
        }
        else
            _resolvedProxyAddress = server.Address;
        _serverRemoteAddresses = hops.Where(ip => !IPAddress.IsLoopback(ip) &&
            (_tunConfig.EnableIPv6 || ip.AddressFamily == AddressFamily.InterNetwork)).Distinct().ToArray();

        _outbound = NetRoute.GetBestRouteTemplate();
        if (_tunConfig.EnableIPv6 && NeedsIPv6Outbound())
            _outbound6 = NetRoute.GetBestRouteTemplate(AddressFamily.InterNetworkV6);

        if (!File.Exists(Path.Combine(Global.NetchDir, Constants.WintunDllFile)))
            throw new MessageException($"Missing {Constants.WintunDllFile}.");

        var proxyHost = ProxyUri.Host(_resolvedProxyAddress);
        var username = server.Auth() ? server.Username : null;
        var password = server.Auth() ? server.Password : null;

        if (!TUN2Socks.Init(InterfaceName, proxyHost, server.Port, username, password))
            throw new MessageException("tun2socks start failed.");

        _tun2SocksInitialized = true;

        try
        {
            var tunIndex = await WaitForInterfaceIndexAsync();
            _tun = NetRoute.TemplateBuilder(_tunConfig.Gateway, tunIndex);

            if (!RouteHelper.CreateUnicastIP(
                    AddressFamily.InterNetwork,
                    _tunConfig.Address,
                    (byte)Utils.Utils.SubnetToCidr(_tunConfig.Netmask),
                    (ulong)tunIndex))
                throw new MessageException("Failed to configure the TUN IPv4 address.");

            if (_tunConfig.EnableIPv6)
            {
                _tun6 = NetRoute.TemplateBuilder(_tunConfig.IPv6Gateway, tunIndex);
                if (!RouteHelper.CreateUnicastIP(
                        AddressFamily.InterNetworkV6,
                        _tunConfig.IPv6Address,
                        _tunConfig.IPv6PrefixLength,
                        (ulong)tunIndex))
                    throw new MessageException("Failed to configure the TUN IPv6 address.");

                _ipv6Configured = true;
            }

            await SetupRouteTableAsync();
        }
        catch
        {
            try
            {
                await StopAsync();
            }
            catch (Exception cleanupEx)
            {
                Log.Warning(cleanupEx, "TUN startup rollback failed");
            }
            throw;
        }
    }

    public async Task StopAsync()
    {
        var errors = new List<Exception>();
        try
        {
            try
            {
                ClearRouteTable();
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }

            while (_restoreMetrics.TryPop(out var restore))
            {
                try { restore(); }
                catch (Exception ex) { errors.Add(ex); }
            }

            if (_dnsInitialized)
            {
                try
                {
                    await _aioDnsController.StopAsync();
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
                finally
                {
                    _dnsInitialized = false;
                }
            }
        }
        finally
        {
            if (_tun2SocksInitialized)
            {
                try
                {
                    if (!await TUN2Socks.FreeAsync())
                        errors.Add(new MessageException("tun2socks stop failed."));
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
                finally
                {
                    _tun2SocksInitialized = false;
                }
            }

            _ipv6Configured = false;
            _socksServer = null;
            _resolvedProxyAddress = null;
            _serverRemoteAddresses = [];
            _outbound6 = null;
        }

        if (errors.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        else if (errors.Count > 1)
            throw new AggregateException(errors);
    }

    public static void ValidateConfiguration(TunMode mode, TUNConfig config)
    {
        if (!IsIPv4(config.Address) || !IsSubnetMask(config.Netmask) || !IsIPv4(config.Gateway) ||
            (config.UseCustomDNS && !IsIPAddress(config.DNS)))
            throw new MessageException("TUN mode requires valid IPv4 address, netmask, gateway, and DNS settings.");

        if (config.EnableIPv6 &&
            (!IsIPv6(config.IPv6Address) || !IsIPv6(config.IPv6Gateway) || config.IPv6PrefixLength is 0 or > 128))
            throw new MessageException("TUN mode requires valid IPv6 address, gateway, and prefix length settings.");

        var invalidRoute = config.BypassIPs
            .Concat(mode.Handle)
            .Concat(mode.Bypass)
            .FirstOrDefault(rule => !RouteUtils.TryParseRoute(rule, out _, out _));
        if (invalidRoute != null)
            throw new MessageException($"TUN mode only supports IPv4/IPv6 CIDR routes: {invalidRoute}");
    }

    // Match the exact --device name passed to tun2socks, never a different adapter with the same prefix.
    internal bool MatchesInterfaceName(string name) => name.Equals(InterfaceName, StringComparison.OrdinalIgnoreCase);

    private async Task<int> WaitForInterfaceIndexAsync()
    {
        // Check right away and then poll more often: the adapter usually exists
        // as soon as tun2socks initialized, and every poll interval used to be
        // added to the start time. The total wait stays at about six seconds.
        for (var i = 0; i < 60; i++)
        {
            if (TUN2Socks.ActiveProcess is { HasExited: true } exited)
                throw new MessageException($"tun2socks exited unexpectedly (code {exited.ExitCode}).");

            var networkInterface = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(x => MatchesInterfaceName(x.Name));
            if (networkInterface != null)
            {
                try
                {
                    return networkInterface.GetIndex();
                }
                catch (Exception e)
                {
                    // The adapter can show up before its IP stack is bound.
                    Log.Debug(e, "TUN adapter is not ready yet");
                }
            }

            await Task.Delay(100);
        }

        Log.Error("虚拟网卡不存在");
        throw new MessageException("tun2socks start failed.");
    }

    #region Route

    private async Task SetupRouteTableAsync()
    {
        AppEvents.ReportStatus(i18N.Translate("Setup Route Table Rule"));
        var tunNetworkInterface = NetworkInterfaceUtils.Get(_tun.InterfaceIndex);

        DnsEndpoint? chinaEndpoint = null;
        DnsEndpoint? otherEndpoint = null;
        IReadOnlyList<IPAddress>? chinaBootstrapIps = null;
        IReadOnlyList<IPAddress>? otherBootstrapIps = null;
        SocksServer? otherProxy = null;

        if (!_tunConfig.UseCustomDNS)
        {
            chinaEndpoint = DnsEndpoint.TryParse(Global.Settings.AioDNS.ChinaDNS, out var parsedChina)
                ? parsedChina
                : throw new MessageException($"Invalid AioDNS domestic upstream: {Global.Settings.AioDNS.ChinaDNS}");
            otherEndpoint = DnsEndpoint.TryParse(Global.Settings.AioDNS.OtherDNS, out var parsedOther)
                ? parsedOther
                : throw new MessageException($"Invalid AioDNS international upstream: {Global.Settings.AioDNS.OtherDNS}");

            // Resolve DNS upstream hostnames before mutating the system route table
            // so OutboundDNS queries are not caught by 0.0.0.0/0 handle rules.
            chinaBootstrapIps = await ResolveEndpointIpsAsync(chinaEndpoint, _outbound6.HasValue, "AioDNS domestic");

            if (otherEndpoint.Transport is DnsTransport.Https or DnsTransport.Tls or DnsTransport.Tcp && _socksServer != null)
            {
                var resolvedProxyHost = _resolvedProxyAddress ?? _socksServer.Address;
                otherProxy = _socksServer.Auth()
                    ? new SocksServer(resolvedProxyHost, (ushort)_socksServer.Port, _socksServer.Username, _socksServer.Password)
                    : new SocksServer(resolvedProxyHost, (ushort)_socksServer.Port);
            }
            else
                otherBootstrapIps = await ResolveEndpointIpsAsync(otherEndpoint, _ipv6Configured, "AioDNS international");
        }

        foreach (var hop in _serverRemoteAddresses)
            EnsureAddressHostRoute(_outbound, _outbound6, hop);

        EnsureTrackedRoutes(_outbound, _outbound6, _tunConfig.BypassIPs);
        EnsureTrackedRoutes(_tun, _ipv6Configured ? _tun6 : null, _mode.Handle);
        EnsureTrackedRoutes(_outbound, _outbound6, _mode.Bypass);

        if (_tunConfig.UseCustomDNS)
        {
            if (_tunConfig.ProxyDNS)
            {
                var dnsAddress = IPAddress.Parse(_tunConfig.DNS);
                var dnsTemplate = GetTemplate(_tun, _ipv6Configured ? _tun6 : null, dnsAddress);
                var prefix = dnsAddress.AddressFamily == AddressFamily.InterNetwork ? (byte)32 : (byte)128;
                EnsureTrackedRoute(dnsTemplate.FillTemplate(_tunConfig.DNS, prefix), dnsAddress.AddressFamily);
            }

            tunNetworkInterface.SetDns(_tunConfig.DNS);
        }
        else if (chinaBootstrapIps != null)
        {
            foreach (var ip in chinaBootstrapIps)
                EnsureAddressHostRoute(_outbound, _outbound6, ip);

            if (otherBootstrapIps != null)
            {
                foreach (var ip in otherBootstrapIps)
                    EnsureAddressHostRoute(_tun, _ipv6Configured ? _tun6 : null, ip);
            }

            await _aioDnsController.StartAsync(chinaBootstrapIps, otherBootstrapIps, otherProxy);
            _dnsInitialized = true;
            tunNetworkInterface.SetDns("127.0.0.1");
            Log.Information("TUN DNS is routed to local AioDNS at 127.0.0.1:{Port}", Global.Settings.AioDNS.ListenPort);
        }

        _restoreMetrics.Push(NetworkInterfaceUtils.PrioritizeInterface(_tun.InterfaceIndex, AddressFamily.InterNetwork));
        if (_ipv6Configured)
            _restoreMetrics.Push(NetworkInterfaceUtils.PrioritizeInterface(_tun.InterfaceIndex, AddressFamily.InterNetworkV6));
    }

    private void ClearRouteTable()
    {
        for (var i = _createdRoutes.Count - 1; i >= 0; i--)
        {
            var (route, family) = _createdRoutes[i];
            if (!RouteUtils.DeleteRoute(route, family))
                Log.Warning("Failed to delete route {Network}/{Cidr} via {Gateway}", route.Network, route.Cidr, route.Gateway);
        }

        _createdRoutes.Clear();
    }

    private void EnsureTrackedRoutes(NetRoute ipv4Template, NetRoute? ipv6Template, IEnumerable<string> rules)
    {
        foreach (var rule in rules)
        {
            if (!RouteUtils.TryParseRoute(rule, out var address, out var cidr))
                throw new MessageException($"Invalid TUN route: {rule}");

            if (!_tunConfig.EnableIPv6 && address.AddressFamily == AddressFamily.InterNetworkV6)
                continue;

            var template = GetTemplate(ipv4Template, ipv6Template, address);
            EnsureTrackedRoute(template.FillTemplate(address.ToString(), (byte)cidr), address.AddressFamily);
        }
    }

    internal static async Task<(string ProxyAddress, IPAddress BypassAddress)> ResolveProxyAsync(SocksServer server)
    {
        // A local core supplies the IP it dials. Direct SOCKS must bypass the very same IP tun2socks uses.
        var proxy = await server.AutoResolveHostnameAsync();
        var remote = string.IsNullOrWhiteSpace(server.RemoteHostname)
            ? IPAddress.Parse(proxy)
            : await DnsUtils.LookupAsync(server.RemoteHostname, dns: Global.Settings.OutboundDNS)
              ?? throw new MessageException(i18N.Translate("Lookup Server hostname failed"));
        return (proxy, remote);
    }

    internal static async Task<IReadOnlyList<IPAddress>> ResolveEndpointIpsAsync(
        DnsEndpoint endpoint,
        bool allowIPv6,
        string label)
    {
        if (endpoint.TryGetIpAddress() is { } literalIp)
        {
            if (literalIp.AddressFamily == AddressFamily.InterNetworkV6 && !allowIPv6)
                throw new MessageException($"No IPv6 route template is available for {literalIp}.");
            return [literalIp];
        }

        var resolved = await DnsUtils.LookupAllAsync(endpoint.Host, dns: Global.Settings.OutboundDNS, timeout: 3000, useCache: false);
        var routable = resolved
            .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork ||
                         (ip.AddressFamily == AddressFamily.InterNetworkV6 && allowIPv6))
            .ToArray();

        if (routable.Length == 0)
            throw new MessageException($"Could not resolve {label} DNS endpoint host: {endpoint.Host}");

        return routable;
    }

    private void EnsureAddressHostRoute(NetRoute ipv4Template, NetRoute? ipv6Template, IPAddress address)
    {
        var template = GetTemplate(ipv4Template, ipv6Template, address);
        var prefix = address.AddressFamily == AddressFamily.InterNetwork ? (byte)32 : (byte)128;
        EnsureTrackedRoute(template.FillTemplate(address.ToString(), prefix), address.AddressFamily);
    }

    private static NetRoute GetTemplate(NetRoute ipv4Template, NetRoute? ipv6Template, IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return ipv4Template;

        if (address.AddressFamily == AddressFamily.InterNetworkV6 && ipv6Template.HasValue)
            return ipv6Template.Value;

        throw new MessageException($"No IPv6 route template is available for {address}.");
    }

    private void EnsureTrackedRoute(NetRoute route, AddressFamily family)
    {
        var status = RouteHelper.CreateRouteStatus(
            family,
            route.Network,
            route.Cidr,
            route.Gateway,
            (ulong)route.InterfaceIndex,
            route.Metric);

        if (status == 0)
        {
            _createdRoutes.Add((route, family));
            return;
        }

        if (status == ErrorObjectAlreadyExists)
        {
            Log.Information("CreateRoute already exists, reusing: {Address}/{Cidr} via {Gateway} interface {Interface} metric {Metric}",
                route.Network, route.Cidr, route.Gateway, route.InterfaceIndex, route.Metric);
            return;
        }

        var message = new Win32Exception((int)status).Message;
        Log.Warning("CreateRoute failed: {Address}/{Cidr} via {Gateway} interface {Interface} metric {Metric}, Windows status {Status} ({StatusName})",
            route.Network, route.Cidr, route.Gateway, route.InterfaceIndex, route.Metric, status, message);
        throw new MessageException($"Failed to create TUN route {route.Network}/{route.Cidr} via {route.Gateway}. Windows error {status}: {message}");
    }

    private bool NeedsIPv6Outbound()
    {
        if (_serverRemoteAddresses.Any(ip => ip.AddressFamily == AddressFamily.InterNetworkV6))
            return true;

        if (_tunConfig.BypassIPs.Concat(_mode.Bypass).Any(IsIPv6Route))
            return true;

        return !_tunConfig.UseCustomDNS &&
               DnsEndpoint.TryParse(Global.Settings.AioDNS.ChinaDNS, out var china) &&
               china.TryGetIpAddress() is { AddressFamily: AddressFamily.InterNetworkV6 };
    }

    private static bool IsIPv4(string value)
    {
        return IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetwork;
    }

    private static bool IsSubnetMask(string value)
    {
        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var hostBits = ~System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
        return (hostBits & unchecked(hostBits + 1)) == 0;
    }

    private static bool IsIPv6(string value)
    {
        return IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6;
    }

    private static bool IsIPAddress(string value)
    {
        return IPAddress.TryParse(value, out _);
    }

    private static bool IsIPv6Route(string value)
    {
        return RouteUtils.TryParseRoute(value, out var address, out _) &&
               address.AddressFamily == AddressFamily.InterNetworkV6;
    }

    #endregion
}
