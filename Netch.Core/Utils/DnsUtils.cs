using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DnsClient;
using DnsClient.Protocol;
using Netch.Services;

namespace Netch.Utils;

public static class DnsUtils
{
    /// <summary>
    ///     The system resolver has no timeout of its own. Keep an upper bound so a
    ///     broken network cannot leave callers waiting indefinitely, but stay
    ///     lenient enough for slow first lookups.
    /// </summary>
    private const int SystemResolverTimeout = 10000;

    private const long CacheTtlMs = 5 * 60 * 1000;

    private readonly record struct CacheEntry(IPAddress[] Addresses, long ExpiresAtTicks);

    /// <summary>
    ///     TTL-bounded DNS caches split by address family.
    ///     Keep Unspecified in its own bucket so single-family lookups never poison it.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Hostname, string? Dns), CacheEntry> CacheAny = new();
    private static readonly ConcurrentDictionary<(string Hostname, string? Dns), CacheEntry> Cache = new();
    private static readonly ConcurrentDictionary<(string Hostname, string? Dns), CacheEntry> Cache6 = new();

    /// <summary>
    ///     Lookups run concurrently and identical requests share one query.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Hostname, AddressFamily Inet, string? Dns, long Generation), AsyncLazy<IPAddress[]>> InFlight = new();

    private static readonly ConcurrentDictionary<string, LookupClient> Clients = new(StringComparer.Ordinal);
    private static long _cacheGeneration;

    public static async Task<IPAddress?> LookupAsync(string hostname, AddressFamily inet = AddressFamily.Unspecified,
        int timeout = 3000, string? dns = null, bool useCache = true)
    {
        var addresses = await LookupAllAsync(hostname, inet, timeout, dns, useCache);
        return addresses.FirstOrDefault();
    }

    public static async Task<IPAddress[]> LookupAllAsync(
        string hostname,
        AddressFamily inet = AddressFamily.Unspecified,
        int timeout = 3000,
        string? dns = null,
        bool useCache = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(hostname))
            return [];

        hostname = hostname.Trim();

        if (IPAddress.TryParse(hostname, out var ip))
        {
            if (inet == AddressFamily.Unspecified || ip.AddressFamily == inet)
                return [ip];

            return [];
        }

        ct.ThrowIfCancellationRequested();

        var endpoint = DnsEndpoint.ParseOutbound(dns);
        var normalizedDns = endpoint?.Normalized;
        var normalizedHostname = hostname.ToLowerInvariant();
        if (useCache && GetCached((normalizedHostname, normalizedDns), inet) is { Length: > 0 } cached)
            return cached;

        var generation = Interlocked.Read(ref _cacheGeneration);
        var key = (normalizedHostname, inet, normalizedDns, generation);
        var lookup = InFlight.GetOrAdd(key,
            k => new AsyncLazy<IPAddress[]>(async () =>
            {
                try
                {
                    return await LookupNoCacheAsync(k.Hostname, k.Inet, timeout, endpoint, k.Generation);
                }
                finally
                {
                    InFlight.TryRemove(k, out _);
                }
            }));

        try
        {
            return await lookup.GetValueAsync().WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.Verbose(e, "Lookup hostname {Hostname} failed", hostname);
            return [];
        }
    }

    private static IPAddress[]? GetCached((string Hostname, string? Dns) key, AddressFamily inet)
    {
        return inet switch
        {
            AddressFamily.Unspecified => TryGetValid(CacheAny, key),
            AddressFamily.InterNetwork => TryGetValid(Cache, key),
            AddressFamily.InterNetworkV6 => TryGetValid(Cache6, key),
            _ => throw new ArgumentOutOfRangeException(nameof(inet))
        };
    }

    private static IPAddress[]? TryGetValid(ConcurrentDictionary<(string Hostname, string? Dns), CacheEntry> cache, (string Hostname, string? Dns) key)
    {
        if (!cache.TryGetValue(key, out var entry))
            return null;

        if (Environment.TickCount64 < entry.ExpiresAtTicks)
            return entry.Addresses;

        cache.TryRemove(new KeyValuePair<(string Hostname, string? Dns), CacheEntry>(key, entry));
        return null;
    }

    private static async Task<IPAddress[]> LookupNoCacheAsync(string hostname, AddressFamily inet, int timeout,
        DnsEndpoint? endpoint, long generation)
    {
        var dns = endpoint?.Normalized;
        IPAddress[] addresses = [];
        if (endpoint != null)
            addresses = await QueryCustomDnsAsync(hostname, inet, timeout, endpoint);

        if (addresses.Length == 0)
            addresses = await QuerySystemDnsAsync(hostname, inet, timeout, isFallback: endpoint != null);

        var filtered = addresses
            .Where(i => inet == AddressFamily.Unspecified || i.AddressFamily == inet)
            .OrderBy(i => i.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .Distinct()
            .ToArray();

        if (filtered.Length == 0)
            return [];

        if (Interlocked.Read(ref _cacheGeneration) != generation)
            return filtered;

        var expiresAt = Environment.TickCount64 + CacheTtlMs;
        if (inet == AddressFamily.Unspecified)
        {
            CacheAny[(hostname, dns)] = new CacheEntry(filtered, expiresAt);
            var v4 = filtered.Where(i => i.AddressFamily == AddressFamily.InterNetwork).ToArray();
            var v6 = filtered.Where(i => i.AddressFamily == AddressFamily.InterNetworkV6).ToArray();
            if (v4.Length > 0)
                Cache[(hostname, dns)] = new CacheEntry(v4, expiresAt);
            if (v6.Length > 0)
                Cache6[(hostname, dns)] = new CacheEntry(v6, expiresAt);
        }
        else if (inet == AddressFamily.InterNetwork)
        {
            Cache[(hostname, dns)] = new CacheEntry(filtered, expiresAt);
        }
        else if (inet == AddressFamily.InterNetworkV6)
        {
            Cache6[(hostname, dns)] = new CacheEntry(filtered, expiresAt);
        }

        return filtered;
    }

    private static async Task<IPAddress[]> QueryCustomDnsAsync(string hostname, AddressFamily inet, int timeout, DnsEndpoint endpoint)
    {
        if (endpoint.Transport is DnsTransport.Tls or DnsTransport.Https)
            return await QueryEncryptedDnsAsync(hostname, inet, timeout, endpoint);

        var client = Clients.GetOrAdd(endpoint.Normalized, _ => new LookupClient(new LookupClientOptions(
            new IPEndPoint(IPAddress.Parse(endpoint.Host), endpoint.Port))
        {
            UseCache = false,
            UseTcpOnly = endpoint.Transport == DnsTransport.Tcp,
            Retries = 1,
            Timeout = TimeSpan.FromMilliseconds(3000)
        }));

        using var cts = new CancellationTokenSource(Math.Max(500, timeout));
        try
        {
            var ipv4Task = inet is AddressFamily.Unspecified or AddressFamily.InterNetwork
                ? QuerySingleRecordAsync(client, hostname, QueryType.A, cts.Token)
                : null;
            var ipv6Task = inet is AddressFamily.Unspecified or AddressFamily.InterNetworkV6
                ? QuerySingleRecordAsync(client, hostname, QueryType.AAAA, cts.Token)
                : null;

            var list = new List<IPAddress>();
            if (ipv4Task != null)
                list.AddRange(await ipv4Task);
            if (ipv6Task != null)
                list.AddRange(await ipv6Task);

            return list.ToArray();
        }
        catch (Exception e)
        {
            Log.Verbose(e, "Custom DNS lookup for {Hostname} via {Dns} failed, falling back to system DNS", hostname, endpoint);
            return [];
        }
    }

    internal static async Task<IPAddress[]> QueryEncryptedDnsAsync(string hostname, AddressFamily inet, int timeout,
        DnsEndpoint endpoint, Func<HttpMessageHandler>? dohHandlerFactory = null)
    {
        using var cts = new CancellationTokenSource(Math.Max(500, timeout));
        Func<DnsEndpoint, IReadOnlyList<IPAddress>?, Netch.Servers.SocksServer?, HttpMessageHandler>? handlerFactory = dohHandlerFactory == null
            ? null
            : (_, _, _) => dohHandlerFactory();
        using var upstream = new AioDnsServer.AioDnsUpstreamClient("outbound", endpoint, null, null, handlerFactory);
        try
        {
            var queries = new List<Task<IPAddress[]>>();
            if (inet is AddressFamily.Unspecified or AddressFamily.InterNetwork)
                queries.Add(QueryWireAsync(upstream, hostname, QueryType.A, cts.Token));
            if (inet is AddressFamily.Unspecified or AddressFamily.InterNetworkV6)
                queries.Add(QueryWireAsync(upstream, hostname, QueryType.AAAA, cts.Token));

            return (await Task.WhenAll(queries)).SelectMany(addresses => addresses).ToArray();
        }
        catch (Exception e)
        {
            Log.Verbose(e, "Custom DNS lookup for {Hostname} via {Transport} {Host} failed", hostname, endpoint.Transport, endpoint.Host);
            return [];
        }
    }

    private static async Task<IPAddress[]> QueryWireAsync(AioDnsServer.AioDnsUpstreamClient upstream,
        string hostname, QueryType type, CancellationToken ct)
    {
        try
        {
            using var stream = new MemoryStream();
            var id = (ushort)Random.Shared.Next(ushort.MaxValue + 1);
            var header = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(header, id);
            header[2] = 1;
            header[5] = 1;
            stream.Write(header);
            var name = DnsString.Parse(hostname).Value;
            var asciiHost = name.TrimEnd('.');
            foreach (var label in asciiHost.Split('.'))
            {
                stream.WriteByte((byte)label.Length);
                stream.Write(Encoding.ASCII.GetBytes(label));
            }
            stream.Write([0, 0, (byte)type, 0, 1]);
            var response = await upstream.ExchangeAsync(stream.ToArray(), ct);
            if (response.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(response) != id ||
                (response[2] & 0x82) != 0x80 || (response[3] & 0x0f) != 0 ||
                BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(4)) != 1 ||
                !DnsWireMessage.TryParseQuestion(response, out var question, out var questionType, out var end) ||
                questionType != (ushort)type ||
                BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(end - 2)) != (ushort)QueryClass.IN ||
                !question.Equals(asciiHost, StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            var reader = new DnsDatagramReader(response, end);
            var count = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(6));
            var answers = new AddressAnswers();
            for (var i = 0; i < count; i++)
            {
                var owner = reader.ReadDnsName().Value;
                var recordType = reader.ReadUInt16NetworkOrder();
                var recordClass = reader.ReadUInt16NetworkOrder();
                reader.ReadUInt32NetworkOrder();
                var length = reader.ReadUInt16NetworkOrder();
                if (recordClass == (ushort)QueryClass.IN && recordType == (ushort)ResourceRecordType.CNAME)
                {
                    var start = reader.Index;
                    var target = reader.ReadDnsName().Value;
                    if (reader.Index - start != length)
                        return [];
                    answers.Aliases[owner] = target;
                }
                else if (recordClass == (ushort)QueryClass.IN && recordType == (ushort)type && length == (type == QueryType.A ? 4 : 16))
                    answers.Addresses.Add((owner, new IPAddress(reader.ReadBytes(length).AsSpan())));
                else
                    reader.Advance(length);
            }
            return answers.Resolve(name);
        }
        catch (Exception e)
        {
            Log.Verbose(e, "DNS {Type} query for {Hostname} via {Host} failed", type, hostname, upstream.Endpoint.Host);
            return [];
        }
    }

    private static async Task<IEnumerable<IPAddress>> QuerySingleRecordAsync(LookupClient client, string hostname, QueryType type, CancellationToken ct)
    {
        try
        {
            var request = new DnsQuestion(hostname, type);
            var response = await client.QueryAsync(request, ct);
            if (response.Questions is not [var question] || question.QuestionClass != QueryClass.IN ||
                question.QuestionType != type ||
                !string.Equals(question.QueryName.Value, request.QueryName.Value, StringComparison.OrdinalIgnoreCase))
                return [];

            var answers = new AddressAnswers();
            foreach (var record in response.Answers)
            {
                if (record.RecordClass != QueryClass.IN)
                    continue;
                if (record is CNameRecord alias)
                    answers.Aliases[alias.DomainName.Value] = alias.CanonicalName.Value;
                else if (record is AddressRecord address && address.RecordType == (ResourceRecordType)type)
                    answers.Addresses.Add((address.DomainName.Value, address.Address));
            }
            return answers.Resolve(request.QueryName.Value);
        }
        catch (Exception)
        {
            return [];
        }
    }

    // A response may list addresses before aliases and include unrelated answers.
    private sealed class AddressAnswers
    {
        public readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<(string Owner, IPAddress Address)> Addresses = [];

        public IPAddress[] Resolve(string name)
        {
            for (var hops = 0; Aliases.TryGetValue(name, out var target); hops++)
            {
                if (hops >= Aliases.Count)
                    return []; // CNAME loop
                name = target;
            }
            return Addresses.Where(a => string.Equals(a.Owner, name, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Address).ToArray();
        }
    }

    private static async Task<IPAddress[]> QuerySystemDnsAsync(string hostname, AddressFamily inet, int timeout, bool isFallback)
    {
        var bounded = isFallback ? Math.Clamp(timeout, 1500, 3000) : Math.Max(timeout, SystemResolverTimeout);
        using var cts = new CancellationTokenSource(bounded);
        try
        {
            return inet == AddressFamily.Unspecified
                ? await Dns.GetHostAddressesAsync(hostname, cts.Token)
                : await Dns.GetHostAddressesAsync(hostname, inet, cts.Token);
        }
        catch (Exception e)
        {
            Log.Verbose(e, "System DNS lookup for {Hostname} failed", hostname);
            return [];
        }
    }

    public static void ClearCache()
    {
        Interlocked.Increment(ref _cacheGeneration);
        CacheAny.Clear();
        Cache.Clear();
        Cache6.Clear();
    }

    public static string AppendPort(string host, ushort port = 53)
    {
        if (!host.Contains(':'))
            return host + $":{port}";

        return host;
    }
}
