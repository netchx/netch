using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Enums;
using Netch.Models;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;
using CoreKind = Netch.Servers.CoreSelector.CoreKind;

namespace Tests;

[TestClass]
public class CoreConfigAndValidation
{
    private const string Uuid = "ac7f559b-d6d0-4bdc-96b1-5e0bd260779f";
    private static readonly string WgKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(n => (byte)n).ToArray());
    private static readonly string Ss16Key = Convert.ToBase64String(Enumerable.Range(1, 16).Select(n => (byte)n).ToArray());
    internal static readonly Lazy<string> SelfSignedPem = new(CreateSelfSignedPem);
    private const string HysteriaEchConfig = "AEb+DQBCAAAgACDx3R7VP5d0J00cXwTYvfqib4/8L4BcZB47kS54vtTmZwAMAAEAAQABAAIAAQADAAtleGFtcGxlLmNvbQAA";

    private Setting _savedSettings;

    [TestInitialize]
    public void ResetSettings()
    {
        _savedSettings = Netch.Global.Settings;
        Netch.Global.Settings = new Setting();
    }

    [TestCleanup]
    public void RestoreSettings()
    {
        Netch.Global.Settings = _savedSettings;
    }

    [TestMethod]
    [DataRow("192.0.2.10")]
    [DataRow("2001:db8::10")]
    public void ClientConfigsDialResolvedIpAndPreserveTlsAndTransportHost(string dialAddress)
    {
        const string domain = "proxy.example";
        var node = new VLESSServer
        {
            Address = domain, Port = 443, Password = Uuid, Network = "ws", StreamSecurity = "tls", MuxEnabled = false
        };
        using var config = BuildSingboxJson(node, dialAddress);
        var proxy = config.RootElement.GetProperty("outbounds")[0];
        Assert.AreEqual(dialAddress, proxy.GetProperty("server").GetString());
        Assert.AreEqual(domain, proxy.GetProperty("tls").GetProperty("server_name").GetString());
        Assert.AreEqual(domain, proxy.GetProperty("transport").GetProperty("headers").GetProperty("Host").GetString());
        Assert.AreEqual(domain, node.Address);

        node.Network = "xhttp";
        var xray = V2rayConfigUtils.GenerateClientConfig(node, "127.0.0.1", 19081, dialAddress).outbounds[0];
        Assert.AreEqual(dialAddress, xray.settings.address);
        Assert.AreEqual(domain, xray.streamSettings.tlsSettings.serverName);
        Assert.AreEqual(domain, xray.streamSettings.xhttpSettings.host);
        Assert.AreEqual(domain, node.Address);
    }

    [TestMethod]
    [DataRow("xhttp", "tls", "edge.example", "", null)]
    [DataRow("xhttp", "reality", "edge.example", "", null)]
    [DataRow("xhttp", "tls", "edge.example", "override.example", "override.example")]
    [DataRow("xhttp", "reality", "edge.example", "override.example", "override.example")]
    [DataRow("xhttp", "none", "", "", "node.example")]
    [DataRow("ws", "tls", "edge.example", "", null)]
    [DataRow("httpupgrade", "tls", "edge.example", "", null)]
    public void XrayKeepsTransportHostPrecedenceWhenDialingByIp(
        string network, string security, string sni, string host, string expectedHost)
    {
        var node = new VLESSServer
        {
            Address = "node.example", Port = 443, Password = Uuid, Network = network,
            StreamSecurity = security, Sni = sni, RequestHost = host, MuxEnabled = false
        };
        var dialAddress = security == "none" ? "fd00::1" : "2001:db8::1";
        var outbound = V2rayConfigUtils.GenerateClientConfig(node, "127.0.0.1", 19081, dialAddress).outbounds[0];
        Assert.AreEqual(dialAddress, outbound.settings.address);
        var stream = outbound.streamSettings;
        if (security != "none")
            Assert.AreEqual(sni, (stream.tlsSettings ?? stream.realitySettings).serverName);
        // Omission lets Xray fall back to SNI. An explicit Host takes precedence.
        Assert.AreEqual(expectedHost, network switch
        {
            "ws" => stream.wsSettings.host,
            "httpupgrade" => stream.httpupgradeSettings.host,
            _ => stream.xhttpSettings.host
        });
    }

    [TestMethod]
    public void ServerValidatorAcceptsValidNodesForAllThirteenProtocols()
    {
        var pem = SelfSignedPem.Value;
        Assert.IsTrue(ServerValidator.IsValidPemChain(pem));

        var validNodes = new Server[]
        {
            new VLESSServer
            {
                Address = "vless.example", Port = 443, Password = Uuid,
                Network = "xhttp", HeaderType = "packet-up", StreamSecurity = "reality",
                PublicKey = "6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", ShortId = "0123abcd", Extra = """{"xPaddingBytes":"100"}""",
                ProtoExtra = { VlessEncryption = "mlkem768x25519plus.native.0rtt.6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" }
            },
            new VMessServer
            {
                Address = "vmess.example", Port = 443, Password = Uuid,
                Network = "ws", StreamSecurity = "tls", Cert = pem,
                ProtoExtra = { AlterId = 0, VmessSecurity = "auto" }
            },
            new TrojanServer
            {
                Address = "trojan.example", Port = 443, Password = "pw",
                Network = "grpc", StreamSecurity = "reality", PublicKey = "6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
            },
            new ShadowsocksServer
            {
                Address = "ss.example", Port = 443, Password = $"{Ss16Key}:{Ss16Key}",
                ProtoExtra = { SsMethod = "2022-blake3-aes-128-gcm" }
            },
            new ShadowsocksServer
            {
                Address = "ss-plain.example", Port = 443, Password = "",
                ProtoExtra = { SsMethod = "none" }
            },
            new ShadowsocksRServer
            {
                Address = "ssr.example", Port = 443, Password = "pw",
                EncryptMethod = "aes-256-cfb", Protocol = "origin", OBFS = "plain"
            },
            new SocksServer("socks.example", 1080),
            new SocksServer("socks-auth.example", 1080, "user", "pass"),
            new HttpServer("http.example", 443, "user", "pass")
            {
                StreamSecurity = "tls", Cert = pem,
                ProtoExtra = { HttpHeaders = "Cookie: a=1\nX-Test: val" }
            },
            new Hysteria2Server
            {
                Address = "hy2.example", Port = 443, Password = "pw",
                StreamSecurity = "tls", Cert = pem,
                ProtoExtra =
                {
                    Obfs = "gecko", SalamanderPass = "obfs-pw",
                    GeckoMinPacketSize = "128", GeckoMaxPacketSize = "512",
                    Ports = "443,5000-6000", HopInterval = "10", UpMbps = 50, DownMbps = 100
                }
            },
            new TUICServer
            {
                Address = "tuic.example", Port = 443, Username = Uuid, Password = "pw",
                Cert = pem, ProtoExtra = { CongestionControl = "bbr", TuicUdpRelayMode = "quic" }
            },
            new AnyTLSServer
            {
                Address = "anytls.example", Port = 443, Password = "pw",
                Cert = pem, ProtoExtra =
                {
                    AnyTlsIdleSessionCheckIntervalSeconds = 0,
                    AnyTlsIdleSessionTimeoutSeconds = 30,
                    AnyTlsMinIdleSession = 1
                }
            },
            new WireGuardServer
            {
                Address = "wg.example", Port = 51820, Password = WgKey,
                ProtoExtra =
                {
                    WgPublicKey = WgKey, WgPresharedKey = WgKey,
                    WgInterfaceAddress = "10.0.0.2/32,fd00::2/128",
                    WgReserved = "1,2,3", WgMtu = 1408
                }
            },
            new NaiveServer
            {
                Address = "naive.example", Port = 443, Username = "u", Password = "p",
                ProtoExtra = { InsecureConcurrency = 2, NaiveQuic = true, CongestionControl = "bbr2" }
            },
            new MASQUEServer
            {
                Address = "masque.example", Port = 443,
                Cert = pem, ProtoExtra =
                {
                    MasquePath = "/.well-known/masque/ip/{target}/{ipproto}/",
                    MasqueHeaders = "X-Test: 1"
                }
            },
            new TrustTunnelServer
            {
                Address = "tt.example", Port = 443, Username = "u", Password = "p",
                Cert = pem, EchConfigList = "AQIDBA==",
                ProtoExtra = { TrustTunnelQuic = true, CongestionControl = "bbr", BbrProfile = "standard", TrustTunnelHealthCheck = true, TrustTunnelMaxConnections = 4 }
            },
            new MieruServer
            {
                Address = "mieru.example", Port = 2010, Username = "u", Password = "p",
                ProtoExtra = { MieruTransport = "UDP", MieruPortRange = "2010-2020", MieruMultiplexing = "MULTIPLEXING_LOW", MieruHandshakeMode = "HANDSHAKE_NO_WAIT", MieruTrafficPattern = "CAE=" }
            },
            new ShadowQUICServer
            {
                Address = "sq.example", Port = 443, Username = "u", Password = "p",
                Sni = "sq.example", Alpn = "h3",
                ProtoExtra = { ShadowQuicVersions = "v1,v2", CongestionControl = "bbr", BbrProfile = "aggressive", UpMbps = 50, DownMbps = 100 }
            },
            new AmneziaWGServer
            {
                Address = "awg.example", Port = 51820, Password = WgKey,
                ProtoExtra =
                {
                    WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32,fd00::2/128",
                    AwgVersion = 3, AwgJc = 4, AwgJmin = 40, AwgJmax = 70,
                    AwgS1 = 15, AwgS2 = 20, AwgS3 = 18, AwgS4 = 12,
                    AwgH1 = "100-200", AwgH2 = "2", AwgH3 = "3", AwgH4 = "4",
                    AwgHeaderProtectionKey = WgKey, AwgContentPaddingAddition = "10-50"
                }
            }
        };

        foreach (var node in validNodes)
            Assert.IsNull(ServerValidator.Validate(node), $"Expected valid {node.ConfigType} ({node.Address})");
    }

    [TestMethod]
    public void ServerValidatorRejectsInvalidFieldsAcrossProtocolsAndTls()
    {
        static void AssertInvalid(Server server, string expectedFragment = "")
        {
            var error = ServerValidator.Validate(server);
            Assert.IsNotNull(error, $"Expected validation failure for {server.ConfigType}");
            if (expectedFragment.Length > 0)
                StringAssert.Contains(error, expectedFragment);
        }

        AssertInvalid(new SocksServer("", 1080), "address");
        AssertInvalid(new SocksServer("127.0.0.1", 0), "port");
        AssertInvalid(new SocksServer { Address = "127.0.0.1", Port = 65536 }, "port");

        AssertInvalid(new SocksServer("127.0.0.1", 1080) { Username = "only-user" }, "SOCKS");
        AssertInvalid(new SocksServer("127.0.0.1", 1080) { Password = "only-pass" }, "SOCKS");
        AssertInvalid(new HttpServer("127.0.0.1", 8080) { ProtoExtra = { HttpHeaders = "NoColon" } }, "headers");
        AssertInvalid(new HttpServer("127.0.0.1", 8080) { ProtoExtra = { HttpHeaders = "Bad Header: 1" } }, "headers");

        AssertInvalid(new VLESSServer { Address = "127.0.0.1", Port = 443 });
        AssertInvalid(new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, ProtoExtra = { VlessEncryption = "broken" } }, "VLESS encryption");
        AssertInvalid(new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, StreamSecurity = "reality" }, "Reality public key");
        AssertInvalid(new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, StreamSecurity = "reality", PublicKey = "pub", ShortId = "abc" }, "Short ID");
        AssertInvalid(new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, StreamSecurity = "reality", PublicKey = "pub", ShortId = "0123456789abcdef00" }, "Short ID");
        AssertInvalid(new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, StreamSecurity = "reality", PublicKey = "pub", ShortId = "zzzz" }, "Short ID");
        AssertInvalid(new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "ws", StreamSecurity = "reality", PublicKey = "pub" }, "REALITY");
        AssertInvalid(new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "xhttp", Extra = "[1,2]" }, "XHTTP extra");
        AssertInvalid(new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "xhttp", Extra = "{bad" }, "XHTTP extra");
        Assert.IsNull(ServerValidator.Validate(new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "h2", StreamSecurity = "reality", PublicKey = "6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" }));

        AssertInvalid(new VMessServer { Address = "127.0.0.1", Port = 443 });
        AssertInvalid(new VMessServer { Address = "127.0.0.1", Port = 443, Password = Uuid, ProtoExtra = { AlterId = -1 } });

        AssertInvalid(new TrojanServer { Address = "127.0.0.1", Port = 443 });
        AssertInvalid(new TrojanServer { Address = "127.0.0.1", Port = 443, Password = "pw", Network = "h2", StreamSecurity = "reality", PublicKey = "pub" }, "REALITY");

        AssertInvalid(new ShadowsocksServer { Address = "127.0.0.1", Port = 443, Password = "pw", ProtoExtra = { SsMethod = "unknown-cipher" } }, "Shadowsocks");
        AssertInvalid(new ShadowsocksServer { Address = "127.0.0.1", Port = 443, Password = "", ProtoExtra = { SsMethod = "aes-128-gcm" } }, "Shadowsocks");
        AssertInvalid(new ShadowsocksServer { Address = "127.0.0.1", Port = 443, Password = WgKey, ProtoExtra = { SsMethod = "2022-blake3-aes-128-gcm" } }, "Shadowsocks");

        AssertInvalid(new ShadowsocksRServer { Address = "127.0.0.1", Port = 443, Password = "" });
        AssertInvalid(new ShadowsocksRServer { Address = "127.0.0.1", Port = 443, Password = "pw", EncryptMethod = "" });

        AssertInvalid(new WireGuardServer { Address = "127.0.0.1", Port = 51820, Password = "bad", ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32" } }, "keys");
        AssertInvalid(new WireGuardServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = "bad", WgInterfaceAddress = "10.0.0.2/32" } }, "keys");
        AssertInvalid(new WireGuardServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, PublicKey = WgKey, ProtoExtra = { WgPresharedKey = "bad", WgInterfaceAddress = "10.0.0.2/32" } }, "keys");
        AssertInvalid(new WireGuardServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, PublicKey = WgKey, ProtoExtra = { WgInterfaceAddress = "not-an-ip" } }, "interface address");
        AssertInvalid(new WireGuardServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, PublicKey = WgKey, ProtoExtra = { WgInterfaceAddress = "10.0.0.2/32", WgReserved = "1,2" } }, "reserved");
        AssertInvalid(new WireGuardServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, PublicKey = WgKey, ProtoExtra = { WgInterfaceAddress = "10.0.0.2/32", WgMtu = 0 } });
        Assert.IsNull(ServerValidator.Validate(new WireGuardServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, PublicKey = WgKey, ProtoExtra = { WgInterfaceAddress = "10.0.0.2/32" } }));

        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { Obfs = "salamander" } }, "obfuscation");
        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { Obfs = "gecko" } }, "obfuscation");
        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { Obfs = "gecko", SalamanderPass = "pw", GeckoMinPacketSize = "0" } }, "Gecko");
        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { Obfs = "gecko", SalamanderPass = "pw", GeckoMinPacketSize = "500", GeckoMaxPacketSize = "100" } }, "exceed");
        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { Ports = "500-400" } }, "Port hopping");
        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { Ports = "443,5000-6000", HopInterval = "4" } }, "Hop interval");
        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { DownMbps = -1 } });

        AssertInvalid(new TUICServer { Address = "127.0.0.1", Port = 443, Username = Guid.Empty.ToString(), Password = "pw" }, "TUIC");
        AssertInvalid(new TUICServer { Address = "127.0.0.1", Port = 443, Username = Uuid, Password = "" }, "TUIC");

        AssertInvalid(new AnyTLSServer { Address = "127.0.0.1", Port = 443, Password = "" });
        AssertInvalid(new AnyTLSServer { Address = "127.0.0.1", Port = 443, Password = "pw", ProtoExtra = { AnyTlsMinIdleSession = -1 } });
        AssertInvalid(new AnyTLSServer { Address = "127.0.0.1", Port = 443, Password = "pw", ProtoExtra = { AnyTlsIdleSessionTimeoutSeconds = -1 } });

        AssertInvalid(new NaiveServer { Address = "127.0.0.1", Port = 443, Password = "" });
        AssertInvalid(new NaiveServer { Address = "127.0.0.1", Port = 443, Password = "pw", ProtoExtra = { InsecureConcurrency = -1 } });

        AssertInvalid(new MASQUEServer { Address = "127.0.0.1", Port = 443, ProtoExtra = { MasquePath = "no-leading-slash" } }, "URI template");
        AssertInvalid(new MASQUEServer { Address = "127.0.0.1", Port = 443, ProtoExtra = { MasqueHeaders = "Invalid" } }, "headers");

        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { HopIntervalMax = "30" } }, "port hopping");
        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { Ports = "443,5000-6000", HopInterval = "30", HopIntervalMax = "15" } }, "smaller");
        AssertInvalid(new Hysteria2Server { Address = "127.0.0.1", Port = 443, ProtoExtra = { BbrProfile = "unknown" } }, "BBR profile");

        AssertInvalid(new ShadowTLSServer { Address = "127.0.0.1", Port = 443, Password = "pw", ProtoExtra = { SsMethod = "aes-128-gcm", ShadowTlsVersion = 3, ShadowTlsPassword = "" } });
        AssertInvalid(new ShadowTLSServer { Address = "127.0.0.1", Port = 443, Password = "pw", StreamSecurity = "reality", ProtoExtra = { SsMethod = "aes-128-gcm", ShadowTlsVersion = 3, ShadowTlsPassword = "hpw" } }, "REALITY");
        Assert.IsNull(ServerValidator.Validate(new ShadowTLSServer { Address = "127.0.0.1", Port = 443, Password = "pw", ProtoExtra = { SsMethod = "aes-128-gcm", ShadowTlsVersion = 1 } }));

        AssertInvalid(new SSHServer { Address = "127.0.0.1", Port = 22, Username = "", Password = "pw" }, "SSH");
        AssertInvalid(new SSHServer { Address = "127.0.0.1", Port = 22, Username = "root", Password = "" }, "SSH");
        AssertInvalid(new SSHServer { Address = "127.0.0.1", Port = 22, Username = "root", ProtoExtra = { SshPrivateKey = "/root/.ssh/id_rsa" } }, "inline PEM");
        Assert.IsNull(ServerValidator.Validate(new SSHServer { Address = "127.0.0.1", Port = 22, Username = "root", Password = "pw" }));

        AssertInvalid(new TrojanServer
        {
            Address = "127.0.0.1", Port = 443, Password = "pw", StreamSecurity = "tls",
            Cert = "-----BEGIN CERTIFICATE-----\nnot-base64\n-----END CERTIFICATE-----"
        }, "PEM certificate");

        Assert.IsTrue(ServerValidator.TryNormalizeWireGuardReserved(" 1 , 2 , 3 ", out var csvReserved));
        Assert.AreEqual("1,2,3", csvReserved);
        Assert.IsTrue(ServerValidator.TryNormalizeWireGuardReserved(Convert.ToBase64String(new byte[] { 10, 20, 30 }), out var b64Reserved));
        Assert.AreEqual("10,20,30", b64Reserved);
        Assert.IsTrue(ServerValidator.TryNormalizeWireGuardReserved("", out var emptyReserved));
        Assert.AreEqual("", emptyReserved);
        Assert.IsFalse(ServerValidator.TryNormalizeWireGuardReserved("1,2,256", out _));
        Assert.IsFalse(ServerValidator.TryNormalizeWireGuardReserved(Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }), out _));

        // TrustTunnel validation
        AssertInvalid(new TrustTunnelServer { Address = "127.0.0.1", Port = 443, StreamSecurity = "reality" }, "REALITY");
        AssertInvalid(new TrustTunnelServer { Address = "127.0.0.1", Port = 443, StreamSecurity = "xtls" });
        AssertInvalid(new TrustTunnelServer { Address = "127.0.0.1", Port = 443, EchForceQuery = "full" }, "custom ECH configuration");
        AssertInvalid(new TrustTunnelServer { Address = "127.0.0.1", Port = 443, ProtoExtra = { TrustTunnelMaxConnections = 8, TrustTunnelMaxStreams = 16 } }, "cannot both be set");
        AssertInvalid(new TrustTunnelServer { Address = "127.0.0.1", Port = 443, EchConfigList = "bad!!!" }, "Base64");

        // Mieru validation
        AssertInvalid(new MieruServer { Address = "127.0.0.1", Port = 2012, Username = "", Password = "p", ProtoExtra = { MieruTransport = "TCP" } });
        AssertInvalid(new MieruServer { Address = "127.0.0.1", Port = 2012, Username = "u", Password = "p", ProtoExtra = { MieruTransport = "QUIC" } }, "TCP or UDP");
        AssertInvalid(new MieruServer { Address = "127.0.0.1", Port = 2010, Username = "u", Password = "p", ProtoExtra = { MieruTransport = "UDP", MieruPortRange = "2010-2020,2030-2040" } }, "single start-end");
        AssertInvalid(new MieruServer { Address = "127.0.0.1", Port = 0, Username = "u", Password = "p", ProtoExtra = { MieruTransport = "UDP", MieruPortRange = "2010-2020,3000-4000" } }, "single start-end");
        AssertInvalid(new MieruServer { Address = "127.0.0.1", Port = 2012, Username = "u", Password = "p", ProtoExtra = { MieruTransport = "TCP", MieruTrafficPattern = "not-b64!!!" } }, "Base64");

        // ShadowQUIC validation
        AssertInvalid(new ShadowQUICServer { Address = "127.0.0.1", Port = 443, Username = "u", Password = "" });
        AssertInvalid(new ShadowQUICServer { Address = "127.0.0.1", Port = 443, Username = "u", Password = "p", ProtoExtra = { ShadowQuicVersions = "v3" } }, "v1 or v2");
        AssertInvalid(new ShadowQUICServer { Address = "127.0.0.1", Port = 443, Username = "u", Password = "p", ProtoExtra = { CongestionControl = "unknown" } });

        // AmneziaWG validation
        AssertInvalid(new AmneziaWGServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32,10.0.0.3/32" } }, "at most one IPv4");
        AssertInvalid(new AmneziaWGServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32", AwgJmin = 100, AwgJmax = 50 } }, "Jmin cannot exceed Jmax");
        AssertInvalid(new AmneziaWGServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32", AwgH1 = "200-100" } }, "H1-H4");
        AssertInvalid(new AmneziaWGServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32", AwgHeaderProtectionKey = "bad-key" } }, "WireGuard keys");
        AssertInvalid(new AmneziaWGServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32", AwgContentPaddingAddition = "50-10" } }, "content padding");
    }

    [TestMethod]
    public void CoreSelectorRoutesEveryProtocolAndCapabilityToExpectedCore()
    {
        var pem = SelfSignedPem.Value;

        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new VMessServer { Address = "h", Port = 443, Password = Uuid }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new TrojanServer { Address = "h", Port = 443, Password = "p", StreamSecurity = "tls" }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new ShadowsocksServer { Address = "h", Port = 443, Password = "p", ProtoExtra = { SsMethod = "aes-128-gcm" } }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new ShadowsocksRServer { Address = "h", Port = 443, Password = "p" }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new SocksServer("h", 1080)));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new HttpServer("h", 8080)));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new Hysteria2Server { Address = "h", Port = 443, Password = "p", ProtoExtra = { Ports = "443,5000-6000", HopInterval = "10" } }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new TUICServer { Address = "h", Port = 443, Username = Uuid, Password = "p" }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new AnyTLSServer { Address = "h", Port = 443, Password = "p" }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new WireGuardServer { Address = "h", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32,fd00::2/128" } }));

        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new VLESSServer
        {
            Address = "h", Port = 443, Password = Uuid, Network = "xhttp", HeaderType = "packet-up",
            StreamSecurity = "tls", Alpn = "h2,http/1.1", Extra = "{}"
        }));

        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", Extra = """{"xPaddingBytes":"100"}""" }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "reality", PublicKey = "pub" }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", EchConfigList = "ech" }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", EchForceQuery = "full" }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", Cert = pem }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", CertSha = "deadbeef" }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", ProtoExtra = { Flow = "xtls-rprx-vision" } }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", ProtoExtra = { VlessEncryption = "mlkem768x25519plus.native.0rtt.s" } }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", Alpn = "h3" }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", MuxEnabled = true }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new VMessServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp" }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new TrojanServer { Address = "h", Port = 443, Password = "p", Network = "xhttp", StreamSecurity = "tls" }));
        Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(new ShadowsocksServer { Address = "h", Port = 443, Password = "p", Network = "xhttp" }));

        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new NaiveServer { Address = "h", Port = 443, Username = "u", Password = "p" }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new MASQUEServer { Address = "h", Port = 443 }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new VLESSServer { Address = "h", Port = 443, Password = Uuid, StreamSecurity = "tls", Cert = pem }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new SocksServer("h", 1080) { ProtoExtra = { Uot = true } }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new VMessServer { Address = "h", Port = 443, Password = Uuid, Network = "quic" }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new TrojanServer { Address = "h", Port = 443, Password = "p", Network = "h2", StreamSecurity = "tls" }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new TrojanServer { Address = "h", Port = 443, Password = "p", StreamSecurity = "none" }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new VMessServer { Address = "h", Port = 443, Password = Uuid, Network = "h2", StreamSecurity = "none" }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new HttpServer("h", 443) { StreamSecurity = "tls", ProtoExtra = { HttpHeaders = "Cookie: a=1\nCookie: b=2" } }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new HttpServer("h", 443) { StreamSecurity = "tls", Alpn = "h2" }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new HttpServer("h", 443) { StreamSecurity = "tls", Fingerprint = "chrome" }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new Hysteria2Server { Address = "h", Port = 443, Password = "p", ProtoExtra = { Ports = "443,5000-6000", HopInterval = "3s" } }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new Hysteria2Server { Address = "h", Port = 443, Password = "p", ProtoExtra = { Ports = "443,5000-6000", HopIntervalMax = "30" } }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new Hysteria2Server { Address = "h", Port = 443, Password = "p", ProtoExtra = { BbrProfile = "aggressive" } }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new ShadowTLSServer { Address = "h", Port = 443, Password = "p", ProtoExtra = { ShadowTlsVersion = 3, ShadowTlsPassword = "hpw" } }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new ShadowTLSServer { Address = "h", Port = 443, Password = "p", ProtoExtra = { ShadowTlsVersion = 1 } }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new ShadowTLSServer { Address = "h", Port = 443, Password = "p", Cert = pem, ProtoExtra = { ShadowTlsVersion = 3, ShadowTlsPassword = "hpw" } }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new SSHServer { Address = "h", Port = 22, Username = "root", Password = "p" }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new SSHServer { Address = "h", Port = 22, Username = "root", Password = "p", ProtoExtra = { SshClientVersion = "SSH-2.0-OpenSSH_9.6" } }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new WireGuardServer { Address = "h", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32,10.0.0.3/32" } }));
        Assert.AreEqual(CoreKind.Singbox, CoreSelector.SelectCore(new ShadowsocksServer { Address = "h", Port = 443, Password = "p", ProtoExtra = { SsPlugin = "v2ray-plugin", SsPluginOptions = "mode=quic" } }));

        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new TrustTunnelServer { Address = "h", Port = 443, Cert = pem }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new MieruServer { Address = "h", Port = 2012, Username = "u", Password = "p", ProtoExtra = { MieruTransport = "UDP" } }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new ShadowQUICServer { Address = "h", Port = 443, Username = "u", Password = "p" }));
        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(new AmneziaWGServer { Address = "h", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32" } }));

        Assert.IsTrue(new TrustTunnelServer { Address = "h", Port = 443 }.SupportsTcpPreScreen());
        Assert.IsFalse(new TrustTunnelServer { Address = "h", Port = 443, ProtoExtra = { TrustTunnelQuic = true } }.SupportsTcpPreScreen());
        Assert.IsTrue(new MieruServer { Address = "h", Port = 2012, ProtoExtra = { MieruTransport = "TCP" } }.SupportsTcpPreScreen());
        Assert.IsFalse(new MieruServer { Address = "h", Port = 2012, ProtoExtra = { MieruTransport = "UDP" } }.SupportsTcpPreScreen());
        Assert.IsFalse(new ShadowQUICServer { Address = "h", Port = 443 }.SupportsTcpPreScreen());
        Assert.IsFalse(new AmneziaWGServer { Address = "h", Port = 51820 }.SupportsTcpPreScreen());

        var tunMode = new Netch.Models.Modes.TunMode.TunMode();
        Netch.Controllers.MainController.EnsureUdpCompatibility(new TrustTunnelServer { Address = "h", Port = 443 }, tunMode);
        Netch.Controllers.MainController.EnsureUdpCompatibility(new MieruServer { Address = "h", Port = 2012 }, tunMode);
        Netch.Controllers.MainController.EnsureUdpCompatibility(new ShadowQUICServer { Address = "h", Port = 443 }, tunMode);
        Netch.Controllers.MainController.EnsureUdpCompatibility(new AmneziaWGServer { Address = "h", Port = 51820 }, tunMode);
    }

    [TestMethod]
    public void MihomoSingboxAndXrayConfigBuildersEmitProtocolParameters()
    {
        var pem = SelfSignedPem.Value;

        var mihomoWsNode = new VLESSServer
        {
            Address = "ws.example", Port = 443, Password = Uuid,
            Network = "ws", RequestHost = "cdn.example", Path = "/ws?ed=2048",
            StreamSecurity = "reality", PublicKey = "pub", ShortId = "ab", MuxEnabled = false
        };
        var mihomoWs = BuildMihomoJson(mihomoWsNode);
        var wsOpts = mihomoWs.RootElement.GetProperty("proxies")[0];
        Assert.AreEqual("firefox", wsOpts.GetProperty("client-fingerprint").GetString());
        Netch.Global.Settings.V2RayConfig.CoreBasicItem.DefFingerprint = "";
        Assert.AreEqual("chrome", BuildMihomoJson(mihomoWsNode).RootElement.GetProperty("proxies")[0].GetProperty("client-fingerprint").GetString());
        Assert.AreEqual("/ws", wsOpts.GetProperty("ws-opts").GetProperty("path").GetString());
        Assert.AreEqual(2048, wsOpts.GetProperty("ws-opts").GetProperty("max-early-data").GetInt32());
        Assert.AreEqual("Sec-WebSocket-Protocol", wsOpts.GetProperty("ws-opts").GetProperty("early-data-header-name").GetString());

        var mihomoUpgrade = BuildMihomoJson(new VMessServer
        {
            Address = "up.example", Port = 443, Password = Uuid,
            Network = "httpupgrade", StreamSecurity = "tls", Sni = "sni.example", MuxEnabled = false
        });
        var upProxy = mihomoUpgrade.RootElement.GetProperty("proxies")[0];
        Assert.IsTrue(upProxy.GetProperty("ws-opts").GetProperty("v2ray-http-upgrade").GetBoolean());
        Assert.AreEqual("sni.example", upProxy.GetProperty("ws-opts").GetProperty("headers").GetProperty("Host").GetString());

        var mihomoSs = BuildMihomoJson(new ShadowsocksServer
        {
            Address = "ss.example", Port = 443, Password = "pw",
            StreamSecurity = "tls", AllowInsecure = true,
            ProtoExtra = { SsMethod = "chacha20-poly1305", Uot = true, SsPlugin = "v2ray-plugin", SsPluginOptions = "mode=websocket;mux=1;tls" }
        });
        var ssProxy = mihomoSs.RootElement.GetProperty("proxies")[0];
        Assert.AreEqual("chacha20-ietf-poly1305", ssProxy.GetProperty("cipher").GetString());
        Assert.IsTrue(ssProxy.GetProperty("udp-over-tcp").GetBoolean());
        Assert.AreEqual(2, ssProxy.GetProperty("udp-over-tcp-version").GetInt32());
        Assert.IsTrue(ssProxy.GetProperty("plugin-opts").GetProperty("skip-cert-verify").GetBoolean());
        Assert.IsTrue(ssProxy.GetProperty("plugin-opts").GetProperty("mux").GetBoolean());

        Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(new TrojanServer { Address = "h", Port = 443, Password = "p", StreamSecurity = "tls", CertSha = "abc" }));
        Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(new VLESSServer { Address = "h", Port = 443, Password = Uuid, StreamSecurity = "tls", EchConfigList = "ech", MuxEnabled = false }));
        Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(new TrojanServer { Address = "h", Port = 443, Password = "p", StreamSecurity = "tls", ProtoExtra = { Flow = "xtls-rprx-vision" } }));
        Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(new VMessServer { Address = "h", Port = 443, Password = Uuid, MuxEnabled = true }));

        static JsonElement FirstMihomoProxy(Server server) =>
            BuildMihomoJson(server).RootElement.EnumerateObject().First(p => p.Name.Equals("proxies", StringComparison.OrdinalIgnoreCase)).Value[0];

        var ttBlankCert = FirstMihomoProxy(new TrustTunnelServer { Address = "h", Port = 443, Cert = "   ", CertSha = "   ", Sni = "   ", Fingerprint = "   ", EchForceQuery = "NONE", ProtoExtra = { CongestionControl = "   ", BbrProfile = "   ", TrustTunnelNameCertVerify = "   " } });
        Assert.IsNull(ServerValidator.Validate(new TrustTunnelServer { Address = "h", Port = 443, Cert = "   ", CertSha = "   ", Sni = "   ", Fingerprint = "   ", EchForceQuery = "NONE" }));
        Assert.AreEqual("h", ttBlankCert.GetProperty("sni").GetString());
        Assert.IsFalse(ttBlankCert.TryGetProperty("client-fingerprint", out _));
        Assert.IsFalse(ttBlankCert.TryGetProperty("certificate", out _));
        Assert.IsFalse(ttBlankCert.TryGetProperty("name-cert-verify", out _));
        Assert.IsFalse(ttBlankCert.TryGetProperty("congestion-controller", out _));
        Assert.IsFalse(ttBlankCert.TryGetProperty("bbr-profile", out _));

        var ttBlankEch = new TrustTunnelServer { Address = "h", Port = 443, EchForceQuery = "   ", Fingerprint = "NONE" };
        Assert.IsNull(ServerValidator.Validate(ttBlankEch));
        Assert.IsFalse(FirstMihomoProxy(ttBlankEch).TryGetProperty("client-fingerprint", out _));

        var mieruUdpTrim = new MieruServer { Address = "h", Port = 2012, Username = "u", Password = "p", ProtoExtra = { MieruTransport = " UDP ", MieruPortRange = "   ", MieruMultiplexing = "   ", MieruHandshakeMode = "   ", MieruTrafficPattern = "   " } };
        Assert.IsFalse(mieruUdpTrim.SupportsTcpPreScreen());
        var mieruProxy = FirstMihomoProxy(mieruUdpTrim);
        Assert.AreEqual(2012, mieruProxy.GetProperty("port").GetInt32());
        Assert.IsFalse(mieruProxy.TryGetProperty("port-range", out _));
        Assert.IsFalse(mieruProxy.TryGetProperty("multiplexing", out _));
        Assert.IsFalse(mieruProxy.TryGetProperty("handshake-mode", out _));
        Assert.IsFalse(mieruProxy.TryGetProperty("traffic-pattern", out _));

        var sqBlank = FirstMihomoProxy(new ShadowQUICServer { Address = "h", Port = 443, Username = "u", Password = "p", Sni = "   ", ProtoExtra = { CongestionControl = "   ", BbrProfile = "   " } });
        Assert.IsFalse(sqBlank.TryGetProperty("sni", out _));
        Assert.IsFalse(sqBlank.TryGetProperty("congestion-controller", out _));
        Assert.IsFalse(sqBlank.TryGetProperty("bbr-profile", out _));

        var awgOnlyWhitespace = FirstMihomoProxy(new AmneziaWGServer { Address = "h", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32", AwgH1 = "   ", AwgRekeyAfterTime = "   " } });
        Assert.IsFalse(awgOnlyWhitespace.TryGetProperty("amnezia-wg-option", out _));

        var awgBlank = FirstMihomoProxy(new AmneziaWGServer { Address = "h", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32", AwgJc = 4, AwgH1 = "   ", AwgRekeyAfterTime = "   " } })
            .GetProperty("amnezia-wg-option");
        Assert.AreEqual(4, awgBlank.GetProperty("jc").GetInt32());
        Assert.IsFalse(awgBlank.TryGetProperty("h1", out _));
        Assert.IsFalse(awgBlank.TryGetProperty("rekey-after-time", out _));

        var singAnyTls = BuildSingboxJson(new AnyTLSServer
        {
            Address = "any.example", Port = 443, Password = "pw", Fingerprint = "firefox",
            ProtoExtra = { AnyTlsIdleSessionCheckIntervalSeconds = 20, AnyTlsIdleSessionTimeoutSeconds = 45, AnyTlsMinIdleSession = 2 }
        });
        var anyOut = singAnyTls.RootElement.GetProperty("outbounds")[0];
        Assert.AreEqual("20s", anyOut.GetProperty("idle_session_check_interval").GetString());
        Assert.AreEqual("45s", anyOut.GetProperty("idle_session_timeout").GetString());
        Assert.AreEqual(2, anyOut.GetProperty("min_idle_session").GetInt32());
        Assert.AreEqual("firefox", anyOut.GetProperty("tls").GetProperty("utls").GetProperty("fingerprint").GetString());

        var singHy2 = BuildSingboxJson(new Hysteria2Server
        {
            Address = "hy2.example", Port = 443, Password = "pw", Cert = pem,
            ProtoExtra = { Ports = "443,5000-6000", HopInterval = "15" }
        });
        var hy2Out = singHy2.RootElement.GetProperty("outbounds")[0];
        Assert.IsFalse(hy2Out.TryGetProperty("server_port", out _));
        CollectionAssert.AreEqual(new[] { "443:443", "5000:6000" },
            hy2Out.GetProperty("server_ports").EnumerateArray().Select(p => p.GetString()).ToArray());
        Assert.AreEqual("15s", hy2Out.GetProperty("hop_interval").GetString());
        Assert.IsFalse(hy2Out.GetProperty("tls").GetProperty("insecure").GetBoolean());
        Assert.IsTrue(hy2Out.GetProperty("tls").GetProperty("certificate").GetArrayLength() > 0);

        var singWg = BuildSingboxJson(new WireGuardServer
        {
            Address = "wg.example", Port = 51820, Password = WgKey, PublicKey = WgKey,
            ProtoExtra = { WgInterfaceAddress = "10.0.0.2/32", WgReserved = "1,2,3" }
        });
        Assert.IsFalse(singWg.RootElement.GetProperty("route").GetProperty("auto_detect_interface").GetBoolean());
        Assert.AreEqual(WgKey, singWg.RootElement.GetProperty("endpoints")[0].GetProperty("peers")[0].GetProperty("public_key").GetString());

        var singSocks = BuildSingboxJson(new SocksServer("socks.example", 1080) { ProtoExtra = { Uot = true } });
        Assert.IsTrue(singSocks.RootElement.GetProperty("outbounds")[0].GetProperty("udp_over_tcp").GetBoolean());
        Assert.IsFalse(singSocks.RootElement.GetProperty("outbounds")[0].TryGetProperty("tls", out _));

        var singHttp = BuildSingboxJson(new HttpServer("http.example", 443)
        {
            StreamSecurity = "tls", Alpn = "h2", Fingerprint = "chrome",
            ProtoExtra = { HttpHeaders = "Cookie: a=1\nCookie: b=2" }
        });
        var cookieValues = singHttp.RootElement.GetProperty("outbounds")[0].GetProperty("headers").GetProperty("Cookie")
            .EnumerateArray().Select(v => v.GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "a=1", "b=2" }, cookieValues);

        Assert.ThrowsExactly<MessageException>(() => InvokeSingboxBuild(new VLESSServer { Address = "h", Port = 443, Password = Uuid, StreamSecurity = "tls", CertSha = "abc", MuxEnabled = false }));
        Assert.ThrowsExactly<MessageException>(() => InvokeSingboxBuild(new VLESSServer { Address = "h", Port = 443, Password = Uuid, StreamSecurity = "tls", EchConfigList = "ech", MuxEnabled = false }));
        Assert.ThrowsExactly<MessageException>(() => InvokeSingboxBuild(new VLESSServer { Address = "h", Port = 443, Password = Uuid, StreamSecurity = "reality", PublicKey = "pub", SpiderX = "/custom", MuxEnabled = false }));

        var xrayReality = V2rayConfigUtils.GenerateClientConfig(new VLESSServer
        {
            Address = "xr.example", Port = 443, Password = Uuid,
            Network = "xhttp", HeaderType = "packet-up", Extra = """{"xPaddingBytes":"100"}""",
            StreamSecurity = "reality", PublicKey = "pub", ShortId = "ab", SpiderX = "/sp", Mldsa65Verify = "pq",
            ProtoExtra = { Flow = "xtls-rprx-vision", VlessEncryption = "mlkem768x25519plus.native.0rtt.s" }
        }, "127.0.0.1", 19081);
        var xrUser = xrayReality.outbounds[0].settings;
        Assert.AreEqual("mlkem768x25519plus.native.0rtt.s", xrUser.encryption);
        Assert.AreEqual("xtls-rprx-vision", xrUser.flow);
        Assert.AreEqual("/sp", xrayReality.outbounds[0].streamSettings.realitySettings.spiderX);
        Assert.AreEqual("pq", xrayReality.outbounds[0].streamSettings.realitySettings.mldsa65Verify);

        var xrayTlsCert = V2rayConfigUtils.GenerateClientConfig(new VLESSServer
        {
            Address = "tls.example", Port = 443, Password = Uuid,
            Network = "xhttp", RequestHost = "h1.example", Path = "/example",
            StreamSecurity = "tls", Cert = pem, EchConfigList = "ech1", EchForceQuery = "full"
        }, "127.0.0.1", 19081);
        var xrTls = xrayTlsCert.outbounds[0].streamSettings.tlsSettings;
        Assert.AreEqual(true, xrTls.disableSystemRoot);
        Assert.AreEqual(false, xrTls.allowInsecure);
        Assert.AreEqual("ech1", xrTls.echConfigList);
        Assert.AreEqual("full", xrTls.echForceQuery);
        Assert.AreEqual("h1.example", xrayTlsCert.outbounds[0].streamSettings.xhttpSettings.host);

        var xrayTcp = V2rayConfigUtils.GenerateClientConfig(new VMessServer
        {
            Address = "tcp.example", Port = 80, Password = Uuid,
            Network = "tcp", HeaderType = "http", RequestHost = "cam.example", Path = "/fake",
            MuxEnabled = false
        }, "127.0.0.1", 19081);
        var tcpReq = JsonSerializer.Serialize(xrayTcp.outbounds[0].streamSettings.tcpSettings.header.request);
        StringAssert.Contains(tcpReq, "cam.example");
        StringAssert.Contains(tcpReq, "/fake");

        var xrayKcpDns = V2rayConfigUtils.GenerateClientConfig(new VMessServer
        {
            Address = "kcp.example", Port = 443, Password = Uuid,
            Network = "kcp", HeaderType = "dns", RequestHost = "dns.example", Path = "my-seed",
            MuxEnabled = false
        }, "127.0.0.1", 19081);
        var udpMasks = xrayKcpDns.outbounds[0].streamSettings.finalmask.udp;
        Assert.AreEqual("dns.example", udpMasks[0].settings.domain);
        Assert.AreEqual("mkcp-aes128gcm", udpMasks[1].type);

        var xrayWg = V2rayConfigUtils.GenerateClientConfig(new WireGuardServer
        {
            Address = "wg.example", Port = 51820, Password = WgKey, PublicKey = WgKey,
            ProtoExtra = { WgInterfaceAddress = "10.0.0.2/32" }
        }, "127.0.0.1", 19081);
        Assert.AreEqual(WgKey, xrayWg.outbounds[0].settings.peers[0].publicKey);

        var xrayHy2 = V2rayConfigUtils.GenerateClientConfig(new Hysteria2Server
        {
            Address = "hy2.example", Port = 443, Password = "pw",
            ProtoExtra = { UpMbps = 25, DownMbps = 80, Ports = "443,5000-6000", HopInterval = "12", SalamanderPass = "sal" }
        }, "127.0.0.1", 19081);
        Assert.AreEqual("25mbps", xrayHy2.outbounds[0].streamSettings.hysteriaSettings.up);
        Assert.AreEqual("80mbps", xrayHy2.outbounds[0].streamSettings.hysteriaSettings.down);
        Assert.AreEqual("salamander", xrayHy2.outbounds[0].streamSettings.finalmask.udp[0].type);
    }

    [TestMethod]
    public void StaticEchSurvivesTrojanImportAndBothTlsConfigBuilders()
    {
        var uri = $"trojan://pw@node.example:443?security=tls&ech={Uri.EscapeDataString(HysteriaEchConfig)}&echForceQuery=full";
        var node = ShareLink.ParseText(uri).Single();
        Assert.IsInstanceOfType<TrojanServer>(node);
        Assert.AreEqual(HysteriaEchConfig, node.EchConfigList);
        Assert.AreEqual("full", node.EchForceQuery);
        Assert.AreEqual(HysteriaEchConfig, ShareLink.ParseText(ShareLink.GetShareLink(node)).Single().EchConfigList);
        Assert.AreEqual("mihomo", CoreSelector.GetCoreDisplayName(node));

        var yaml = $"""
            proxies:
              - name: ech-trojan
                type: trojan
                server: node.example
                port: 443
                password: pw
                ech-opts:
                  enable: true
                  config: {HysteriaEchConfig}
            """;
        var clash = ShareLink.ParseText(yaml).Single();
        Assert.AreEqual(HysteriaEchConfig, clash.EchConfigList);
        ServerEditorHelper.PrepareForSave(clash);
        Assert.IsNull(ServerValidator.Validate(clash));

        Server[] nodes =
        [
            node, clash,
            new VMessServer { Password = Uuid, MuxEnabled = false },
            new VLESSServer { Password = Uuid, MuxEnabled = false },
            new Hysteria2Server { Password = "pw" },
            new TUICServer { Username = Uuid, Password = "pw" },
            new AnyTLSServer { Password = "pw" }
        ];
        foreach (var server in nodes)
        {
            server.Address = "node.example";
            server.Port = 443;
            server.StreamSecurity = "tls";
            server.EchConfigList = HysteriaEchConfig;
            Assert.AreEqual(HysteriaEchConfig, ShareLink.ParseText(ShareLink.GetShareLink(server)).Single().EchConfigList);
            using var mihomo = BuildMihomoJson(server);
            var opts = mihomo.RootElement.GetProperty("proxies")[0].GetProperty("ech-opts");
            Assert.IsTrue(opts.GetProperty("enable").GetBoolean());
            Assert.AreEqual(HysteriaEchConfig, opts.GetProperty("config").GetString());
            using var singbox = BuildSingboxJson(server);
            var ech = singbox.RootElement.GetProperty("outbounds")[0].GetProperty("tls").GetProperty("ech");
            Assert.IsTrue(ech.GetProperty("enabled").GetBoolean());
            var pem = string.Join("\n", ech.GetProperty("config").EnumerateArray().Select(line => line.GetString()));
            Assert.AreEqual(PemEncoding.WriteString("ECH CONFIGS", Convert.FromBase64String(HysteriaEchConfig)), pem);
        }

        node.Cert = SelfSignedPem.Value;
        Assert.AreEqual("sing-box", CoreSelector.GetCoreDisplayName(node));
        using var certificateConfig = BuildSingboxJson(node);
        Assert.IsTrue(certificateConfig.RootElement.GetProperty("outbounds")[0].GetProperty("tls").TryGetProperty("ech", out _));
    }

    [TestMethod]
    public void StaticEchDoesNotDiscardUnsupportedOrDisabledConfigurations()
    {
        var node = new TrojanServer { Address = "node.example", Port = 443, Password = "pw", StreamSecurity = "tls", EchForceQuery = "full" };
        using var mihomo = BuildMihomoJson(node);
        Assert.IsFalse(mihomo.RootElement.GetProperty("proxies")[0].TryGetProperty("ech-opts", out _));
        using var singbox = BuildSingboxJson(node);
        Assert.IsFalse(singbox.RootElement.GetProperty("outbounds")[0].GetProperty("tls").TryGetProperty("ech", out _));

        node.EchConfigList = "https://dns.example/dns-query";
        Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(node));
        Assert.ThrowsExactly<MessageException>(() => InvokeSingboxBuild(node));
        node.EchConfigList = HysteriaEchConfig;
        node.EchForceQuery = "invalid";
        Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(node));
        Assert.ThrowsExactly<MessageException>(() => InvokeSingboxBuild(node));

        var vless = new VLESSServer { Address = "node.example", Port = 443, Password = Uuid, StreamSecurity = "none", EchConfigList = HysteriaEchConfig, MuxEnabled = false };
        Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(vless));
        Assert.ThrowsExactly<MessageException>(() => InvokeSingboxBuild(vless));
    }

    [TestMethod]
    public async Task SingboxTestBinaryMatchesFirstInstallVersionAndHasNaiveRuntime()
    {
        var repoRoot = FindRepoRoot();
        Assert.IsNotNull(repoRoot);
        var directory = Path.Combine(repoRoot, "Storage", "sing_box");
        var version = await CoreVersion.ReadAsync(Path.Combine(directory, "sing-box.exe"));
        Assert.AreEqual(OptionalCore.Singbox.Version, version);
        Assert.IsTrue(EnvironmentChecker.HasLibcronet(Path.Combine(directory, "libcronet.dll")));
    }

    [TestMethod]
    public async Task GeneratedConfigsPassCoreSchemaChecksWhenBinariesExist()
    {
        var repoRoot = FindRepoRoot();
        if (repoRoot == null)
            return;

        var pem = SelfSignedPem.Value;
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var temp = Directory.CreateTempSubdirectory("netch-core-schema-");
        try
        {
            var (sshPem, sshHostKey) = CreateEphemeralSshCredentials();

            var mihomoExe = Path.Combine(repoRoot, "Other", "release", "mihomo.exe");
            if (File.Exists(mihomoExe))
            {
                var mihomoServers = new Server[]
                {
                    new TrojanServer { Address = "127.0.0.1", Port = 443, Password = "pw", Network = "tcp", StreamSecurity = "tls", EchConfigList = HysteriaEchConfig, EchForceQuery = "full" },
                    new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "tcp", StreamSecurity = "tls", EchConfigList = HysteriaEchConfig, MuxEnabled = false },
                    new VMessServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "tcp", StreamSecurity = "tls", EchConfigList = HysteriaEchConfig, MuxEnabled = false },
                    new TUICServer { Address = "127.0.0.1", Port = 443, Username = Uuid, Password = "pw", ProtoExtra = { CongestionControl = "bbr", TuicUdpRelayMode = "quic", TuicReduceRtt = true, TuicDisableSni = true } },
                    new TUICServer { Address = "127.0.0.1", Port = 443, Username = Uuid, Password = "pw", EchConfigList = HysteriaEchConfig },
                    new AnyTLSServer { Address = "127.0.0.1", Port = 443, Password = "pw", EchConfigList = HysteriaEchConfig, ProtoExtra = { AnyTlsIdleSessionCheckIntervalSeconds = 20, AnyTlsIdleSessionTimeoutSeconds = 45, AnyTlsMinIdleSession = 2 } },
                    new Hysteria2Server { Address = "127.0.0.1", Port = 443, Password = "pw", CertSha = new string('a', 64), EchConfigList = HysteriaEchConfig, ProtoExtra = { Obfs = "gecko", SalamanderPass = "obfs-pw", GeckoMinPacketSize = "128", GeckoMaxPacketSize = "512", Ports = "443,5000-6000", HopInterval = "15", HopIntervalMax = "30", BbrProfile = "standard" } },
                    new ShadowsocksServer { Address = "127.0.0.1", Port = 443, Password = "pw", ProtoExtra = { SsMethod = "aes-128-gcm", Uot = true, SsPlugin = "v2ray-plugin", SsPluginOptions = "mode=websocket;mux=1;tls" } },
                    new WireGuardServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32", WgReserved = "1,2,3" } },
                    new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "xhttp", HeaderType = "packet-up", StreamSecurity = "tls", MuxEnabled = false },
                    new ShadowTLSServer { Address = "127.0.0.1", Port = 443, Password = "pw", Sni = "stls.example", Alpn = "h2", Fingerprint = "chrome", ProtoExtra = { SsMethod = "aes-128-gcm", ShadowTlsVersion = 3, ShadowTlsPassword = "hpw", Uot = true } },
                    new SSHServer { Address = "127.0.0.1", Port = 22, Username = "root", ProtoExtra = { SshPrivateKey = sshPem, SshHostKey = sshHostKey, SshHostKeyAlgorithms = "ssh-ed25519" } },
                    new TrustTunnelServer { Address = "127.0.0.1", Port = 443, Username = "tt-u", Password = "tt-p", Sni = "tt.local", Alpn = "h2", Fingerprint = "chrome", Cert = pem, EchConfigList = "AQIDBA==", ProtoExtra = { TrustTunnelHealthCheck = true, TrustTunnelNameCertVerify = "tt.local", TrustTunnelMaxConnections = 8, TrustTunnelMinStreams = 4 } },
                    new TrustTunnelServer { Address = "127.0.0.1", Port = 443, Username = "tt-u", Password = "tt-p", Sni = "tt-q.local", ProtoExtra = { TrustTunnelQuic = true, CongestionControl = "bbr", BbrProfile = "aggressive", TrustTunnelMaxStreams = 16 } },
                    new MieruServer { Address = "127.0.0.1", Port = 2012, Username = "m-u", Password = "m-p", ProtoExtra = { MieruTransport = "UDP", MieruMultiplexing = "MULTIPLEXING_LOW", MieruHandshakeMode = "HANDSHAKE_NO_WAIT" } },
                    new MieruServer { Address = "127.0.0.1", Port = 2010, Username = "m-u", Password = "m-p", ProtoExtra = { MieruTransport = "TCP", MieruPortRange = "2010-2020", MieruMultiplexing = "MULTIPLEXING_HIGH", MieruHandshakeMode = "HANDSHAKE_STANDARD", MieruTrafficPattern = "CgA=" } },
                    new ShadowQUICServer { Address = "127.0.0.1", Port = 10443, Username = "sq-u", Password = "sq-p", Sni = "sq.example", Alpn = "h3", ProtoExtra = { ShadowQuicVersions = "v1,v2", ShadowQuicUdpOverStream = true, ShadowQuicZeroRtt = true, ShadowQuicKeepAliveInterval = 10000, CongestionControl = "bbr", BbrProfile = "standard", UpMbps = 100, DownMbps = 200, ShadowQuicCwnd = 32, ShadowQuicMaxDatagramFrameSize = 1400, ShadowQuicMaxOpenStreams = 1024, ShadowQuicDisableMtuDiscovery = true } },
                    new AmneziaWGServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32", AwgJc = 4, AwgJmin = 40, AwgJmax = 70, AwgS1 = 15, AwgS2 = 30, AwgS3 = 10, AwgS4 = 20, AwgH1 = "100000-200000", AwgH2 = "200001-300000", AwgH3 = "300001-400000", AwgH4 = "400001-500000", AwgI1 = "<b 0xc700000001><r 16>" } },
                    new AmneziaWGServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32,fd00::2/128", AwgVersion = 3, AwgHeaderProtectionKey = WgKey, AwgContentPaddingAddition = "10-100", AwgJc = 4, AwgJmin = 40, AwgJmax = 70, AwgS1 = 15, AwgS2 = 30, AwgS3 = 20, AwgS4 = 12, AwgH1 = "1", AwgH2 = "2", AwgH3 = "3", AwgH4 = "4", AwgRandomTrailers = true, AwgDisableCookies = true } }
                };
                for (var i = 0; i < mihomoServers.Length; i++)
                {
                    var server = mihomoServers[i];
                    var path = Path.Combine(temp.FullName, $"mihomo-{i}-{server.ConfigType}.json");
                    File.WriteAllText(path, JsonSerializer.Serialize(InvokeMihomoBuild(server), Netch.Global.NewCustomJsonSerializerOptions()), utf8NoBom);
                    await CoreSchemaCheck.RunAsync(mihomoExe, $"-t -d \"{temp.FullName}\" -f \"{path}\"", $"mihomo {server.ConfigType} #{i}");
                }
            }

            var singboxExe = Path.Combine(repoRoot, "Storage", "sing_box", "sing-box.exe");
            if (File.Exists(singboxExe))
            {
                Assert.IsTrue(EnvironmentChecker.HasLibcronet(Path.Combine(repoRoot, "Storage", "sing_box", "libcronet.dll")));
                var singboxServers = new Server[]
                {
                    new TrojanServer { Address = "127.0.0.1", Port = 443, Password = "pw", Network = "tcp", StreamSecurity = "tls", Cert = pem, EchConfigList = HysteriaEchConfig, EchForceQuery = "full" },
                    new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "tcp", StreamSecurity = "tls", EchConfigList = HysteriaEchConfig, MuxEnabled = false },
                    new VMessServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "tcp", StreamSecurity = "tls", EchConfigList = HysteriaEchConfig, MuxEnabled = false },
                    new TUICServer { Address = "127.0.0.1", Port = 443, Username = Uuid, Password = "pw", Cert = pem, ProtoExtra = { CongestionControl = "bbr", TuicUdpRelayMode = "quic", TuicReduceRtt = true, TuicDisableSni = true } },
                    new TUICServer { Address = "127.0.0.1", Port = 443, Username = Uuid, Password = "pw", EchConfigList = HysteriaEchConfig },
                    new AnyTLSServer { Address = "127.0.0.1", Port = 443, Password = "pw", Fingerprint = "chrome", EchConfigList = HysteriaEchConfig, ProtoExtra = { AnyTlsIdleSessionCheckIntervalSeconds = 20, AnyTlsIdleSessionTimeoutSeconds = 45, AnyTlsMinIdleSession = 2 } },
                    new Hysteria2Server { Address = "127.0.0.1", Port = 443, Password = "pw", Cert = pem, EchConfigList = HysteriaEchConfig, ProtoExtra = { Obfs = "gecko", SalamanderPass = "obfs-pw", GeckoMinPacketSize = "128", GeckoMaxPacketSize = "512", Ports = "443,5000-6000", HopInterval = "15", HopIntervalMax = "30", BbrProfile = "standard" } },
                    new NaiveServer { Address = "127.0.0.1", Port = 443, Username = "u", Password = "p", ProtoExtra = { NaiveQuic = true, CongestionControl = "bbr2", InsecureConcurrency = 2, Uot = true } },
                    new WireGuardServer { Address = "127.0.0.1", Port = 51820, Password = WgKey, ProtoExtra = { WgPublicKey = WgKey, WgInterfaceAddress = "10.0.0.2/32", WgReserved = "1,2,3" } },
                    new HttpServer("127.0.0.1", 443, "u", "p") { StreamSecurity = "tls", Alpn = "h2", Fingerprint = "chrome", ProtoExtra = { HttpHeaders = "Cookie: a=1\nCookie: b=2" } },
                    new SocksServer("127.0.0.1", 1080) { ProtoExtra = { Uot = true } },
                    new ShadowTLSServer { Address = "127.0.0.1", Port = 443, Password = "pw", Sni = "v1.example", ProtoExtra = { SsMethod = "aes-128-gcm", ShadowTlsVersion = 1 } },
                    new ShadowTLSServer { Address = "127.0.0.1", Port = 444, Password = "pw", Sni = "v3.example", Cert = pem, ProtoExtra = { SsMethod = "aes-128-gcm", ShadowTlsVersion = 3, ShadowTlsPassword = "hpw", Uot = true } },
                    new SSHServer { Address = "127.0.0.1", Port = 22, Username = "root", ProtoExtra = { SshPrivateKey = sshPem, SshHostKey = sshHostKey, SshHostKeyAlgorithms = "ssh-ed25519", SshClientVersion = "SSH-2.0-OpenSSH_9.6" } }
                };
                for (var i = 0; i < singboxServers.Length; i++)
                {
                    var server = singboxServers[i];
                    var path = Path.Combine(temp.FullName, $"singbox-{i}-{server.ConfigType}.json");
                    File.WriteAllText(path, JsonSerializer.Serialize(InvokeSingboxBuild(server), Netch.Global.NewCustomJsonSerializerOptions()), utf8NoBom);
                    await CoreSchemaCheck.RunAsync(singboxExe, $"check -c \"{path}\"", $"sing-box {server.ConfigType} #{i}");
                }
            }

            var xrayExe = Path.Combine(repoRoot, "Other", "release", "xray.exe");
            if (File.Exists(xrayExe))
            {
                var xrayServers = new Server[]
                {
                    new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "xhttp", HeaderType = "packet-up", Extra = """{"xPaddingBytes":"100-200"}""", StreamSecurity = "tls", EchConfigList = "ech-test", EchForceQuery = "full" },
                    new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "reality", PublicKey = "6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", ShortId = "ab", SpiderX = "/sp" },
                    new VLESSServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "tcp", StreamSecurity = "tls", MuxEnabled = true },
                    new VMessServer { Address = "127.0.0.1", Port = 443, Password = Uuid, Network = "tcp", MuxEnabled = true, ProtoExtra = { VmessSecurity = "auto" } },
                    new SocksServer { Address = "127.0.0.1", Port = 1080, Username = "u", Password = "p" },
                    new HttpServer { Address = "127.0.0.1", Port = 8080, Username = "u", Password = "p" },
                    new ShadowsocksServer { Address = "127.0.0.1", Port = 443, Password = "pw", ProtoExtra = { SsMethod = "aes-128-gcm" } },
                    new TrojanServer { Address = "127.0.0.1", Port = 443, Password = "pw", StreamSecurity = "tls" }
                };
                for (var i = 0; i < xrayServers.Length; i++)
                {
                    var path = Path.Combine(temp.FullName, $"xray-{i}.json");
                    var cfg = V2rayConfigUtils.GenerateClientConfig(xrayServers[i], "127.0.0.1", 19081);
                    File.WriteAllText(path, JsonSerializer.Serialize(cfg, Netch.Global.NewCustomJsonSerializerOptions()), utf8NoBom);
                    await CoreSchemaCheck.RunAsync(xrayExe, $"run -test -c \"{path}\"", $"xray #{i}");
                }
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static Dictionary<string, object> InvokeMihomoBuild(Server server) =>
        MihomoConfig.Build(server, "127.0.0.1", "127.0.0.1", 19081);

    private static JsonDocument BuildMihomoJson(Server server) =>
        JsonDocument.Parse(JsonSerializer.Serialize(InvokeMihomoBuild(server), Netch.Global.NewCustomJsonSerializerOptions()));

    private static object InvokeSingboxBuild(Server server, string serverAddress = null)
    {
        try
        {
            var controller = (SingboxController)RuntimeHelpers.GetUninitializedObject(typeof(SingboxController));
            controller.LocalAddress = "127.0.0.1";
            controller.Socks5LocalPort = 19081;
            return typeof(SingboxController).GetMethod("BuildConfig", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(controller, [server, serverAddress])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }
    }

    private static JsonDocument BuildSingboxJson(Server server, string serverAddress = null) =>
        JsonDocument.Parse(JsonSerializer.Serialize(InvokeSingboxBuild(server, serverAddress), Netch.Global.NewCustomJsonSerializerOptions()));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Netch.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    [TestMethod]
    public async Task SchemaCheckDrainsLargeStderrAndReportsBothStreamsOnFailure()
    {
        var error = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => CoreSchemaCheck.RunAsync(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /q /c \"(for /l %i in (1,1,4096) do @echo stderr-line-%i-0123456789) 1>&2 & echo stdout-done & exit /b 7\"",
            "large output"));
        StringAssert.Contains(error.Message, "large output failed (7)");
        StringAssert.Contains(error.Message, "stdout-done");
        StringAssert.Contains(error.Message, "stderr-line-4096-0123456789");
    }

    [TestMethod]
    public async Task SchemaCheckStopsHungProcessTreeWhileOutputIsOpen()
    {
        var error = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => CoreSchemaCheck.RunAsync(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /q /c \"echo waiting-for-child & ping.exe -n 30 127.0.0.1\"",
            "hung check", timeoutMs: 1000).WaitAsync(TimeSpan.FromSeconds(10)));
        StringAssert.Contains(error.Message, "hung check timed out");
        StringAssert.Contains(error.Message, "waiting-for-child");
    }

    private static string CreateSelfSignedPem()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=netch.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return cert.ExportCertificatePem();
    }

    private static (string Pem, string Ed25519HostKey) CreateEphemeralSshCredentials()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportRSAPrivateKeyPem();

        var algo = "ssh-ed25519"u8;
        var blob = new byte[4 + algo.Length + 4 + 32];
        blob[3] = (byte)algo.Length;
        algo.CopyTo(blob.AsSpan(4));
        blob[4 + algo.Length + 3] = 32;
        for (var i = 0; i < 32; i++)
            blob[4 + algo.Length + 4 + i] = (byte)(i + 1);

        return (pem, $"ssh-ed25519 {Convert.ToBase64String(blob)}");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Hysteria2PinUsesMihomoWithPortHoppingAndKeepsTlsOptions(bool clash)
    {
        var pin = new string('a', 64);
        var uri = $"hysteria2://pw@hy2.example:443,5000-6000/?pinSHA256={pin}&ech={Uri.EscapeDataString(HysteriaEchConfig)}&hop-interval=15-30&bbr-profile=aggressive&upmbps=0&downmbps=0";
        var yaml = $"""
            proxies:
              - name: hy2
                type: hysteria2
                server: hy2.example
                port: 443
                password: pw
                fingerprint: {pin}
                ech-opts:
                  enable: true
                  config: {HysteriaEchConfig}
                ports: 443,5000-6000
                hop-interval: 15-30
                bbr-profile: aggressive
            """;
        var node = (Hysteria2Server)ShareLink.ParseText(clash ? yaml : uri).Single();
        node = (Hysteria2Server)ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        Netch.Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure = true;
        Netch.Global.Settings.V2RayConfig.HysteriaItem.UpMbps = 100;
        Netch.Global.Settings.V2RayConfig.HysteriaItem.DownMbps = 200;

        Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(node));
        using var mihomo = BuildMihomoJson(node);
        var proxy = mihomo.RootElement.GetProperty("proxies")[0];
        Assert.AreEqual(pin, proxy.GetProperty("fingerprint").GetString());
        Assert.IsFalse(proxy.GetProperty("skip-cert-verify").GetBoolean());
        Assert.AreEqual(HysteriaEchConfig, proxy.GetProperty("ech-opts").GetProperty("config").GetString());
        Assert.AreEqual("15-30", proxy.GetProperty("hop-interval").GetString());
        Assert.AreEqual("aggressive", proxy.GetProperty("bbr-profile").GetString());
        Assert.IsFalse(proxy.TryGetProperty("up", out _));
        Assert.IsFalse(proxy.TryGetProperty("down", out _));
    }

    [TestMethod]
    public void NaiveRejectsMixedOrPartialPemBeforeSavingImportingOrSharing()
    {
        var pem = SelfSignedPem.Value;
        var node = new NaiveServer { Address = "node.example", Port = 443, Password = "pw", StreamSecurity = "tls" };
        const string key = "-----BEGIN PRIVATE KEY-----\nDUMMY\n-----END PRIVATE KEY-----";
        foreach (var invalid in new[]
        {
            $"{key}\n{pem}", $"{pem}\n{key}", $"{pem}\nextra\n{pem}", $"{pem}\n-----BEGIN CERTIFICATE-----",
            $"{pem}\n-----BEGIN CERTIFICATE-----\nAQID\n-----END CERTIFICATE-----",
            "-----BEGIN CERTIFICATE-----\n-----END CERTIFICATE-----"
        })
        {
            node.Cert = invalid;
            Assert.AreEqual("Invalid PEM certificate.", ServerEditorHelper.ValidateForSave(node, new NaiveUtil()));
            Assert.Throws<NotSupportedException>(() => ShareLink.GetShareLink(node));
            Assert.Throws<NotSupportedException>(() => ShareLink.GetNetchLink(node));
            Assert.Throws<MessageException>(() => SingboxController.BuildProxy(node));
            var json = JsonSerializer.Serialize(new
            {
                outbounds = new[] { new { type = "naive", server = node.Address, server_port = 443, password = "pw",
                    tls = new { enabled = true, certificate = invalid } } }
            });
            Assert.IsEmpty(ShareLink.ParseText(json, out var skipped));
            Assert.AreEqual(1, skipped);
        }
    }

    [TestMethod]
    public void SharedTlsNodesPreservePemCertificate()
    {
        Server[] nodes =
        [
            new AnyTLSServer(), new TUICServer(), new MASQUEServer(), new NaiveServer(),
            new Hysteria2Server(), new VMessServer(), new VLESSServer(), new TrojanServer()
        ];
        foreach (var node in nodes)
        {
            node.Address = "node.example";
            node.Port = 443;
            node.Username = Uuid;
            node.Password = Uuid;
            node.StreamSecurity = "tls";
            node.Cert = SelfSignedPem.Value;
            var link = ShareLink.GetShareLink(node);
            StringAssert.StartsWith(link, "Netch://");
            Assert.AreEqual(node.Cert, ShareLink.ParseText(link).Single().Cert);
        }
    }

    [TestMethod]
    public void RealityWithoutFingerprintFollowsGlobalInCoreConfigsAndCliTemplates()
    {
        var basic = Netch.Global.Settings.V2RayConfig.CoreBasicItem;
        basic.DefFingerprint = "firefox";
        var fromLink = ShareLink.ParseText($"vless://{Uuid}@node.example:443?security=reality&pbk=6AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA").Single();
        Assert.IsTrue(string.IsNullOrEmpty(fromLink.Fingerprint));
        Assert.IsFalse(ShareLink.GetShareLink(fromLink).Contains("fp=", StringComparison.Ordinal));
        foreach (var (setting, expected) in new[] { ("safari", "safari"), ("none", "chrome"), ("", "chrome") })
        {
            basic.DefFingerprint = setting;
            using var mihomo = BuildMihomoJson(fromLink);
            Assert.AreEqual(expected, mihomo.RootElement.GetProperty("proxies")[0].GetProperty("client-fingerprint").GetString());
            using var singbox = BuildSingboxJson(fromLink);
            Assert.AreEqual(expected, singbox.RootElement.GetProperty("outbounds")[0].GetProperty("tls").GetProperty("utls").GetProperty("fingerprint").GetString());
            var xray = V2rayConfigUtils.GenerateClientConfig(fromLink, "127.0.0.1", 19081);
            Assert.AreEqual(expected, xray.outbounds[0].streamSettings.realitySettings.fingerprint);
            Assert.AreEqual(expected, CustomCoreHelper.RenderArguments("{fingerprint}", fromLink, "127.0.0.1", "127.0.0.1", 19081));
        }
    }

    [TestMethod]
    public void MihomoConfigRejectsV1ShadowTlsAndSshClientVersion()
    {
        Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(new ShadowTLSServer
        {
            Address = "127.0.0.1", Port = 443, Password = "pw", ProtoExtra = { SsMethod = "aes-128-gcm", ShadowTlsVersion = 1 }
        }));
        Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(new SSHServer
        {
            Address = "127.0.0.1", Port = 22, Username = "root", Password = "pw", ProtoExtra = { SshClientVersion = "SSH-2.0-OpenSSH_9.6" }
        }));
    }

    [TestMethod]
    public void MihomoShadowTlsPluginOptsAndSingboxHysteria2HopIntervalClampingWork()
    {
        var stls = new ShadowTLSServer
        {
            Address = "edge.example",
            Port = 443,
            Password = "ss-pw",
            AllowInsecure = true,
            ProtoExtra =
            {
                SsMethod = "chacha20-poly1305",
                ShadowTlsVersion = 3,
                ShadowTlsPassword = "stls-pw",
                Uot = true
            }
        };

        using var mihomoDoc = BuildMihomoJson(stls);
        var proxy = mihomoDoc.RootElement.GetProperty("proxies")[0];
        Assert.AreEqual("chacha20-ietf-poly1305", proxy.GetProperty("cipher").GetString());
        Assert.IsTrue(proxy.GetProperty("udp-over-tcp").GetBoolean());
        Assert.AreEqual(2, proxy.GetProperty("udp-over-tcp-version").GetInt32());
        Assert.IsFalse(proxy.TryGetProperty("skip-cert-verify", out _));
        var pluginOpts = proxy.GetProperty("plugin-opts");
        Assert.AreEqual("edge.example", pluginOpts.GetProperty("host").GetString());
        Assert.IsTrue(pluginOpts.GetProperty("skip-cert-verify").GetBoolean());

        var hy2 = new Hysteria2Server
        {
            Address = "hy2.example",
            Port = 443,
            Password = "pw",
            ProtoExtra =
            {
                Ports = "10000-20000",
                HopIntervalMax = "15"
            }
        };

        using var sbDoc = BuildSingboxJson(hy2);
        var outbound = sbDoc.RootElement.GetProperty("outbounds")[0];
        Assert.AreEqual("15s", outbound.GetProperty("hop_interval").GetString());
        Assert.AreEqual("15s", outbound.GetProperty("hop_interval_max").GetString());

        var previousDefAllowInsecure = Netch.Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure;
        try
        {
            Netch.Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure = true;
            var ttPinned = new TrustTunnelServer
            {
                Address = "tt.example",
                Port = 443,
                Cert = SelfSignedPem.Value,
                ProtoExtra = { TrustTunnelQuic = true, CongestionControl = "cubic", BbrProfile = "aggressive" }
            };
            using var ttDoc = BuildMihomoJson(ttPinned);
            var ttProxy = ttDoc.RootElement.GetProperty("proxies")[0];
            Assert.IsFalse(ttProxy.GetProperty("skip-cert-verify").GetBoolean());
            Assert.IsFalse(ttProxy.TryGetProperty("bbr-profile", out _));
        }
        finally
        {
            Netch.Global.Settings.V2RayConfig.CoreBasicItem.DefAllowInsecure = previousDefAllowInsecure;
        }

        var sqCubic = new ShadowQUICServer
        {
            Address = "sq.example",
            Port = 443,
            Username = "u",
            Password = "p",
            ProtoExtra = { CongestionControl = "cubic", BbrProfile = "aggressive" }
        };
        using var sqDoc = BuildMihomoJson(sqCubic);
        Assert.IsFalse(sqDoc.RootElement.GetProperty("proxies")[0].TryGetProperty("bbr-profile", out _));
    }

    [TestMethod]
    public void GlobalMuxOnlyAppliesToXrayAndExplicitMuxIsValidated()
    {
        var previousMux = Netch.Global.Settings.V2RayConfig.CoreBasicItem.MuxEnabled;
        var previousCustomCores = Netch.Global.Settings.CustomCores;
        try
        {
            Netch.Global.Settings.V2RayConfig.CoreBasicItem.MuxEnabled = true;

            var mihomoVless = new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "ws", StreamSecurity = "tls" };
            var mihomoVmess = new VMessServer { Address = "h", Port = 443, Password = Uuid };
            Assert.IsNull(ServerValidator.Validate(mihomoVless));
            Assert.IsNull(ServerValidator.Validate(mihomoVmess));
            Assert.IsNotNull(InvokeMihomoBuild(mihomoVless));
            Assert.IsNotNull(InvokeMihomoBuild(mihomoVmess));

            var singboxVless = new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "quic", StreamSecurity = "tls" };
            var singboxVmess = new VMessServer { Address = "h", Port = 443, Password = Uuid, Network = "quic", StreamSecurity = "tls" };
            Assert.IsNull(ServerValidator.Validate(singboxVless));
            Assert.IsNull(ServerValidator.Validate(singboxVmess));
            Assert.IsNotNull(InvokeSingboxBuild(singboxVless));
            Assert.IsNotNull(InvokeSingboxBuild(singboxVmess));

            mihomoVless.MuxEnabled = false;
            mihomoVmess.MuxEnabled = false;
            singboxVless.MuxEnabled = false;
            singboxVmess.MuxEnabled = false;
            Assert.IsNotNull(InvokeMihomoBuild(mihomoVless));
            Assert.IsNotNull(InvokeMihomoBuild(mihomoVmess));
            Assert.IsNotNull(InvokeSingboxBuild(singboxVless));
            Assert.IsNotNull(InvokeSingboxBuild(singboxVmess));

            mihomoVless.MuxEnabled = true;
            mihomoVmess.MuxEnabled = true;
            singboxVless.MuxEnabled = true;
            singboxVmess.MuxEnabled = true;
            Assert.AreEqual("Disable legacy V2Ray Mux for this Mihomo node.", ServerValidator.Validate(mihomoVless));
            Assert.AreEqual("Disable legacy V2Ray Mux for this Mihomo node.", ServerValidator.Validate(mihomoVmess));
            Assert.AreEqual("Disable legacy V2Ray Mux for this sing-box node.", ServerValidator.Validate(singboxVless));
            Assert.AreEqual("Disable legacy V2Ray Mux for this sing-box node.", ServerValidator.Validate(singboxVmess));
            Assert.ThrowsExactly<MessageException>(() => InvokeMihomoBuild(mihomoVless));
            Assert.ThrowsExactly<MessageException>(() => InvokeSingboxBuild(singboxVless));
            Assert.ThrowsExactly<MessageException>(() => InvokeSingboxBuild(singboxVmess));

            var xhttpInherited = new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls" };
            Assert.AreEqual(CoreKind.Mihomo, CoreSelector.SelectCore(xhttpInherited));
            Assert.IsNull(ServerValidator.Validate(xhttpInherited));
            Assert.IsNotNull(InvokeMihomoBuild(xhttpInherited));
            xhttpInherited.Extra = "{\"noGRPCHeader\":true}";
            Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(xhttpInherited));
            Assert.IsNull(V2rayConfigUtils.GenerateClientConfig(xhttpInherited, "127.0.0.1", 19081).outbounds[0].settings.multiplex);

            var xhttpExplicit = new VLESSServer { Address = "h", Port = 443, Password = Uuid, Network = "xhttp", StreamSecurity = "tls", MuxEnabled = true };
            Assert.AreEqual(CoreKind.Xray, CoreSelector.SelectCore(xhttpExplicit));
            Assert.IsNull(ServerValidator.Validate(xhttpExplicit));
            Assert.IsNull(V2rayConfigUtils.GenerateClientConfig(xhttpExplicit, "127.0.0.1", 19081).outbounds[0].settings.multiplex);

            var customXray = new CustomCore
            {
                Id = "xray-vless",
                Name = "Custom Xray",
                Protocol = EConfigType.VLESS,
                ExecutablePath = "xray.exe",
                Mode = CustomCoreMode.XrayConfig
            };
            Netch.Global.Settings.CustomCores = [customXray];
            var tcpCustomXrayInherited = new VLESSServer
            {
                Address = "h",
                Port = 443,
                Password = Uuid,
                Network = "tcp",
                ProtoExtra = { CustomCoreId = customXray.Id }
            };
            Assert.IsNull(ServerValidator.Validate(tcpCustomXrayInherited));
            Assert.IsTrue(V2rayConfigUtils.GenerateClientConfig(tcpCustomXrayInherited, "127.0.0.1", 19081).outbounds[0].settings.multiplex.xudpMaxInnerConns > 0);

            var tcpCustomXray = new VLESSServer
            {
                Address = "h",
                Port = 443,
                Password = Uuid,
                Network = "tcp",
                MuxEnabled = true,
                ProtoExtra = { CustomCoreId = customXray.Id }
            };
            Assert.IsNull(ServerValidator.Validate(tcpCustomXray));
            Assert.IsTrue(V2rayConfigUtils.GenerateClientConfig(tcpCustomXray, "127.0.0.1", 19081).outbounds[0].settings.multiplex.xudpMaxInnerConns > 0);
        }
        finally
        {
            Netch.Global.Settings.V2RayConfig.CoreBasicItem.MuxEnabled = previousMux;
            Netch.Global.Settings.CustomCores = previousCustomCores;
        }
    }
}
