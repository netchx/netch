using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Netch.Controllers;
using Netch.Interfaces;
using Netch.Models;
using Netch.Services;
using Netch.Utils;

namespace Netch.Servers;

public sealed class MihomoController : Guard, IServerController
{
    private const int RouteStartAttempts = 3;
    private static readonly TimeSpan RouteListenerReadyTimeout = TimeSpan.FromSeconds(3);
    private static readonly IReadOnlyDictionary<int, ushort> EmptyRoutePorts =
        new ReadOnlyDictionary<int, ushort>(new Dictionary<int, ushort>());
    private static readonly IReadOnlyList<IPAddress> EmptyFirstHops = Array.Empty<IPAddress>();
    private readonly bool _isCustomExecutable;

    public MihomoController(string? executablePath = null) : base(ResolveExecutable(executablePath), encoding: Encoding.UTF8)
    {
        _isCustomExecutable = !string.IsNullOrWhiteSpace(executablePath);
        if (_isCustomExecutable)
        {
            var dir = Path.GetDirectoryName(ExecutablePath);
            if (!string.IsNullOrEmpty(dir))
                Instance.StartInfo.WorkingDirectory = dir;
        }
    }

    private static string ResolveExecutable(string? executablePath) =>
        string.IsNullOrWhiteSpace(executablePath) ? "mihomo.exe" : CustomCoreHelper.ResolveExecutablePath(executablePath);

    public override string Name => "mihomo";
    private const string MainReady = "Mixed(http+socks)[netch] proxy listening at:";
    protected override IEnumerable<string> StartedKeywords => [MainReady];
    protected override IEnumerable<string> FailedKeywords => ["level=fatal", "Listener netch listen err:", "Listener route-"];
    private ListenerStartup? _startup;

    protected override bool IsReadyLine(string line) => _startup?.Observe(line) ?? base.IsReadyLine(line);

    // A failed UDP bind can still leave the TCP socket answering UDP ASSOCIATE.
    // Only Mihomo's per-listener success message confirms both binds completed.
    internal sealed class ListenerStartup(IEnumerable<int> ids)
    {
        private readonly HashSet<string> _pending = ids.Select(id =>
            $"SOCKS[{MihomoConfig.RouteListenerName(id)}] proxy listening at:").Append(MainReady).ToHashSet();

        internal bool Observe(string line)
        {
            if (!line.Contains("proxy listening at:", StringComparison.Ordinal))
                return false;
            lock (_pending)
            {
                _pending.RemoveWhere(marker => line.Contains(marker, StringComparison.Ordinal));
                return _pending.Count == 0;
            }
        }
    }

    public ushort? Socks5LocalPort { get; set; }
    public string? LocalAddress { get; set; }
    public IReadOnlyDictionary<int, ushort> RoutePorts { get; private set; } = EmptyRoutePorts;
    public IReadOnlyList<IPAddress> FirstHops { get; private set; } = EmptyFirstHops;

    public async Task<SocksServer> StartAsync(Server server)
    {
        if (!_isCustomExecutable)
            await CoreVersion.RequireStableAsync(ExecutablePath);

        var address = this.LocalAddress();
        var port = this.Socks5LocalPort();
        var upstream = await server.AutoResolveHostnameAsync();
        var config = MihomoConfig.Build(server, upstream, address, port);
        var arguments = await PrepareConfigAsync(config);
        try
        {
            await StartGuardAsync(arguments);
        }
        catch (MessageException error)
        {
            throw new MessageException(i18N.TranslateFormat("{0} See logging\\mihomo.log.", error.Message));
        }

        var localIp = ConnectAddress(address);
        try
        {
            await CheckSocksAsync(localIp, port);
            if (Instance.HasExited) throw new MessageException(i18N.Translate("Mihomo has exited."));
        }
        catch (Exception error) when (error is MessageException or IOException or SocketException or OperationCanceledException)
        {
            await StopAsync();
            throw new MessageException(i18N.TranslateFormat("Mihomo failed to start. {0} See logging\\mihomo.log.", error.Message));
        }

        return new SocksServer(localIp.ToString(), port, upstream);
    }

    public async Task<SocksServer> StartRoutesAsync(SceneRoutePlan plan)
    {
        var outbounds = MihomoConfig.ValidateRoutePlan(plan);
        plan = plan with { Outbounds = outbounds };
        var executablePath = ExecutablePath;
        if (!_isCustomExecutable)
            await CoreVersion.RequireStableAsync(executablePath);

        var address = this.LocalAddress();
        var mainPort = this.Socks5LocalPort();
        var localIp = ConnectAddress(address);

        var resolved = new Dictionary<Server, string>(MihomoConfig.ServerComparer);
        foreach (var server in MihomoConfig.GetFirstHopServers(outbounds))
            resolved.Add(server, await server.AutoResolveHostnameAsync());

        var firstHops = resolved.Values.Select(IPAddress.Parse).Distinct().ToArray();
        var firstHopAddresses = outbounds.ToDictionary(o => o.Id, o => resolved[o.Front ?? o.Server]);
        for (var attempt = 1; attempt <= RouteStartAttempts; attempt++)
        {
            List<MihomoPortLease> leases;
            try
            {
                leases = MihomoPortAllocator.Reserve(outbounds.Count, mainPort);
            }
            catch (Exception error) when (error is SocketException or InvalidOperationException)
            {
                throw new MessageException(i18N.TranslateFormat("Could not allocate local route ports. {0}", error.Message));
            }

            Dictionary<int, ushort> routePorts;
            string arguments;
            try
            {
                routePorts = outbounds.Zip(leases).ToDictionary(pair => pair.First.Id, pair => pair.Second.Port);
                var config = MihomoConfig.BuildRoutes(plan, firstHopAddresses, address, mainPort, routePorts);
                arguments = await PrepareConfigAsync(config);
            }
            finally
            {
                foreach (var lease in leases)
                    lease.Dispose();
            }

            try
            {
                _startup = new ListenerStartup(routePorts.Keys);
                await StartGuardAsync(arguments);
            }
            catch (MessageException error)
            {
                // StartGuardAsync already stopped the failed attempt.
                var failure = new MessageException(i18N.TranslateFormat("{0} See logging\\mihomo.log.", error.Message));
                if (attempt < RouteStartAttempts)
                {
                    ResetGuardProcess(executablePath);
                    continue;
                }
                throw failure;
            }

            try
            {
                await WaitForRouteListenersAsync(localIp, mainPort, routePorts, outbounds);
            }
            catch (Exception error) when (error is MessageException or IOException or SocketException or OperationCanceledException or TimeoutException)
            {
                await StopAsync();
                var failure = new MessageException(i18N.TranslateFormat("Mihomo failed to start. {0} See logging\\mihomo.log.", error.Message));
                if (attempt < RouteStartAttempts)
                {
                    ResetGuardProcess(executablePath);
                    continue;
                }
                throw failure;
            }

            RoutePorts = new ReadOnlyDictionary<int, ushort>(routePorts);
            FirstHops = firstHops;
            var remoteHostname = outbounds.Count > 0 ? firstHopAddresses[outbounds[0].Id] : string.Empty;
            return new SocksServer(localIp.ToString(), mainPort, remoteHostname);
        }

        throw new MessageException(i18N.Translate("Mihomo failed to start."));
    }

    public override async Task StopAsync()
    {
        try
        {
            await base.StopAsync();
        }
        finally
        {
            RoutePorts = EmptyRoutePorts;
            FirstHops = EmptyFirstHops;
            _startup = null;
        }
    }

    protected override void OnStartFailed() { }

    internal static IPAddress ConnectAddress(string listen)
    {
        var localIp = IPAddress.Parse(listen);
        if (localIp.Equals(IPAddress.Any)) return IPAddress.Loopback;
        if (localIp.Equals(IPAddress.IPv6Any)) return IPAddress.IPv6Loopback;
        return localIp;
    }

    private void ResetGuardProcess(string executablePath)
    {
        ChangeMainFile(executablePath);
        if (!_isCustomExecutable)
            return;
        var directory = Path.GetDirectoryName(executablePath);
        if (!string.IsNullOrEmpty(directory))
            Instance.StartInfo.WorkingDirectory = directory;
    }

    private async Task WaitForRouteListenersAsync(
        IPAddress localIp,
        ushort mainPort,
        IReadOnlyDictionary<int, ushort> routePorts,
        IReadOnlyList<SceneOutbound> outbounds)
    {
        using var timeout = new CancellationTokenSource(RouteListenerReadyTimeout);
        var probes = new List<Task>(outbounds.Count + 1)
        {
            WaitForSocksAsync(localIp, mainPort, requireUdp: true, timeout.Token)
        };
        foreach (var outbound in outbounds)
        {
            probes.Add(WaitForSocksAsync(
                IPAddress.Loopback,
                routePorts[outbound.Id],
                outbound.RequiresUdp,
                timeout.Token));
        }

        try
        {
            await Task.WhenAll(probes).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new MessageException(i18N.Translate("The local SOCKS5 listeners did not become ready."));
        }

        if (Instance.HasExited)
            throw new MessageException(i18N.Translate("Mihomo has exited."));
    }

    private async Task WaitForSocksAsync(IPAddress ip, ushort port, bool requireUdp, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Instance.HasExited)
                throw new MessageException(i18N.Translate("Mihomo has exited."));
            try
            {
                await CheckSocksAsync(ip, port, requireUdp, token);
                return;
            }
            catch (SocketException error) when (error.SocketErrorCode is
                SocketError.ConnectionRefused or SocketError.AddressNotAvailable or SocketError.TryAgain or SocketError.TimedOut)
            {
                await Task.Delay(25, token);
            }
        }
    }

    private async Task<string> PrepareConfigAsync(Dictionary<string, object?> config)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Global.NetchDir, "data"));
        var path = Path.Combine(Global.NetchDir, Constants.TempConfig);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(config, ProxyConfigJson.Instance.DictionaryStringObject));
        var arguments = $"-d \"{directory.FullName}\" -f \"{path}\"";
        await CheckConfigAsync(arguments);
        return arguments;
    }

    private async Task CheckConfigAsync(string arguments)
    {
        using var check = Process.Start(new ProcessStartInfo(Instance.StartInfo.FileName, $"-t {arguments}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Instance.StartInfo.WorkingDirectory
        }) ?? throw new MessageException(i18N.Translate("Could not start the Mihomo configuration check."));
        var stdout = check.StandardOutput.ReadToEndAsync();
        var stderr = check.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await check.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!check.HasExited) check.Kill();
            throw new MessageException(i18N.Translate("The Mihomo configuration check timed out."));
        }

        if (check.ExitCode != 0)
        {
            await File.WriteAllTextAsync(LogPath, (await stdout) + (await stderr));
            throw new MessageException(i18N.Translate("The Mihomo configuration check failed. See logging\\mihomo.log."));
        }
    }

    private static async Task CheckSocksAsync(IPAddress ip, ushort port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await CheckSocksAsync(ip, port, requireUdp: false, timeout.Token);
    }

    private static async Task CheckSocksAsync(IPAddress ip, ushort port, bool requireUdp, CancellationToken token)
    {
        using var client = new TcpClient(ip.AddressFamily);
        await client.ConnectAsync(ip, port, token);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, token);
        var reply = new byte[2];
        await stream.ReadExactlyAsync(reply, token);
        if (reply[0] != 5 || reply[1] != 0)
            throw new MessageException(i18N.Translate("The local SOCKS5 handshake failed."));
        if (!requireUdp)
            return;

        await stream.WriteAsync(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 }, token);
        var udpReply = new byte[4];
        await stream.ReadExactlyAsync(udpReply, token);
        if (udpReply[0] != 5 || udpReply[1] != 0)
            throw new MessageException(i18N.Translate("The local SOCKS5 UDP handshake failed."));
    }
}

internal sealed class MihomoPortLease : IDisposable
{
    private Socket? _tcp;
    private Socket? _udp;

    internal ushort Port { get; }

    internal MihomoPortLease(ushort port, Socket tcp, Socket udp)
    {
        Port = port;
        _tcp = tcp;
        _udp = udp;
    }

    public void Dispose()
    {
        _tcp?.Dispose();
        _udp?.Dispose();
        _tcp = null;
        _udp = null;
    }
}

internal static class MihomoPortAllocator
{
    private const int MaxCandidates = 4096;

    internal static List<MihomoPortLease> Reserve(int count, ushort excludedPort)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var leases = new List<MihomoPortLease>(count);
        var ports = new HashSet<ushort>();
        try
        {
            for (var attempt = 0; leases.Count < count && attempt < MaxCandidates; attempt++)
            {
                Socket? tcp = null;
                Socket? udp = null;
                try
                {
                    tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                    {
                        ExclusiveAddressUse = true
                    };
                    tcp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    var port = (ushort)((IPEndPoint)tcp.LocalEndPoint).Port;
                    if (port == excludedPort || ports.Contains(port))
                        continue;

                    udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                    {
                        ExclusiveAddressUse = true
                    };
                    udp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                    leases.Add(new MihomoPortLease(port, tcp, udp));
                    ports.Add(port);
                    tcp = null;
                    udp = null;
                }
                catch (SocketException)
                {
                    continue;
                }
                finally
                {
                    tcp?.Dispose();
                    udp?.Dispose();
                }
            }

            if (leases.Count != count)
                throw new InvalidOperationException($"Could not reserve {count} local TCP/UDP ports.");
            return leases;
        }
        catch
        {
            foreach (var lease in leases)
                lease.Dispose();
            throw;
        }
    }
}
