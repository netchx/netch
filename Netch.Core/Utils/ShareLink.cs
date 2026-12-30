using System.Text;
using System.Text.Json;
using Netch.Enums;
using Netch.Interfaces;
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

    public static List<Server> ParseCandidates(string text, NodeImportIssues issues) =>
        ParseCandidates(text, issues, null);

    internal static List<Server> ParseCandidates(string text, NodeImportIssues issues, SubscriptionMetadata? metadata) =>
        SubscriptionDocument.Read(text, issues, metadata, out _);

    public static (List<Server> Nodes, string Group) ParseImportCandidates(string text, NodeImportIssues issues, string? filePath = null)
    {
        var nodes = SubscriptionDocument.Read(text, issues, null, out var isClashYaml);
        var group = nodes.Count == 0 ? Constants.DefaultGroup : NodeGroupHelper.ResolveImportGroupName(text, filePath, isClashYaml);
        return (nodes, group);
    }

    internal static void ReadUri(string text, List<Server> nodes, NodeImportIssues issues,
        Dictionary<string, IServerUtil?> schemes, int line, bool subscription)
    {
        var protocol = "unknown";
        var skippedBefore = issues.Skipped;
        var countBefore = nodes.Count;
        try
        {
            var parsed = ParseUri(UnescapeQuerySeparators(text), issues, schemes, line, subscription, ref protocol);
            foreach (var node in parsed ?? [])
            {
                if (node == null) continue;
                try
                {
                    if (!node.Remarks.IsNullOrWhiteSpace())
                        node.Remarks = RemoveEmoji(node.Remarks);
                    issues.ValidateFields(node, "URI line", line);
                    nodes.Add(node);
                }
                catch (Exception e)
                {
                    issues.Record("URI line", line, node.ConfigType.ToString(), e);
                }
            }
            if (nodes.Count == countBefore && issues.Skipped == skippedBefore)
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "node", "Protocol parser returned no valid endpoint.");
        }
        catch (Exception e)
        {
            issues.Record("URI line", line, protocol, e);
        }
    }

    private static IEnumerable<Server>? ParseUri(string text, NodeImportIssues issues,
        Dictionary<string, IServerUtil?> schemes, int line, bool subscription, ref string protocol)
    {
        if (text.StartsWith("Netch://", StringComparison.OrdinalIgnoreCase))
        {
            protocol = "Netch";
            return [ParseNetchUri(text)];
        }

        var telegram = text.StartsWith("tg://socks?", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("https://t.me/socks?", StringComparison.OrdinalIgnoreCase);
        IServerUtil? util;
        if (telegram)
            util = ServerHelper.GetUtilByTypeName(nameof(EConfigType.SOCKS));
        else
        {
            var scheme = GetUriScheme(text);
            if (!schemes.TryGetValue(scheme, out util))
                schemes[scheme] = util = ServerHelper.GetUtilByUriScheme(scheme);
        }
        if (util == null)
            throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedProtocol, "scheme", "Unknown URI scheme.");
        protocol = util.TypeName;
        return util switch
        {
            ShadowsocksUtil ss when text.StartsWith("ssd://", StringComparison.OrdinalIgnoreCase) =>
                ss.ResolveSsd(text, issues, line),
            MieruUtil mieru => mieru.ParseNodes(text, issues, line),
            HttpUtil => HttpUtil.ParseUri(text, subscription),
            _ => util.ParseUri(text)
        };
    }

    // Only HTML query separators are escaped here. Protocol readers decode each value once.
    private static string UnescapeQuerySeparators(string text)
    {
        var start = text.IndexOf('?');
        if (start < 0 || !text.Contains("&amp;", StringComparison.OrdinalIgnoreCase)) return text;
        var end = text.IndexOf('#');
        if (end < 0) end = text.Length;
        return start >= end ? text : text[..start] + text[start..end].Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase) + text[end..];
    }

    internal static bool StartsWithScheme(string text)
    {
        var end = text.IndexOf("://", StringComparison.Ordinal);
        return end > 0 && Uri.CheckSchemeName(text[..end]);
    }

    public static string GetUriScheme(string text)
    {
        var endIndex = text.IndexOf("://", StringComparison.Ordinal);
        if (endIndex == -1)
            throw new UriFormatException("Text is not a URI");

        return text.Substring(0, endIndex);
    }

    // Share links use numeric protocol IDs and compact JSON, unlike settings.json.
    private static readonly NodeJson LinkJson = CreateLinkJson();

    private static NodeJson CreateLinkJson()
    {
        var options = Global.NewCustomJsonSerializerOptions();
        options.WriteIndented = false;
        options.Converters.Add(new ServerConverterWithTypeDiscriminator());
        return new NodeJson(options);
    }

    private static Server ParseNetchUri(string text)
    {
        var server = JsonSerializer.Deserialize(URLSafeBase64Decode(text["Netch://".Length..]), LinkJson.Server);
        if (server is ExternalCliServer)
            throw new FormatException(i18N.Translate("External CLI nodes cannot be imported from share links."));
        if (server == null || server.Address.IsNullOrWhiteSpace() || server.Port is < 1 or > ushort.MaxValue)
            throw new FormatException("The Netch link must contain an address and a valid port.");
        // Scene IDs belong to the local settings file, including for older links that still include one.
        server.Id = Guid.NewGuid().ToString("N");
        server.ProtoExtra.CustomCoreId = null;
        return server;
    }

    public static string GetNetchLink(Server s)
    {
        if (s.ConfigType == EConfigType.ExternalCli)
            throw new NotSupportedException(i18N.Translate("External CLI nodes cannot be shared as links."));
        if (!ServerValidator.IsValidPemChain(s.Cert))
            throw new NotSupportedException(i18N.Translate("Invalid PEM certificate."));

        var clone = (Server)s.Clone();
        if (clone is NaiveServer)
            NaiveUtil.ClearLegacyTlsOverrides(clone);
        clone.Id = null;
        clone.ProtoExtra = clone.ProtoExtra with { CustomCoreId = null };
        return "Netch://" + URLSafeBase64Encode(JsonSerializer.Serialize(clone, LinkJson.Server));
    }

    #region Utils

    /// <summary>
    ///     URL 传输安全的 Base64 解码
    /// </summary>
    /// <param name="text">需要解码的字符串</param>
    /// <returns>解码后的字符串</returns>
    public static string URLSafeBase64Decode(string text) => Encoding.UTF8.GetString(DecodeBase64Bytes(text));

    internal static byte[] DecodeBase64Bytes(string text)
    {
        var clean = string.Concat(text.Where(c => !char.IsWhiteSpace(c)))
            .Replace('-', '+')
            .Replace('_', '/');
        return Convert.FromBase64String(clean.PadRight(clean.Length + (4 - clean.Length % 4) % 4, '='));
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
