using System.ComponentModel;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Windows.Win32;
using Windows.Win32.Networking.WinSock;
using Windows.Win32.NetworkManagement.IpHelper;
using Netch.Interops;
using Netch.Models;

namespace Netch.Utils;

public static class NetworkInterfaceUtils
{
    public static NetworkInterface GetBest(AddressFamily addressFamily = AddressFamily.InterNetwork)
    {
        string ipAddress;
        switch (addressFamily)
        {
            case AddressFamily.InterNetwork:
                ipAddress = "114.114.114.114";
                break;
            case AddressFamily.InterNetworkV6:
                var gateway = new StringBuilder(46);
                if (!RouteHelper.GetBestRouteTemplate(addressFamily, "2001:4860:4860::8888", gateway, (uint)gateway.Capacity, out var index))
                    throw new MessageException("GetBestRoute IPv6 搜索失败");

                return Get((int)index);
            default:
                throw new InvalidOperationException();
        }

        if (PInvoke.GetBestRoute(BitConverter.ToUInt32(IPAddress.Parse(ipAddress).GetAddressBytes(), 0), 0, out var route) != 0)
            throw new MessageException("GetBestRoute 搜索失败");

        return Get((int)route.dwForwardIfIndex);
    }

    public static NetworkInterface Get(int interfaceIndex)
    {
        return NetworkInterface.GetAllNetworkInterfaces().First(n => n.GetIndex() == interfaceIndex);
    }

    public static NetworkInterface Get(Func<NetworkInterface, bool> expression)
    {
        return NetworkInterface.GetAllNetworkInterfaces().First(expression);
    }

    internal static unsafe Action PrioritizeInterface(int index, AddressFamily family)
    {
        var row = new MIB_IPINTERFACE_ROW
        {
            Family = family == AddressFamily.InterNetworkV6 ? ADDRESS_FAMILY.AF_INET6 : ADDRESS_FAMILY.AF_INET,
            InterfaceIndex = checked((uint)index)
        };
        CheckNetworkResult("GetIpInterfaceEntry", index, (uint)PInvoke.GetIpInterfaceEntry(&row));
        var original = row;
        SetMetric(row, false, 1);
        return () =>
        {
            // Query by LUID so an adapter reusing this index cannot inherit our settings.
            var current = new MIB_IPINTERFACE_ROW { Family = original.Family, InterfaceLuid = original.InterfaceLuid };
            CheckNetworkResult("GetIpInterfaceEntry", index, (uint)PInvoke.GetIpInterfaceEntry(&current));
            SetMetric(current, original.UseAutomaticMetric, original.Metric);
        };
    }

    private static unsafe void SetMetric(MIB_IPINTERFACE_ROW row, bool automatic, uint metric)
    {
        row.UseAutomaticMetric = automatic;
        row.Metric = metric;
        if (row.Family == ADDRESS_FAMILY.AF_INET)
            row.SitePrefixLength = 0;
        CheckNetworkResult("SetIpInterfaceEntry", (int)row.InterfaceIndex, (uint)PInvoke.SetIpInterfaceEntry(&row));
    }

    internal static void CheckNetworkResult(string operation, int index, uint status)
    {
        if (status != 0)
            throw new MessageException($"{operation} (interface {index}) failed: {status} ({new Win32Exception((int)status).Message})");
    }
}

public static class NetworkInterfaceExtension
{
    public static int GetIndex(this NetworkInterface ni)
    {
        var ipProperties = ni.GetIPProperties();
        if (ni.Supports(NetworkInterfaceComponent.IPv4))
            return ipProperties.GetIPv4Properties().Index;

        if (ni.Supports(NetworkInterfaceComponent.IPv6))
            return ipProperties.GetIPv6Properties().Index;

        throw new Exception();
    }

    public static void SetDns(this NetworkInterface ni, string primaryDns, string? secondDns = null)
    {
        string VerifyDns(string s)
        {
            s = s.Trim();
            if (s.IsNullOrEmpty())
                throw new ArgumentException("DNS format invalid", nameof(primaryDns));

            return s;
        }

        primaryDns = VerifyDns(primaryDns);
        if (secondDns != null)
            secondDns = VerifyDns(secondDns);

        var index = ni.GetIndex();
        using var searcher = new ManagementObjectSearcher(
            $"SELECT * FROM Win32_NetworkAdapterConfiguration WHERE InterfaceIndex = {index}");
        using var adapters = searcher.Get();
        using var mo = adapters.Cast<ManagementObject>().SingleOrDefault() ??
            throw new MessageException($"No network adapter for interface {index}.");

        var dns = new[] { primaryDns };
        if (secondDns != null)
            dns = dns.Append(secondDns).ToArray();

        using var inPar = mo.GetMethodParameters("SetDNSServerSearchOrder");
        inPar["DNSServerSearchOrder"] = dns;

        using var result = mo.InvokeMethod("SetDNSServerSearchOrder", inPar, null);
        // A reboot-required result (1) is not usable by the current TUN session.
        CheckDnsResult(index, result?["ReturnValue"]);
    }

    internal static void CheckDnsResult(int index, object? result)
    {
        if (result is not 0u)
            throw new MessageException($"SetDNSServerSearchOrder (interface {index}) failed: {result ?? "no status"}");
    }
}
