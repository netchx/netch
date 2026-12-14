using System.Text;
using System.Text.Json;
using Netch.Enums;
using Netch.JsonConverter;
using Netch.Models;
using Netch.Servers;

namespace Netch.Utils;

public static class ShareLink
{
    public static string GetShareLink(Server server)
    {
        if (server.ConfigType == EConfigType.ExternalCli)
            throw new NotSupportedException(i18N.Translate("External CLI nodes cannot be shared as links."));

        if (!string.IsNullOrWhiteSpace(server.Cert) && server is not ShadowsocksServer ||
            server.EchEnabled || SubscriptionTransport.RequiresNetchLink(server) ||
            server.CertSha.IsNotEmpty() && server.ConfigType is not (EConfigType.Hysteria2 or EConfigType.AnyTLS
                or EConfigType.VLESS or EConfigType.VMess or EConfigType.Trojan))
            return GetNetchLink(server);

        var link = ServerHelper.GetUtilByTypeName(server.ConfigType.ToString()).GetShareLink(server);
        return string.IsNullOrWhiteSpace(link) ? GetNetchLink(server) : link;
    }

    public static List<Server> ParseText(string text) => ParseText(text, new NodeImportIssues());

    public static List<Server> ParseText(string text, out int skipped)
    {
        var issues = new NodeImportIssues();
        var servers = ParseText(text, issues);
        skipped = issues.Skipped;
        return servers;
    }

    public static List<Server> ParseText(string text, NodeImportIssues issues)
    {
        var nodes = ParseCandidates(text, issues);
        issues.FilterByCore(nodes);
        return nodes;
    }

    public static List<Server> ParseCandidates(string text, NodeImportIssues issues)
    {
        text = text.TrimStart('\uFEFF');
        try
        {
            text = URLSafeBase64Decode(text).TrimStart('\uFEFF');
        }
        catch (FormatException)
        {
            // Plain text or YAML.
        }

        if (ClashProxyList.TryParse(text, issues) is { } clashServers)
            return clashServers;

        var content = text.AsSpan().TrimStart();
        if (content.IsEmpty || content.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
            content.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            content.StartsWith("{") && text.Contains("\"outbounds\"", StringComparison.Ordinal))
        {
            issues.DocumentError(content.IsEmpty ? "No nodes found." : "Unsupported subscription format.");
            return [];
        }

        var list = new List<Server>();
        var lineNumber = 0;
        foreach (var line in text.GetLines(removeEmptyLines: false))
        {
            lineNumber++;
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;

            var protocol = "unknown";
            var skippedBefore = issues.Skipped;
            try
            {
                IEnumerable<Server>? parsed;
                if (trimmed.StartsWith("Netch://", StringComparison.OrdinalIgnoreCase))
                {
                    protocol = "Netch";
                    parsed = [ParseNetchUri(trimmed)];
                }
                else
                {
                    var telegram = trimmed.StartsWith("tg://socks?", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("https://t.me/socks?", StringComparison.OrdinalIgnoreCase);
                    var util = telegram ? ServerHelper.GetUtilByTypeName(nameof(EConfigType.SOCKS))
                        : ServerHelper.GetUtilByUriScheme(GetUriScheme(trimmed));
                    if (util == null)
                        throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedProtocol, "scheme", "Unknown URI scheme.");
                    protocol = util.TypeName;
                    parsed = util is ShadowsocksUtil ss && trimmed.StartsWith("ssd://", StringComparison.OrdinalIgnoreCase)
                        ? ss.ResolveSsd(trimmed, issues, lineNumber)
                        : util.ParseUri(trimmed);
                }

                var found = false;
                foreach (var node in parsed ?? [])
                {
                    if (node == null)
                        continue;
                    found = true;
                    try
                    {
                        if (!node.Remarks.IsNullOrWhiteSpace())
                            node.Remarks = RemoveEmoji(node.Remarks);
                        issues.ValidateFields(node, "URI line", lineNumber);
                        list.Add(node);
                    }
                    catch (Exception e)
                    {
                        issues.Record("URI line", lineNumber, node.ConfigType.ToString(), e);
                    }
                }
                if (!found && issues.Skipped == skippedBefore)
                    throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "node", "Protocol parser returned no valid endpoint.");
            }
            catch (Exception e)
            {
                issues.Record("URI line", lineNumber, protocol, e);
            }
        }

        return list;
    }

    public static string GetUriScheme(string text)
    {
        var endIndex = text.IndexOf("://", StringComparison.Ordinal);
        if (endIndex == -1)
            throw new UriFormatException("Text is not a URI");

        return text.Substring(0, endIndex);
    }

    private static Server ParseNetchUri(string text)
    {
        var server = JsonSerializer.Deserialize<Server>(URLSafeBase64Decode(text["Netch://".Length..]),
            new JsonSerializerOptions
            {
                Converters = { new ServerConverterWithTypeDiscriminator() }
            });
        if (server is ExternalCliServer)
            throw new FormatException(i18N.Translate("External CLI nodes cannot be imported from share links."));
        if (server == null || server.Address.IsNullOrWhiteSpace() || server.Port is < 1 or > ushort.MaxValue)
            throw new FormatException("The Netch link must contain an address and a valid port.");
        server.ProtoExtra.CustomCoreId = null;
        return server;
    }

    public static string GetNetchLink(Server s)
    {
        if (s.ConfigType == EConfigType.ExternalCli)
            throw new NotSupportedException(i18N.Translate("External CLI nodes cannot be shared as links."));

        var clone = (Server)s.Clone();
        clone.ProtoExtra = clone.ProtoExtra with { CustomCoreId = null };
        var jsonSerializerOptions = Global.NewCustomJsonSerializerOptions();
        jsonSerializerOptions.WriteIndented = false;
        return "Netch://" + URLSafeBase64Encode(JsonSerializer.Serialize<object>(clone, jsonSerializerOptions));
    }

    #region Utils

    /// <summary>
    ///     URL 传输安全的 Base64 解码
    /// </summary>
    /// <param name="text">需要解码的字符串</param>
    /// <returns>解码后的字符串</returns>
    public static string URLSafeBase64Decode(string text)
    {
        var clean = string.Concat(text.Where(c => !char.IsWhiteSpace(c)))
            .Replace('-', '+')
            .Replace('_', '/');
        return Encoding.UTF8.GetString(
            Convert.FromBase64String(clean.PadRight(clean.Length + (4 - clean.Length % 4) % 4, '=')));
    }

    /// <summary>
    ///     URL 传输安全的 Base64 加密
    /// </summary>
    /// <param name="text">需要加密的字符串</param>
    /// <returns>加密后的字符串</returns>
    public static string URLSafeBase64Encode(string text)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).Replace("+", "-").Replace("/", "_").Replace("=", "");
    }

    private static string RemoveEmoji(string text)
    {
        byte[] emojiBytes = { 240, 159 };
        var remark = Encoding.UTF8.GetBytes(text);
        var startIndex = 0;
        while (remark.Length > startIndex + 1 && remark[startIndex] == emojiBytes[0] && remark[startIndex + 1] == emojiBytes[1])
            startIndex += 4;

        return Encoding.UTF8.GetString(remark.Skip(startIndex).ToArray()).Trim();
    }

    public static string UnBase64String(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        var bytes = Convert.FromBase64String(value);
        return Encoding.UTF8.GetString(bytes);
    }

    public static string ToBase64String(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        var bytes = Encoding.UTF8.GetBytes(value);
        return Convert.ToBase64String(bytes);
    }

    public static Dictionary<string, string> ParseParam(string paramStr)
    {
        var paramsDict = new Dictionary<string, string>();
        var obfsParams = paramStr.Split('&');
        foreach (var p in obfsParams)
            if (p.IndexOf('=') > 0)
            {
                var index = p.IndexOf('=');
                var key = p.Substring(0, index);
                var val = p.Substring(index + 1);
                paramsDict[key] = val;
            }

        return paramsDict;
    }

    public static IEnumerable<string> GetLines(this string str, bool removeEmptyLines = true)
    {
        using var sr = new StringReader(str);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (removeEmptyLines && string.IsNullOrWhiteSpace(line))
                continue;

            yield return line;
        }
    }

    #endregion
}
