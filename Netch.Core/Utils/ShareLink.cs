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

    public static List<Server> ParseCandidates(string text, NodeImportIssues issues) =>
        ParseCandidates(text, issues, null);

    internal static List<Server> ParseCandidates(string text, NodeImportIssues issues, SubscriptionMetadata? metadata)
    {
        text = UnwrapDocument(text, metadata);
        var content = WithoutPreamble(text);
        if (content.Length == 0 || content.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
            content.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
        {
            issues.DocumentError(content.Length == 0 ? "No nodes found." : "Unsupported subscription format.");
            return [];
        }

        if (WireGuardConfig.TryParse(content, issues) is { } wireGuard)
            return wireGuard;

        var labeledLinks = false;
        if (content[0] is '{' or '[')
        {
            try
            {
                using var document = JsonDocument.Parse(content, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("proxies", out _) && !root.TryGetProperty("proxy-providers", out _))
                {
                    var servers = Sip008Parser.TryParse(root, issues) ?? JsonProxyList.TryParse(root, issues);
                    if (servers != null) return servers;
                    issues.DocumentError("Unsupported subscription format.");
                    return [];
                }
            }
            catch (JsonException e)
            {
                // Flow-style YAML and labeled link lists can also start with a brace.
                labeledLinks = HasLinkListHeading(content);
                if (!labeledLinks && !content.Contains("proxies", StringComparison.Ordinal) &&
                    !content.Contains("proxy-providers", StringComparison.Ordinal))
                {
                    issues.DocumentError("Invalid JSON.", e.LineNumber + 1);
                    return [];
                }
            }
            catch (InvalidOperationException)
            {
                // Invalid escaped UTF-16 in a document key or version can fail on access.
                issues.DocumentError("Invalid JSON.");
                return [];
            }
        }

        // Keep the first YAML key at the same indentation as subsequent top-level keys.
        var start = text.Length - content.Length;
        while (start > 0 && text[start - 1] is ' ' or '\t') start--;
        if (!labeledLinks && ClashProxyList.TryParse(text[start..], issues) is { } clashServers)
            return clashServers;

        var list = new List<Server>();
        var lineNumber = 0;
        foreach (var line in text.GetLines(removeEmptyLines: false))
        {
            lineNumber++;
            var trimmed = line.Trim().TrimStart('\uFEFF');
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (!trimmed.Contains("://", StringComparison.Ordinal) && TryDecodeLinks(trimmed) is { } decoded)
            {
                foreach (var link in decoded.GetLines())
                    ParseLinks(link.Trim(), lineNumber);
            }
            else
                ParseLinks(trimmed, lineNumber);
        }
        return list;

        void ParseLinks(string value, int lineNumber)
        {
            if (value.StartsWith('#') || value.StartsWith("//", StringComparison.Ordinal)) return;
            // Split even unsupported schemes so their credentials never become another node's remark or path.
            var offset = 0;
            var delimiter = value.IndexOf("://", StringComparison.Ordinal);
            while (delimiter >= 0 && (delimiter = value.IndexOf("://", delimiter + 3, StringComparison.Ordinal)) >= 0)
            {
                var split = delimiter;
                while (split > offset && !char.IsWhiteSpace(value[split - 1])) split--;
                if (split <= offset || !Uri.CheckSchemeName(value[split..delimiter])) continue;
                ParseLine(value[offset..split].TrimEnd(), lineNumber, true);
                offset = split;
            }
            ParseLine(value[offset..], lineNumber, offset > 0);
        }

        void ParseLine(string trimmed, int lineNumber, bool multiple)
        {
            // Undo only HTML query separators, never URL-decode nested values or credentials twice.
            var query = trimmed.IndexOf('?');
            var fragment = trimmed.IndexOf('#');
            if (query >= 0 && (fragment < 0 || query < fragment) && trimmed.Contains("&amp;", StringComparison.OrdinalIgnoreCase))
            {
                var end = fragment < 0 ? trimmed.Length : fragment;
                trimmed = trimmed[..query] + trimmed[query..end].Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase) + trimmed[end..];
            }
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
                    parsed = util switch
                    {
                        ShadowsocksUtil ss when trimmed.StartsWith("ssd://", StringComparison.OrdinalIgnoreCase) =>
                            ss.ResolveSsd(trimmed, issues, lineNumber),
                        HttpUtil => HttpUtil.ParseUri(trimmed, subscription: metadata != null || multiple),
                        _ => util.ParseUri(trimmed)
                    };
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
    }

    private static string WithoutPreamble(string text)
    {
        var span = text.AsSpan().TrimStart();
        while (span.StartsWith("#") || span.StartsWith("//"))
        {
            var end = span.IndexOfAny('\r', '\n');
            if (end < 0) return string.Empty;
            span = span[(end + 1)..].TrimStart();
        }
        return text[(text.Length - span.Length)..];
    }

    internal static bool StartsWithScheme(string text)
    {
        var end = text.IndexOf("://", StringComparison.Ordinal);
        return end > 0 && Uri.CheckSchemeName(text[..end]);
    }

    private static bool HasLinkListHeading(string content, bool encodedLines = false)
    {
        // A damaged text row may follow a label. Never scan past the start of a
        // structured document looking for a URI that might be embedded in it.
        var hasLabel = false;
        foreach (var raw in content.GetLines())
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (encodedLines)
            {
                try { line = WithoutPreamble(URLSafeBase64Decode(line).TrimStart('\uFEFF')).TrimEnd(); }
                catch (FormatException) { return false; }
                if (line.Length == 0) continue;
            }
            if (IsListLabel(line))
            {
                hasLabel = true;
                continue;
            }
            if (!hasLabel) return false;
            if (StartsWithScheme(line) || !encodedLines && TryDecodeLinks(line) != null) return true;
            if (line.AsSpan().ContainsAny("[]{}\":<>")) return false;
        }
        return false;
    }

    private static bool IsListLabel(ReadOnlySpan<char> line) =>
        line.Length >= 3 && (line[0], line[^1]) is ('[', ']') or ('{', '}') &&
        !line[1..^1].ContainsAny("[]{}\":,");

    private static string? TryDecodeLinks(string line)
    {
        try
        {
            var decoded = URLSafeBase64Decode(line).TrimStart('\uFEFF');
            return StartsWithScheme(WithoutPreamble(decoded)) ? decoded : null;
        }
        catch (FormatException) { return null; }
    }

    internal static string UnwrapDocument(string text, SubscriptionMetadata? metadata = null)
    {
        text = text.TrimStart('\uFEFF');
        metadata?.ReadComments(text);
        var body = WithoutPreamble(text);
        if (body.Length == 0 || body.Contains(':') || body[0] is '[' or '{' or '<') return text;

        try
        {
            var bytes = DecodeBase64Bytes(body);
            var decoded = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            if (body.AsSpan().ContainsAny('\n', '\r') &&
                (!System.Text.Unicode.Utf8.IsValid(bytes) || HasJoinedLink(body, bytes)))
            {
                var content = WithoutPreamble(decoded);
                // Concatenation can corrupt the first bytes after an unpadded Base64 label.
                // Require a full label and a link on separate rows before splitting JSON-like data.
                if (content.Length > 0 && content[0] is '[' or '{')
                {
                    if (HasLinkListHeading(body, encodedLines: true)) return text;
                }
                else if (!content.StartsWith('<') && !ClashProxyList.IsClashYaml(decoded))
                    return text;
            }
            metadata?.ReadComments(decoded);
            return decoded;
        }
        catch (FormatException) { return text; }
    }

    private static bool HasJoinedLink(string body, byte[] decoded)
    {
        // An invalid row can still be legal Base64 and join the next URI to a remark.
        // A folded document can also wrap at a URI, but its decoded newline is intact.
        var offset = 0;
        foreach (var line in body.GetLines())
        {
            if (offset > 0 && TryDecodeLinks(line) is { } links)
            {
                if (offset % 4 != 0) return true;
                var before = decoded.AsSpan(0, offset / 4 * 3);
                var start = before.LastIndexOfAny((byte)'\n', (byte)'\r') + 1;
                var prefix = Encoding.UTF8.GetString(before[start..]).TrimStart('\uFEFF').TrimStart();
                if (prefix.Length > 0)
                {
                    // A fold inside "vless://" can leave a valid-looking "ss://" suffix.
                    if (prefix.Contains(':')) return true;
                    var scheme = prefix + GetUriScheme(WithoutPreamble(links));
                    if (!scheme.Equals("netch", StringComparison.OrdinalIgnoreCase) &&
                        !scheme.Equals("tg", StringComparison.OrdinalIgnoreCase) &&
                        ServerHelper.GetUtilByUriScheme(scheme) == null)
                        return true;
                }
            }
            offset += line.Count(c => !char.IsWhiteSpace(c));
        }
        return false;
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
    public static string URLSafeBase64Decode(string text) => Encoding.UTF8.GetString(DecodeBase64Bytes(text));

    private static byte[] DecodeBase64Bytes(string text)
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
