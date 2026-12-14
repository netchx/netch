using System.Collections.Specialized;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Netch.Models;
using Netch.Servers;

namespace Netch.Utils;

internal static class WireGuardConfig
{
    internal static List<Server>? TryParse(string text, NodeImportIssues issues)
    {
        if (!text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase))
            return null;

        var options = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
        var section = "";
        var lineNumber = 0;
        try
        {
            foreach (var raw in text.GetLines(removeEmptyLines: false))
            {
                lineNumber++;
                var line = raw.Split('#', 2)[0].Trim();
                if (line.Length == 0 || line.StartsWith(';'))
                    continue;
                if (section.Length == 0)
                {
                    if (!line.Equals("[Interface]", StringComparison.OrdinalIgnoreCase))
                        return null;
                    section = "interface";
                    continue;
                }
                if (line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase) && section == "interface")
                {
                    section = "peer";
                    continue;
                }
                if (line.StartsWith('['))
                    throw Unsupported("section", "Only one WireGuard interface and one peer are supported.");

                var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2)
                    throw Invalid("line", "Expected a WireGuard assignment.");
                var key = OptionName(parts[0]);
                var value = parts[1];
                if (section == "interface")
                {
                    if (key == "listenport" && value == "0" || key == "saveconfig" && value.Equals("false", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (key is not ("address" or "privatekey" or "dns" or "mtu" or "reserved" or "name") &&
                        !AmneziaWGUtil.IsAwgField(key))
                        throw Unsupported("interface", "Unsupported WireGuard interface option.");
                }
                else if (key is not ("endpoint" or "publickey" or "presharedkey" or "allowedips" or "keepalive" or "reserved"))
                    throw Unsupported("peer", "Unsupported WireGuard peer option.");
                AddOption(options, key, value);
            }

            if (section.Length == 0)
                return null;
            foreach (var required in new[] { "address", "privatekey", "publickey", "endpoint", "allowedips" })
                if (string.IsNullOrWhiteSpace(options[required]))
                    throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, required, "Missing required WireGuard field.");
            var endpoint = options["endpoint"];
            if (endpoint.IndexOfAny(['/', '\\', '@', '?', '#']) >= 0 ||
                !Uri.TryCreate("wg://" + endpoint, UriKind.Absolute, out var uri) ||
                string.IsNullOrEmpty(uri.IdnHost) || !ServerValidator.IsValidPort(uri.Port))
                throw Invalid("endpoint", "Expected a WireGuard host and port.");
            var server = CreateServer(uri, options, false) ?? throw Invalid("amnezia-wg-option", "Invalid AmneziaWG parameters.");
            server.Remarks = options["name"] ?? uri.IdnHost;
            issues.ValidateFields(server, "WireGuard configuration", 1);
            return [server];
        }
        catch (FormatException e)
        {
            issues.Record("WireGuard configuration line", lineNumber, "WireGuard", e);
            return [];
        }
    }

    internal static string OptionName(string raw)
    {
        var key = raw.Trim().ToLowerInvariant().Replace('_', '-');
        return key.Replace("-", "") switch
        {
            "privatekey" or "secret" => "privatekey",
            "publickey" or "peerpublickey" or "pbk" or "pub" or "peerpub" or "peerpk" => "publickey",
            "presharedkey" or "psk" or "psi" => "presharedkey",
            "ip" or "localaddress" => "address",
            "allowedips" => "allowedips",
            "remotednsresolve" => "remote-dns-resolve",
            "keepalive" or "persistentkeepalive" or "persistentkeepaliveinterval" => "keepalive",
            "finalmask" or "fm" => "fm",
            "headerprotectionkey" or "hpk" => "header-protection-key",
            "contentpaddingaddition" => "content-padding-addition",
            "rekeyaftertime" => "rekey-after-time",
            "rekeytimeout" => "rekey-timeout",
            "rejectaftertime" => "reject-after-time",
            "keepalivetimeout" => "keepalive-timeout",
            "maxhandshakeattempts" => "max-handshake-attempts",
            "randomtrailers" => "random-trailers",
            "disablecookies" => "disable-cookies",
            "awgversion" => "version",
            _ => key
        };
    }

    internal static void AddOption(NameValueCollection options, string key, string value)
    {
        if (key == "fm" && !string.IsNullOrWhiteSpace(value))
            throw Unsupported("fm", "WireGuard final masks cannot be preserved.");
        if (key == "allowedips" && string.IsNullOrWhiteSpace(value))
            throw Invalid("allowedips", "An explicit WireGuard route list cannot be empty.");
        if (key == "remote-dns-resolve")
            value = value.Trim().ToLowerInvariant() switch
            {
                "1" or "true" => "1",
                "0" or "false" => "0",
                _ => throw Invalid(key, "Expected a boolean for WireGuard remote DNS resolution.")
            };
        if (key is "privatekey" or "publickey" or "presharedkey")
        {
            value = value.Trim().Replace('-', '+').Replace('_', '/');
            if (value.Length == 43)
                value += "=";
        }
        if (key is "address" or "dns" or "allowedips")
        {
            options.Add(key, value);
            return;
        }
        if (options[key] is { } previous && value != previous)
            throw Invalid("option", "Conflicting WireGuard values or aliases.");
        options[key] = value;
    }

    internal static WireGuardServer? CreateServer(Uri uri, NameValueCollection options, bool amnezia)
    {
        WireGuardServer item = amnezia || AmneziaWGUtil.HasAwgQueryParams(options) ? new AmneziaWGServer() : new WireGuardServer();
        item.Address = uri.IdnHost;
        item.Port = uri.Port;
        item.Password = options["privatekey"];
        var extra = item.ProtoExtra;
        extra.WgPublicKey = options["publickey"];
        extra.WgPresharedKey = options["presharedkey"];
        extra.WgInterfaceAddress = options["address"];
        extra.WgAllowedIPs = options["allowedips"];
        // In a share link or a native configuration, DNS alone enables remote resolution.
        var remoteDns = options["remote-dns-resolve"];
        extra.WgDns = remoteDns == "0" ? null : options["dns"];
        if (remoteDns == "1" && string.IsNullOrWhiteSpace(extra.WgDns))
            throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, "dns",
                "Remote WireGuard resolution requires a DNS server.");
        if (!ServerValidator.TryNormalizeWireGuardReserved(options["reserved"], out var reserved))
            throw Invalid("reserved", "Expected three WireGuard reserved bytes.");
        extra.WgReserved = reserved;
        extra.WgMtu = options["mtu"] is { Length: > 0 } mtu ? ParseNumber("mtu", mtu) : 1280;
        if (options["keepalive"] is { } keepalive)
            extra.WgPersistentKeepalive = keepalive.Equals("off", StringComparison.OrdinalIgnoreCase) ? 0 : ParseNumber("keepalive", keepalive);
        if (item is AmneziaWGServer awg)
        {
            if (!AmneziaWGUtil.TryPopulateAwgQuery(options, awg))
                return null;
            ResolveAwgVersion(extra);
        }
        return item;
    }

    internal static void ResolveAwgVersion(ProtocolExtraItem extra)
    {
        if (!ServerEditorHelper.HasAwgV3Options(extra))
            return;
        if (extra.AwgVersion is 1 or 2)
            throw Invalid("version", "AmneziaWG v3 parameters require version 3.");
        extra.AwgVersion = 3;
    }

    internal static string InterfacePrefix(string input)
    {
        var value = input.Trim();
        return IPAddress.TryParse(value, out var address)
            ? $"{address}/{(address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)}"
            : value;
    }

    internal static string[]? AllowedIPs(string? text)
    {
        if (text == null)
            return null;
        var prefixes = text.Split(',', StringSplitOptions.TrimEntries);
        for (var i = 0; i < prefixes.Length; i++)
        {
            var value = prefixes[i];
            var ip = value.Split('/', 2)[0];
            if (!IPAddress.TryParse(ip, out var address) || ip.Contains('%') ||
                address.AddressFamily == AddressFamily.InterNetwork && ip != address.ToString())
                throw Invalid("allowed-ips", "Invalid WireGuard allowed IPs.");
            if (!value.Contains('/'))
                value += address.AddressFamily == AddressFamily.InterNetwork ? "/32" : "/128";
            if (!IPNetwork.TryParse(value, out var network))
                throw Invalid("allowed-ips", "Invalid WireGuard allowed IPs.");
            prefixes[i] = network.ToString();
        }
        return prefixes;
    }

    private static int ParseNumber(string key, string text) =>
        ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw Invalid(key, "Expected a WireGuard integer from 0 to 65535.");

    private static SubscriptionParseException Invalid(string field, string details) =>
        new(SubscriptionIssueKind.InvalidValue, field, details);

    private static SubscriptionParseException Unsupported(string field, string details) =>
        new(SubscriptionIssueKind.UnsupportedOption, field, details);
}
