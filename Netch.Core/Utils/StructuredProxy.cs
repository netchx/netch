using Netch.Models;
using Netch.Servers;

namespace Netch.Utils;

internal enum ProxyFormat { Clash, SingBox, Xray }

/// <summary>Conventions shared by the structured subscription formats after their own syntax has been decoded.</summary>
internal static class StructuredProxy
{
    // Keep the supported aliases explicit. A protocol known to one core may use a different
    // settings schema or have no implementation at all in another format.
    internal static Server Create(ProxyFormat format, string kind) => (format, kind) switch
    {
        (_, "vless") => new VLESSServer(),
        (_, "vmess") => new VMessServer(),
        (_, "trojan") => new TrojanServer(),
        (_, "http") => new HttpServer(),
        (_, "wireguard") => new WireGuardServer(),
        (ProxyFormat.Clash, "ss") or (ProxyFormat.SingBox or ProxyFormat.Xray, "shadowsocks") => new ShadowsocksServer(),
        (ProxyFormat.Clash, "socks5") or (ProxyFormat.SingBox or ProxyFormat.Xray, "socks") => new SocksServer(),
        (ProxyFormat.Clash or ProxyFormat.SingBox, "hysteria2") or (ProxyFormat.Xray, "hysteria") => new Hysteria2Server(),
        (ProxyFormat.Clash or ProxyFormat.SingBox, "tuic") => new TUICServer(),
        (ProxyFormat.Clash or ProxyFormat.SingBox, "anytls") => new AnyTLSServer(),
        (ProxyFormat.Clash or ProxyFormat.SingBox, "naive") => new NaiveServer(),
        (ProxyFormat.Clash or ProxyFormat.SingBox, "ssh") => new SSHServer(),
        (ProxyFormat.Clash, "masque") or (ProxyFormat.SingBox, "masque-client") => new MASQUEServer(),
        (ProxyFormat.Clash, "ssr") => new ShadowsocksRServer(),
        (ProxyFormat.Clash, "trusttunnel") => new TrustTunnelServer(),
        (ProxyFormat.Clash, "mieru") => new MieruServer(),
        (ProxyFormat.Clash, "shadowquic") => new ShadowQUICServer(),
        (ProxyFormat.Clash, _) => throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedProtocol,
            "type", "Unknown Clash proxy type."),
        _ => throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedProtocol,
            "type/protocol", "Unknown JSON outbound type.")
    };

    // Both Clash HTTP camouflage and Xray TCP requests can have multiple paths, hosts and header values.
    internal static void ApplyHttpRequest(Server server, string section, string? method, string[]? paths,
        IEnumerable<(string Name, string[] Values)> headers)
    {
        var extra = server.ProtoExtra;
        extra.TcpHttpMethod = method;
        if (paths != null)
        {
            if (paths.Any(path => string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl)))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, section + ".path",
                    "Expected nonempty HTTP paths without control characters.");
            server.Path = paths.FirstOrDefault() ?? "/";
            if (paths.Length > 1) extra.TcpHttpExtraPaths = string.Join("\n", paths.Skip(1));
        }

        var lines = new List<string>();
        foreach (var (name, values) in headers)
        {
            if (!ProxyHeaders.IsValidName(name) || values.Any(value => !ProxyHeaders.IsValidValue(value)))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, section + ".headers",
                    "Invalid HTTP header name or value.");
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                if (values.Any(value => string.IsNullOrWhiteSpace(value) || value.Contains(',')))
                    throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, section + ".headers.Host",
                        "Expected individual HTTP host names.");
                server.RequestHost = string.Join(",", values);
            }
            else
                lines.AddRange(values.Select(value => $"{name}: {value}"));
        }
        if (lines.Count > 0) extra.TcpHttpHeaders = string.Join("\n", lines);
    }
}
