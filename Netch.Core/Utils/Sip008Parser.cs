using System.Text.Json;
using Netch.Models;
using Netch.Servers;

namespace Netch.Utils;

internal static class Sip008Parser
{
    internal static List<Server>? TryParse(JsonElement root, NodeImportIssues issues)
    {
        // Bare arrays may mix several formats. JsonProxyList dispatches those one entry at a time.
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("servers", out var array) ||
            root.TryGetProperty("outbounds", out _) || root.TryGetProperty("endpoints", out _) ||
            root.TryGetProperty("type", out _) || root.TryGetProperty("protocol", out _))
            return null;
        if (root.TryGetProperty("version", out var version) &&
            !(version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) && number == 1 ||
              version.ValueKind == JsonValueKind.String && version.ValueEquals("1")))
        {
            issues.DocumentError("Unsupported subscription format.");
            return [];
        }

        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
        {
            issues.DocumentError(array.ValueKind == JsonValueKind.Array ? "No nodes found." : "Invalid JSON.");
            return [];
        }

        var nodes = new List<Server>();
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            index++;
            try
            {
                var node = ReadServer(item);
                issues.ValidateFields(node, "SIP008 server", index);
                nodes.Add(node);
            }
            catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or OverflowException or JsonException)
            {
                issues.Record("SIP008 server", index, "Shadowsocks", e);
            }
        }
        return nodes;
    }

    internal static ShadowsocksServer ReadServer(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || item.TryGetProperty("type", out _) || item.TryGetProperty("protocol", out _))
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidFormat, "servers", "Expected a SIP008 server.");
        if (!item.TryGetProperty("server_port", out var port) || !ushort.TryParse(port.ToString(), out var number) || number == 0)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "server_port", "Invalid SIP008 port.");

        var node = new ShadowsocksServer
        {
            Address = Read(item, "server").Trim().Trim('[', ']'),
            Port = number,
            Password = Read(item, "password"),
            Remarks = Read(item, "remarks"),
            ProtoExtra = { SsMethod = Read(item, "method").Trim().ToLowerInvariant() }
        };
        if (Uri.CheckHostName(node.Address) == UriHostNameType.Unknown)
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "server", "Invalid SIP008 host.");
        var plugin = Read(item, "plugin");
        var options = Read(item, "plugin_opts");
        if (plugin.Length == 0 && options.Length > 0)
            throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, "plugin", "Plugin options require a plugin.");
        ShadowsocksUtil.ApplyPlugin(node, plugin, options);
        return node;
    }

    private static string Read(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var field) || field.ValueKind == JsonValueKind.Null) return "";
        return field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" :
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, key, "Expected a SIP008 string.");
    }
}
