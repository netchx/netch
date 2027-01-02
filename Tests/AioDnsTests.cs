#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
public class AioDnsTests
{
    private sealed class StubDohHandler(Func<byte[], HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("application/dns-message", request.Content?.Headers.ContentType?.MediaType);
            var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            return responder(body);
        }
    }

    private sealed class BlockedDohHandler(int limit) : HttpMessageHandler
    {
        public readonly TaskCompletionSource Full = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Overflow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        public int Active => Volatile.Read(ref _active);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var count = Interlocked.Increment(ref _active);
            try
            {
                if (count == limit)
                    Full.TrySetResult();
                if (count > limit)
                    Overflow.TrySetResult();
                await Release.Task.WaitAsync(token);
                var query = await request.Content!.ReadAsByteArrayAsync(token);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(BuildSimpleAResponse(query, [192, 0, 2, 1]))
                };
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OverloadWaitsForCapacityAndResumes(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var limit = tcp ? AioDnsServer.MaxTcpClients : AioDnsServer.MaxUdpQueries;
        using var handler = new BlockedDohHandler(limit);
        Assert.IsTrue(DnsEndpoint.TryParse("https://example.org/dns-query", out var endpoint));
        await using var server = new AioDnsServer(new AioDnsOptions
        {
            ListenPort = 0, ChinaEndpoint = endpoint, OtherEndpoint = endpoint,
            DohHandlerFactory = (_, _, _) => handler
        });
        await server.StartAsync(ct);
        async Task QueryAsync(ushort id)
        {
            var query = BuildDnsQuery(id, "load.example");
            byte[] reply;
            if (tcp)
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, server.BoundTcpPort, ct);
                await using var stream = client.GetStream();
                byte[] prefix = new byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(prefix, (ushort)query.Length);
                await stream.WriteAsync(prefix, ct);
                await stream.WriteAsync(query, ct);
                await stream.ReadExactlyAsync(prefix, ct);
                reply = new byte[BinaryPrimitives.ReadUInt16BigEndian(prefix)];
                await stream.ReadExactlyAsync(reply, ct);
            }
            else
            {
                using var client = new UdpClient();
                await client.SendAsync(query, new IPEndPoint(IPAddress.Loopback, server.BoundUdpPort), ct);
                reply = (await client.ReceiveAsync(ct)).Buffer;
            }
            Assert.AreEqual(id, BinaryPrimitives.ReadUInt16BigEndian(reply));
            Assert.AreEqual(1, DnsWireMessage.ReadAnswerCount(reply));
        }

        var tasks = new Task[limit + 1];
        for (ushort i = 0; i < tasks.Length; i++)
            tasks[i] = QueryAsync(i);
        await handler.Full.Task.WaitAsync(ct);
        await Task.WhenAny(handler.Overflow.Task, Task.Delay(150, ct));
        handler.Release.TrySetResult();
        await Task.WhenAll(tasks);
        Assert.IsFalse(handler.Overflow.Task.IsCompleted);
    }

    [TestMethod]
    public async Task StopCancelsSaturatedDnsRequests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var handler = new BlockedDohHandler(AioDnsServer.MaxUdpQueries);
        Assert.IsTrue(DnsEndpoint.TryParse("https://example.org/dns-query", out var endpoint));
        await using var server = new AioDnsServer(new AioDnsOptions
        {
            ListenPort = 0, ChinaEndpoint = endpoint, OtherEndpoint = endpoint,
            DohHandlerFactory = (_, _, _) => handler
        });
        await server.StartAsync(ct);
        using var client = new UdpClient();
        for (ushort id = 0; id < AioDnsServer.MaxUdpQueries; id++)
            await client.SendAsync(BuildDnsQuery(id, "load.example"), new IPEndPoint(IPAddress.Loopback, server.BoundUdpPort), ct);
        await handler.Full.Task.WaitAsync(ct);
        await server.StopAsync().WaitAsync(ct);
        Assert.AreEqual(0, handler.Active);
    }

    [TestMethod]
    public async Task FailedQueriesAreLoggedWithinTheSessionLimit()
    {
        var root = Directory.CreateTempSubdirectory("netch-dns-logs-");
        try
        {
            var path = Path.Combine(root.FullName, "dns.log");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            Assert.IsTrue(DnsEndpoint.TryParse("https://example.org/dns-query", out var endpoint));
            var calls = 0;
            await using var server = new AioDnsServer(new AioDnsOptions
            {
                ListenPort = 0, LogFilePath = path, ChinaEndpoint = endpoint, OtherEndpoint = endpoint,
                DohHandlerFactory = (_, _, _) => new StubDohHandler(_ => throw new IOException(
                    ++calls == 1 ? "upstream failure" : new string('x', AioDnsServer.MaxLogBytes)))
            });
            await server.StartAsync(ct);
            using var client = new UdpClient();
            for (ushort id = 1; id <= 2; id++)
            {
                await client.SendAsync(BuildDnsQuery(id, "failed.example"), new IPEndPoint(IPAddress.Loopback, server.BoundUdpPort), ct);
                var reply = await client.ReceiveAsync(ct);
                Assert.AreEqual(2, reply.Buffer[3] & 15);
                if (id == 1)
                {
                    using var log = new StreamReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    StringAssert.Contains(log.ReadToEnd(), "upstream failure");
                }
            }
            await server.StopAsync();
            Assert.AreEqual(2, calls);
            Assert.IsTrue(new FileInfo(path).Length <= AioDnsServer.MaxLogBytes);
            StringAssert.Contains(File.ReadAllText(path), "upstream failure");
        }
        finally { root.Delete(true); }
    }

    private static byte[] BuildDnsQuery(ushort txId, string domain, ushort qtype = 1)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[..2], txId);
        header[2] = 0x01; // RD = 1
        header[3] = 0x00;
        BinaryPrimitives.WriteUInt16BigEndian(header[4..6], 1); // QDCOUNT = 1
        ms.Write(header);

        foreach (var label in domain.TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);

        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(tail[..2], qtype);
        BinaryPrimitives.WriteUInt16BigEndian(tail[2..4], 1); // IN
        ms.Write(tail);
        return ms.ToArray();
    }

    private static byte[] BuildSimpleAResponse(byte[] query, byte[] ipv4, bool truncated = false)
    {
        if (truncated)
        {
            var tc = (byte[])query.Clone();
            tc[2] = (byte)((query[2] & 0x79) | 0x80 | 0x02);
            tc[3] = 0x80;
            return tc;
        }

        var resp = new byte[query.Length + 16];
        query.CopyTo(resp, 0);
        resp[2] = (byte)((query[2] & 0x79) | 0x80);
        resp[3] = 0x80;
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(6, 2), 1); // ANCOUNT = 1
        var p = query.Length;
        resp[p++] = 0xC0;
        resp[p++] = 0x0C;
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(p, 2), 1); // A
        p += 2;
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(p, 2), 1); // IN
        p += 2;
        BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(p, 4), 60);
        p += 4;
        BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(p, 2), 4);
        p += 2;
        ipv4.CopyTo(resp, p);
        return resp;
    }

    [TestMethod]
    public void DomainRuleMatcherMatchesExactSubdomainAndInAddrArpaCorrectly()
    {
        var matcher = new DomainRuleMatcher(["# comment", "baidu.com.", "qq.com"]);

        Assert.AreEqual(2, matcher.Count);
        Assert.IsTrue(matcher.IsChinaDomain("baidu.com"));
        Assert.IsTrue(matcher.IsChinaDomain("www.baidu.com."));
        Assert.IsTrue(matcher.IsChinaDomain("api.map.baidu.com"));
        Assert.IsFalse(matcher.IsChinaDomain("notbaidu.com"));
        Assert.IsFalse(matcher.IsChinaDomain("google.com"));

        Assert.IsTrue(DomainRuleMatcher.IsInAddrArpa("1.0.0.127.in-addr.arpa."));
        Assert.IsTrue(DomainRuleMatcher.IsInAddrArpa("IN-ADDR.ARPA"));
        Assert.IsFalse(DomainRuleMatcher.IsInAddrArpa("example.in-addr.arpa.com"));
    }

    [TestMethod]
    public void DnsWireMessageParsesQuestionsAndBuildsPtrAndServFail()
    {
        var query = BuildDnsQuery(0x1234, "sub.example.com", 28);
        Assert.IsTrue(DnsWireMessage.TryParseQuestion(query, out var qname, out var qtype, out var qEnd));
        Assert.AreEqual("sub.example.com", qname);
        Assert.AreEqual((ushort)28, qtype);
        Assert.AreEqual(query.Length, qEnd);

        var ptrQuery = BuildDnsQuery(0xABCD, "1.0.0.127.in-addr.arpa", 12);
        var ptrReply = DnsWireMessage.BuildNetchPtrReply(ptrQuery);
        Assert.AreEqual(0xABCD, BinaryPrimitives.ReadUInt16BigEndian(ptrReply.AsSpan(0, 2)));
        Assert.AreEqual(1, BinaryPrimitives.ReadUInt16BigEndian(ptrReply.AsSpan(6, 2)));
        StringAssert.Contains(Encoding.ASCII.GetString(ptrReply), "Netch");

        var fail = DnsWireMessage.BuildServFail(query);
        Assert.AreEqual(0x1234, BinaryPrimitives.ReadUInt16BigEndian(fail.AsSpan(0, 2)));
        Assert.AreEqual(2, fail[3] & 0x0F);
    }

    [TestMethod]
    public async Task OutboundDnsQueriesExplicitTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        async Task ReplyAsync()
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = client.GetStream();
            var header = new byte[2];
            await stream.ReadExactlyAsync(header, timeout.Token);
            var query = new byte[BinaryPrimitives.ReadUInt16BigEndian(header)];
            await stream.ReadExactlyAsync(query, timeout.Token);
            Assert.IsTrue(DnsWireMessage.TryParseQuestion(query, out _, out _, out var questionEnd));
            BinaryPrimitives.WriteUInt16BigEndian(query.AsSpan(10, 2), 0);
            var response = BuildSimpleAResponse(query[..questionEnd], [192, 0, 2, 53]);
            BinaryPrimitives.WriteUInt16BigEndian(header, (ushort)response.Length);
            await stream.WriteAsync(header, timeout.Token);
            await stream.WriteAsync(response, timeout.Token);
        }

        var reply = ReplyAsync();
        var addresses = await DnsUtils.LookupAllAsync("custom-port.test", AddressFamily.InterNetwork,
            dns: $"tcp://127.0.0.1:{port}", useCache: false, ct: timeout.Token);
        await reply;
        CollectionAssert.AreEqual(new[] { IPAddress.Parse("192.0.2.53") }, addresses);
    }

    [TestMethod]
    public async Task OutboundDnsQueriesDoHAndParsesAddress()
    {
        Assert.IsTrue(DnsEndpoint.TryParse("https://127.0.0.1/dns-query", out var endpoint));
        var addresses = await DnsUtils.QueryEncryptedDnsAsync("outbound-doh.test", AddressFamily.InterNetwork, 3000,
            endpoint, () => new StubDohHandler(body =>
            {
                Assert.IsTrue(DnsWireMessage.TryParseQuestion(body, out var qname, out var qtype, out _));
                Assert.AreEqual("outbound-doh.test", qname);
                Assert.AreEqual((ushort)1, qtype);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(BuildSimpleAResponse(body, [192, 0, 2, 53]))
                };
            }));

        CollectionAssert.AreEqual(new[] { IPAddress.Parse("192.0.2.53") }, addresses);
    }

    // Include an unrelated A record first, then the actual address before its CNAME.
    private static byte[] BuildAliasResponse(byte[] query, bool loop = false)
    {
        Assert.IsTrue(DnsWireMessage.TryParseQuestion(query, out _, out _, out var end));
        var response = query[..end];
        response[2] = 0x81;
        response[3] = 0x80;
        response[7] = 3;
        response[10] = response[11] = 0;
        var target = (byte)(end + 21);
        return [
            .. response,
            5, .. "other"u8, 0, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 99,
            5, .. "alias"u8, 0, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 53,
            0xc0, 12, 0, 5, 0, 1, 0, 0, 0, 60, 0, 2, 0xc0, loop ? (byte)12 : target
        ];
    }

    [TestMethod]
    public async Task OutboundDohFollowsOnlyMatchingAliasesAndRejectsInvalidQuestions()
    {
        Assert.IsTrue(DnsEndpoint.TryParse("https://127.0.0.1/dns-query", out var endpoint));
        Task<IPAddress[]> Resolve(Func<byte[], byte[]> reply) =>
            DnsUtils.QueryEncryptedDnsAsync("node.test.", AddressFamily.InterNetwork, 3000, endpoint,
                () => new StubDohHandler(body => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(reply(body))
                }));

        CollectionAssert.AreEqual(new[] { IPAddress.Parse("192.0.2.53") }, await Resolve(q => BuildAliasResponse(q)));
        Assert.IsEmpty(await Resolve(q => BuildAliasResponse(q, loop: true)));
        Assert.IsEmpty(await Resolve(q =>
        {
            q[^1] = 3; // CH instead of IN
            return BuildSimpleAResponse(q, [192, 0, 2, 99]);
        }));
    }

    [TestMethod]
    public async Task OutboundDohAcceptsCompressedIpv6AnswersForInternationalNames()
    {
        Assert.IsTrue(DnsEndpoint.TryParse("https://[::1]:8443/dns-query", out var endpoint));
        var expected = IPAddress.Parse("2001:db8::53");
        var addresses = await DnsUtils.QueryEncryptedDnsAsync("例子.测试", AddressFamily.InterNetworkV6, 3000,
            endpoint, () => new StubDohHandler(query =>
            {
                Assert.IsTrue(DnsWireMessage.TryParseQuestion(query, out var name, out var type, out _));
                Assert.AreEqual("xn--fsqu00a.xn--0zwm56d", name);
                Assert.AreEqual((ushort)28, type);
                query[2] = 0x81;
                query[3] = 0x80;
                query[7] = 1;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([
                        .. query, 0xc0, 12, 0, 28, 0, 1, 0, 0, 0, 60, 0, 16, .. expected.GetAddressBytes()
                    ])
                };
            }));
        CollectionAssert.AreEqual(new[] { expected }, addresses);
    }

    [TestMethod]
    public async Task OutboundUdpFiltersUnrelatedAnswersAndChecksQuestionClass()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        async Task<IPAddress[]> Query(bool invalidClass)
        {
            var lookup = DnsUtils.LookupAllAsync("localhost", AddressFamily.InterNetwork, 2000,
                server.Client.LocalEndPoint!.ToString(), useCache: false, ct: timeout.Token);
            var request = await server.ReceiveAsync(timeout.Token);
            var reply = BuildAliasResponse(request.Buffer);
            if (invalidClass)
            {
                Assert.IsTrue(DnsWireMessage.TryParseQuestion(reply, out _, out _, out var end));
                reply[end - 1] = 3;
            }
            await server.SendAsync(reply, request.RemoteEndPoint, timeout.Token);
            return await lookup;
        }

        CollectionAssert.AreEqual(new[] { IPAddress.Parse("192.0.2.53") }, await Query(false));
        // Invalid answers fall back to the system resolver for localhost.
        CollectionAssert.DoesNotContain(await Query(true), IPAddress.Parse("192.0.2.53"));
    }

    private static TcpListener StartMockUpstream(Socket udp, int[] ports)
    {
        SocketException? lastError = null;
        var protocol = "TCP";
        foreach (var port in ports)
        {
            var tcp = new TcpListener(IPAddress.Loopback, port);
            try
            {
                protocol = "TCP";
                tcp.Start();
                protocol = "UDP";
                udp.Bind(tcp.LocalEndpoint);
                return tcp;
            }
            catch (Exception e)
            {
                tcp.Dispose();
                if (e is not SocketException { SocketErrorCode: SocketError.AccessDenied or SocketError.AddressAlreadyInUse } conflict)
                    throw;
                lastError = conflict;
            }
        }

        throw new InvalidOperationException(
            $"No shared TCP/UDP port after {ports.Length} attempts. Last failure: {protocol} 127.0.0.1:{ports.LastOrDefault()} ({lastError?.NativeErrorCode}).", lastError);
    }

    [TestMethod]
    public void MockUpstreamSkipsOccupiedUdpPorts()
    {
        using var occupied = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var blocked = ((IPEndPoint)occupied.Client.LocalEndPoint!).Port;
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var tcp = StartMockUpstream(udp, [.. Enumerable.Repeat(blocked, 10), .. MockUpstreamPorts()]);
        Assert.AreNotEqual(blocked, ((IPEndPoint)tcp.LocalEndpoint).Port);
        Assert.AreEqual(tcp.LocalEndpoint, udp.LocalEndPoint);
    }

    private static int[] MockUpstreamPorts()
    {
        // TCP port 0 can return consecutive ports inside one UDP exclusion range.
        var ports = Enumerable.Range(49152, 65536 - 49152).ToArray();
        Random.Shared.Shuffle(ports);
        return ports;
    }

    [TestMethod]
    public async Task AioDnsServerRoutesChinaUdpWithTcpFallbackAndOtherDohEndToEnd()
    {
        var tempDir = Directory.CreateTempSubdirectory("netch-aiodns-test-");
        try
        {
            var rulesPath = Path.Combine(tempDir.FullName, "aiodns.conf");
            var logPath = Path.Combine(tempDir.FullName, "AioDNS.log");
            await File.WriteAllTextAsync(rulesPath, "cn-test.example.\n");

            // UDP truncation must fall back to TCP on the same upstream port.
            using var chinaUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            using var chinaTcp = StartMockUpstream(chinaUdp, MockUpstreamPorts());
            var chinaPort = (ushort)((IPEndPoint)chinaTcp.LocalEndpoint).Port;

            using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var udpCalls = 0;
            var tcpFallbackCalls = 0;
            var dohSawZeroTxId = false;

            var chinaUdpTask = Task.Run(async () =>
            {
                var buf = new byte[512];
                var res = await chinaUdp.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), serverCts.Token);
                Interlocked.Increment(ref udpCalls);
                var req = buf.AsSpan(0, res.ReceivedBytes).ToArray();
                var tcResp = BuildSimpleAResponse(req, [11, 22, 33, 44], truncated: true);
                await chinaUdp.SendToAsync(tcResp, SocketFlags.None, res.RemoteEndPoint, serverCts.Token);
            }, serverCts.Token);

            var chinaTcpTask = Task.Run(async () =>
            {
                using var client = await chinaTcp.AcceptTcpClientAsync(serverCts.Token);
                await using var stream = client.GetStream();
                var lenBuf = new byte[2];
                await stream.ReadExactlyAsync(lenBuf, serverCts.Token);
                var len = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
                var req = new byte[len];
                await stream.ReadExactlyAsync(req, serverCts.Token);
                Interlocked.Increment(ref tcpFallbackCalls);
                var fullResp = BuildSimpleAResponse(req, [11, 22, 33, 44], truncated: false);
                var frame = new byte[2 + fullResp.Length];
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), (ushort)fullResp.Length);
                fullResp.CopyTo(frame, 2);
                await stream.WriteAsync(frame, serverCts.Token);
            }, serverCts.Token);

            Assert.IsTrue(DnsEndpoint.TryParse($"udp://127.0.0.1:{chinaPort}", out var chinaEndpoint));
            Assert.IsTrue(DnsEndpoint.TryParse("https://dns.example.org/dns-query", out var otherEndpoint));

            await using var aioDns = new AioDnsServer(new AioDnsOptions
            {
                ListenAddress = IPAddress.Loopback,
                ListenPort = 0,
                RuleFilePath = rulesPath,
                LogFilePath = logPath,
                ChinaEndpoint = chinaEndpoint,
                OtherEndpoint = otherEndpoint,
                DohHandlerFactory = (_, _, _) => new StubDohHandler(wireReq =>
                {
                    dohSawZeroTxId = BinaryPrimitives.ReadUInt16BigEndian(wireReq.AsSpan(0, 2)) == 0;
                    var wireResp = BuildSimpleAResponse(wireReq, [99, 88, 77, 66]);
                    var msg = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(wireResp)
                    };
                    msg.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
                    return msg;
                })
            });

            await aioDns.StartAsync(serverCts.Token);
            Assert.AreNotEqual((ushort)0, aioDns.BoundUdpPort);
            Assert.AreNotEqual((ushort)0, aioDns.BoundTcpPort);

            // 1. China domain over local UDP triggers upstream UDP + TC->TCP fallback.
            using var clientUdp = new UdpClient();
            var cnQuery = BuildDnsQuery(0x2244, "sub.cn-test.example");
            await clientUdp.SendAsync(cnQuery, cnQuery.Length, "127.0.0.1", aioDns.BoundUdpPort);
            var cnRecv = await clientUdp.ReceiveAsync(serverCts.Token);
            Assert.AreEqual(0x2244, BinaryPrimitives.ReadUInt16BigEndian(cnRecv.Buffer.AsSpan(0, 2)));
            Assert.AreEqual(1, DnsWireMessage.ReadAnswerCount(cnRecv.Buffer));
            CollectionAssert.AreEqual(new byte[] { 11, 22, 33, 44 }, cnRecv.Buffer[^4..]);

            // 2. Foreign domain over local UDP routes via DoH with TxID=0 on wire and restores client TxID.
            var intlQuery = BuildDnsQuery(0x5566, "foreign.example.com");
            await clientUdp.SendAsync(intlQuery, intlQuery.Length, "127.0.0.1", aioDns.BoundUdpPort);
            var intlRecv = await clientUdp.ReceiveAsync(serverCts.Token);
            Assert.IsTrue(dohSawZeroTxId);
            Assert.AreEqual(0x5566, BinaryPrimitives.ReadUInt16BigEndian(intlRecv.Buffer.AsSpan(0, 2)));
            CollectionAssert.AreEqual(new byte[] { 99, 88, 77, 66 }, intlRecv.Buffer[^4..]);

            // 3. PTR in-addr.arpa over local TCP listener returns Netch PTR locally.
            using var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, aioDns.BoundTcpPort, serverCts.Token);
            await using (var tcpStream = clientTcp.GetStream())
            {
                var ptrQuery = BuildDnsQuery(0x7788, "1.0.0.127.in-addr.arpa", 12);
                var frame = new byte[2 + ptrQuery.Length];
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), (ushort)ptrQuery.Length);
                ptrQuery.CopyTo(frame, 2);
                await tcpStream.WriteAsync(frame, serverCts.Token);

                var respLenBuf = new byte[2];
                await tcpStream.ReadExactlyAsync(respLenBuf, serverCts.Token);
                var respBuf = new byte[BinaryPrimitives.ReadUInt16BigEndian(respLenBuf)];
                await tcpStream.ReadExactlyAsync(respBuf, serverCts.Token);
                Assert.AreEqual(0x7788, BinaryPrimitives.ReadUInt16BigEndian(respBuf.AsSpan(0, 2)));
                StringAssert.Contains(Encoding.ASCII.GetString(respBuf), "Netch");
            }

            await Task.WhenAll(chinaUdpTask, chinaTcpTask);
            Assert.AreEqual(1, udpCalls);
            Assert.AreEqual(1, tcpFallbackCalls);

            await aioDns.StopAsync();
            Assert.IsTrue(File.Exists(logPath));
            var logText = await File.ReadAllTextAsync(logPath);
            StringAssert.Contains(logText, "ChinaDNS");
            StringAssert.Contains(logText, "OtherDNS");
            Assert.IsFalse(logText.Contains("foreign.example.com", StringComparison.Ordinal));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task ConnectViaSocks5HandlesBracketedIpv6TargetAndProxyAddresses()
    {
        var targetIpv6 = IPAddress.Parse("2606:4700:4700::1111");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        async Task AssertConnectRequestAsync(IPAddress bindAddress, string proxyAddressText)
        {
            using var listener = new TcpListener(bindAddress, 0);
            listener.Start();
            var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

            byte[]? capturedConnect = null;
            var serverTask = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token);
                await using var stream = client.GetStream();

                var greeting = new byte[3];
                await stream.ReadExactlyAsync(greeting, cts.Token);
                CollectionAssert.AreEqual(new byte[] { 0x05, 0x01, 0x00 }, greeting);
                await stream.WriteAsync(new byte[] { 0x05, 0x00 }, cts.Token);

                // VER(1) + CMD(1) + RSV(1) + ATYP(1) + IPv6(16) + PORT(2) = 22 bytes.
                var req = new byte[22];
                await stream.ReadExactlyAsync(req, cts.Token);
                capturedConnect = req;

                await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0 }, cts.Token);
            }, cts.Token);

            var proxy = new SocksServer(proxyAddressText, port);
            await using var tunnel = await AioDnsServer.ConnectViaSocks5Async(proxy, "[2606:4700:4700::1111]", 443, cts.Token);
            await serverTask;

            Assert.IsNotNull(capturedConnect);
            Assert.AreEqual((byte)0x05, capturedConnect[0]);
            Assert.AreEqual((byte)0x01, capturedConnect[1]);
            Assert.AreEqual((byte)0x04, capturedConnect[3]);
            CollectionAssert.AreEqual(targetIpv6.GetAddressBytes(), capturedConnect[4..20]);
            Assert.AreEqual((ushort)443, BinaryPrimitives.ReadUInt16BigEndian(capturedConnect.AsSpan(20, 2)));
        }

        await AssertConnectRequestAsync(IPAddress.Loopback, "[127.0.0.1]");
        await AssertConnectRequestAsync(IPAddress.IPv6Loopback, "[::1]");
    }
}
