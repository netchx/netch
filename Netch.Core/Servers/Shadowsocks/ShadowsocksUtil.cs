using Netch.Enums;
using Netch.Interfaces;
using Netch.Manager;
using Netch.Models;
using Netch.Services;
using Netch.Utils;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Netch.Servers;

public class ShadowsocksUtil : ServerUtilBase, IServerUtil
{
    public ushort Priority { get; } = 1;

    public string TypeName { get; } = "Shadowsocks";

    public string FullName { get; } = "Shadowsocks";

    public string ShortName { get; } = "SS";

    public string[] UriScheme { get; } = { "ss", "ssd" };

    public Type ServerType { get; } = typeof(ShadowsocksServer);

    internal static string DecodePluginPath(string path) =>
        path.Replace("\\=", "=").Replace("\\,", ",").Replace("\\\\", "\\");

    internal static string EncodePluginPath(string path) =>
        path.Replace("\\", "\\\\").Replace("=", "\\=").Replace(",", "\\,");

    internal static bool IsSupportedCipher(string? method) =>
        method != null && Constants.SsCiphers.Contains(method, StringComparer.OrdinalIgnoreCase);

    internal static string NormalizeCipherName(string? method) =>
        method?.Trim().ToLowerInvariant() switch
        {
            "plain" => "none",
            "chacha20-poly1305" => "chacha20-ietf-poly1305",
            "xchacha20-poly1305" => "xchacha20-ietf-poly1305",
            var value => value ?? string.Empty
        };

    public string GetShareLink(Server s)
    {
        if (s is not ShadowsocksServer item)
        {
            return string.Empty;
        }
        var remark = string.Empty;
        if (item.Remarks.IsNotEmpty())
        {
            remark = "#" + Utils.Utils.UrlEncode(item.Remarks);
        }
        var pw = Utils.Utils.Base64Encode($"{item.ProtoExtra.SsMethod}:{item.Password}", true);

        // plugin
        var plugin = string.Empty;
        var pluginArgs = string.Empty;

        if (item.ProtoExtra.SsPlugin.IsNotEmpty())
        {
            plugin = item.ProtoExtra.SsPlugin;
            pluginArgs = item.ProtoExtra.SsPluginOptions ?? string.Empty;
        }
        else if (item.Network == nameof(ETransport.tcp) && item.HeaderType == Constants.TcpHeaderHttp)
        {
            plugin = "obfs-local";
            pluginArgs = $"obfs=http;obfs-host={item.RequestHost};";
        }
        else
        {
            if (item.Network == nameof(ETransport.ws))
            {
                pluginArgs += "mode=websocket;";
                pluginArgs += $"host={item.RequestHost};";
                // https://github.com/shadowsocks/v2ray-plugin/blob/e9af1cdd2549d528deb20a4ab8d61c5fbe51f306/args.go#L172
                // Equal signs and commas [and backslashes] must be escaped with a backslash.
                var path = EncodePluginPath(item.Path);
                pluginArgs += $"path={path};";
            }
            else if (item.Network == nameof(ETransport.quic))
            {
                pluginArgs += "mode=quic;";
            }
            if (item.StreamSecurity == Constants.StreamSecurity)
            {
                pluginArgs += "tls;";
                var certs = CertPemManager.ParsePemChain(item.Cert);
                if (certs.Count > 0)
                {
                    var cert = certs.First();
                    const string beginMarker = "-----BEGIN CERTIFICATE-----\n";
                    const string endMarker = "\n-----END CERTIFICATE-----";

                    var base64Content = cert.Replace(beginMarker, "").Replace(endMarker, "").Trim();

                    base64Content = base64Content.Replace("=", "\\=");

                    pluginArgs += $"certRaw={base64Content};";
                }
            }
            if (pluginArgs.Length > 0)
            {
                plugin = "v2ray-plugin";
                pluginArgs += "mux=0;";
            }
        }

        var dicQuery = new Dictionary<string, string>();
        if (plugin.IsNotEmpty())
        {
            var pluginStr = pluginArgs.IsNotEmpty() ? plugin + ";" + pluginArgs : plugin;
            if (pluginStr.EndsWith(';'))
            {
                pluginStr = pluginStr[..^1];
            }
            dicQuery["plugin"] = Utils.Utils.UrlEncode(pluginStr);
        }
        if (item.ProtoExtra.Uot == true)
        {
            dicQuery["uot"] = "1";
        }
        if (item.AllowInsecure is { } allowInsecure && (plugin.IsNotEmpty() || item.StreamSecurity == Constants.StreamSecurity))
        {
            dicQuery["allowInsecure"] = allowInsecure ? "1" : "0";
        }

        return ToUri(EConfigType.Shadowsocks, item.Address, item.Port, pw, dicQuery, remark);
    }

    public IEnumerable<Server> ParseUri(string str)
    {
        if (str.StartsWith("ssd://", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveSsd(str);
        }

        var item = ResolveSSLegacy(str) ?? ResolveSip002(str);
        if (item == null)
        {
            return [];
        }

        var valid = item is ShadowTLSServer
            ? new ShadowTLSUtil().CheckServer(item)
            : CheckServer(item);
        return valid ? [item] : [];
    }

    public bool CheckServer(Server s)
    {
        if (s is not ShadowsocksServer server || s.Address.IsNullOrEmpty() || !ServerValidator.IsValidPort(s.Port))
            return false;

        if (!IsSupportedCipher(server.ProtoExtra.SsMethod))
            return false;

        return ServerValidator.IsValidShadowsocksPassword(server.ProtoExtra.SsMethod, server.Password);
    }

    private static readonly Regex UrlFinder = new(@"^ss://(?<base64>[A-Za-z0-9+/=_-]+)(?:\?(?<query>[^#]*))?(?:#(?<tag>.*))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DetailsParser = new(@"^((?<method>.+?):(?<password>.*)@(?<hostname>.+?):(?<port>\d+?))$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal IEnumerable<Server> ResolveSsd(string str, NodeImportIssues? issues = null, int line = 0)
    {
        var jsonText = Utils.Utils.Base64Decode(str["ssd://".Length..]);
        if (string.IsNullOrWhiteSpace(jsonText))
            return [];

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonText);
        }
        catch (JsonException)
        {
            return [];
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("servers", out var serversNode) || serversNode.ValueKind != JsonValueKind.Array)
                return [];

            var airport = ReadString(root, "airport");
            var defaultPort = ReadInt(root, "port");
            var defaultMethod = ReadString(root, "encryption");
            var defaultPassword = ReadString(root, "password");
            var defaultPlugin = ReadString(root, "plugin");
            var defaultPluginOpts = ReadString(root, "plugin_options");

            var results = new List<Server>();
            var index = 0;
            foreach (var entry in serversNode.EnumerateArray())
            {
                index++;
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    issues?.Record($"SSD line {line}, server", index, TypeName, new SubscriptionParseException(
                        SubscriptionIssueKind.InvalidFormat, "servers", "Expected a server object."));
                    continue;
                }

                var item = new ShadowsocksServer
                {
                    Address = ReadString(entry, "server").Trim('[', ']'),
                    Port = ReadInt(entry, "port") is > 0 and var p ? p : defaultPort,
                    Password = ReadString(entry, "password") is { Length: > 0 } pw ? pw : defaultPassword,
                    Remarks = ReadString(entry, "remarks") is { Length: > 0 } r ? r : airport
                };
                item.ProtoExtra.SsMethod = ReadString(entry, "encryption") is { Length: > 0 } m ? m : defaultMethod;

                var plugin = ReadString(entry, "plugin") is { Length: > 0 } ep ? ep : defaultPlugin;
                var pluginOpts = ReadString(entry, "plugin_options") is { Length: > 0 } epo ? epo : defaultPluginOpts;
                try
                {
                    ApplyPlugin(item, plugin, pluginOpts);
                }
                catch (SubscriptionParseException error)
                {
                    issues?.Record($"SSD line {line}, server", index, TypeName, error);
                    continue;
                }

                if (CheckServer(item))
                    results.Add(item);
                else
                    issues?.Record($"SSD line {line}, server", index, TypeName, new SubscriptionParseException(
                        SubscriptionIssueKind.InvalidValue, "servers", ServerValidator.Validate(item) ?? "Invalid Shadowsocks node."));
            }
            return results;
        }

        static string ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? string.Empty : string.Empty;

        static int ReadInt(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var prop))
                return 0;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val))
                return val;
            if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out val))
                return val;
            return 0;
        }
    }

    private static Server? ResolveSSLegacy(string result)
    {
        var match = UrlFinder.Match(result);
        if (!match.Success)
        {
            return null;
        }

        ShadowsocksServer item = new();
        var base64 = match.Groups["base64"].Value.TrimEnd('/');
        var tag = match.Groups["tag"].Value;
        if (tag.IsNotEmpty())
        {
            item.Remarks = Utils.Utils.UrlDecode(tag);
        }
        Match details;
        try
        {
            details = DetailsParser.Match(Utils.Utils.Base64Decode(base64));
        }
        catch (FormatException)
        {
            return null;
        }
        if (!details.Success)
        {
            return null;
        }
        item.ProtoExtra.SsMethod = details.Groups["method"].Value;
        item.Password = details.Groups["password"].Value;
        item.Address = details.Groups["hostname"].Value.Trim('[', ']');
        item.Port = details.Groups["port"].Value.ToInt();
        return ApplyQuery(item, match.Groups["query"].Value);
    }

    private static Server? ResolveSip002(string result)
    {
        var parsedUrl = Utils.Utils.TryUri(result);
        if (parsedUrl == null || parsedUrl.IdnHost.IsNullOrEmpty() || !ServerValidator.IsValidPort(parsedUrl.Port))
        {
            return null;
        }

        ShadowsocksServer item = new()
        {
            Remarks = parsedUrl.GetComponents(UriComponents.Fragment, UriFormat.Unescaped),
            Address = parsedUrl.IdnHost,
            Port = parsedUrl.Port,
        };
        if (parsedUrl.UserInfo.Contains(':'))
        {
            var (method, password, _) = SplitUserInfo(parsedUrl.UserInfo);
            item.ProtoExtra.SsMethod = method;
            item.Password = password;
        }
        else
        {
            var decodedUserInfo = Utils.Utils.UrlDecode(parsedUrl.UserInfo);
            var userInfo = decodedUserInfo.Contains(':')
                ? decodedUserInfo
                : Utils.Utils.Base64Decode(decodedUserInfo);
            var userInfoParts = userInfo.Split([':'], 2);
            if (userInfoParts.Length != 2)
            {
                return null;
            }
            item.ProtoExtra.SsMethod = userInfoParts[0];
            item.Password = userInfoParts[1];
        }

        return ApplyQuery(item, parsedUrl.Query);
    }

    private static Server? ApplyQuery(ShadowsocksServer item, string query)
    {
        var queryParameters = Utils.Utils.ParseQueryString(query);
        var separate = QueryAlias(queryParameters, "plugin-opts", "plugin_opts", "pluginOpts", "plugin_options").TrimEnd(';');
        var plugin = queryParameters["plugin"];
        if (separate.Length > 0)
        {
            var parts = (plugin ?? "").Split(';', 2);
            if (string.IsNullOrWhiteSpace(parts[0]) || parts.Length == 2 &&
                parts[1].TrimEnd(';') is { Length: > 0 } inline && inline != separate)
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "plugin-opts", "Missing plugin or conflicting plugin options.");
            plugin = parts[0] + ";" + separate;
        }
        if (plugin is { Length: > 0 })
        {
            var (isShadowTls, pluginOpts) = ShadowTLSUtil.ParsePluginOptions(plugin);
            if (isShadowTls)
            {
                var shadowTls = ShadowTLSUtil.CreateFromShadowsocks(
                    item.Address,
                    item.Port,
                    item.Remarks,
                    item.ProtoExtra.SsMethod ?? string.Empty,
                    item.Password,
                    pluginOpts,
                    queryParameters);
                return shadowTls != null && new ShadowTLSUtil().CheckServer(shadowTls) ? shadowTls : null;
            }
            var pluginParts = plugin.Split(';', 2);
            if (string.IsNullOrWhiteSpace(pluginParts[0]))
                return null;
            ApplyPlugin(item, pluginParts[0], pluginParts.Length == 2 ? pluginParts[1].TrimEnd(';') : string.Empty);
        }
        var uot = GetFirstQueryValue(queryParameters, "uot", "udp-over-tcp", "udp_over_tcp");
        if (uot is "1" or "2" || uot.Equals("true", StringComparison.OrdinalIgnoreCase))
            item.ProtoExtra.Uot = true;
        else if (uot is "0" || uot.Equals("false", StringComparison.OrdinalIgnoreCase))
            item.ProtoExtra.Uot = false;

        item.AllowInsecure = ParseAllowInsecure(queryParameters);
        return item;
    }

    internal static void ApplyPlugin(ShadowsocksServer item, string? pluginName, string? options)
    {
        if (pluginName.IsNullOrEmpty())
            return;

        // "simple-obfs" and "obfs" alias to "obfs-local".
        if (pluginName is "simple-obfs" or "obfs")
        {
            pluginName = "obfs-local";
        }

        var pluginParts = (options ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pluginName == "obfs-local")
        {
            var obfs = new Dictionary<string, string>();
            foreach (var part in pluginParts)
            {
                var pair = part.Split('=', 2, StringSplitOptions.TrimEntries);
                var key = pair[0] switch
                {
                    "mode" or "obfs" => "obfs",
                    "host" or "obfs-host" => "obfs-host",
                    _ => throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "plugin-opts",
                        "Cannot preserve this obfs-local option.")
                };
                if (pair.Length != 2 || pair[1].Length == 0 ||
                    key == "obfs" && pair[1] is not ("http" or "tls") ||
                    obfs.TryGetValue(key, out var previous) && previous != pair[1])
                    throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, $"plugin-opts.{key}",
                        "Invalid or conflicting obfs-local setting.");
                obfs[key] = pair[1];
            }
            pluginParts = obfs.Select(option => $"{option.Key}={option.Value}").ToArray();
            if (obfs.GetValueOrDefault("obfs", "http") == "http" && obfs.TryGetValue("obfs-host", out var host))
            {
                item.Network = Constants.DefaultNetwork;
                item.HeaderType = Constants.TcpHeaderHttp;
                item.RequestHost = host;
            }
        }
        else if (pluginName == "v2ray-plugin")
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < pluginParts.Length; i++)
            {
                var pair = pluginParts[i].Split('=', 2);
                if (!seen.Add(pair[0]))
                    throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "plugin-opts", "Duplicate plugin setting.");
                switch (pair[0])
                {
                    case "tls":
                        // Some implementations enable TLS by presence, even for tls=0.
                        if (pair.Length > 1 && ParseBoolFlag(pair[1]) != true)
                            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "plugin-opts.tls", "Ambiguous TLS flag.");
                        pluginParts[i] = "tls";
                        break;
                    case "mux" when pair.Length == 1 || ParseBoolFlag(pair[1]) == true:
                        pluginParts[i] = "mux=1";
                        break;
                    case "mux" when ParseBoolFlag(pair[1]) == false:
                        pluginParts[i] = "mux=0";
                        break;
                    case "mux" when ulong.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out _):
                        break;
                    case "mux":
                        throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "plugin-opts.mux",
                            "Expected a boolean or a non-negative mux concurrency.");
                    case "mode" or "host" or "path" or "certRaw" when pair.Length == 2:
                        break;
                    default:
                        throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "plugin-opts",
                            "Cannot preserve the v2ray-plugin option or external certificate.");
                }
            }
        }
        item.ProtoExtra.SsPlugin = pluginName;
        item.ProtoExtra.SsPluginOptions = string.Join(';', pluginParts);
        if (pluginName == "v2ray-plugin")
        {
            var mode = pluginParts.FirstOrDefault(t => t.StartsWith("mode="), "mode=websocket");
            var host = pluginParts.FirstOrDefault(t => t.StartsWith("host="));
            var path = pluginParts.FirstOrDefault(t => t.StartsWith("path="));
            var hasTls = pluginParts.Any(t => t == "tls");
            var certRaw = pluginParts.FirstOrDefault(t => t.StartsWith("certRaw="));

            var modeValue = mode.StartsWith("mode=") ? mode["mode=".Length..] : mode;
            if (modeValue == "websocket")
            {
                item.Network = nameof(ETransport.ws);
                if (host.IsNotEmpty())
                {
                    item.RequestHost = host["host=".Length..];
                    item.Sni = item.RequestHost;
                }
                if (path.IsNotEmpty())
                {
                    item.Path = DecodePluginPath(path["path=".Length..]);
                }
            }
            else if (modeValue == "quic")
            {
                item.Network = nameof(ETransport.quic);
            }

            if (hasTls)
            {
                item.StreamSecurity = Constants.StreamSecurity;

                if (certRaw.IsNotEmpty())
                {
                    var certBase64 = certRaw["certRaw=".Length..].Replace("\\=", "=");
                    const string beginMarker = "-----BEGIN CERTIFICATE-----\n";
                    const string endMarker = "\n-----END CERTIFICATE-----";
                    item.Cert = beginMarker + certBase64 + endMarker;
                }
            }
        }
    }
}
