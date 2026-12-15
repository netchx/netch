using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Netch.Interfaces;
using Netch.Models;

namespace Netch.Utils;

/// <summary>Unwrap a subscription, then choose a document reader before scanning for standalone links.</summary>
internal static class SubscriptionDocument
{
    internal static List<Server> Read(string text, NodeImportIssues issues, SubscriptionMetadata? metadata, out bool? isClashYaml)
    {
        isClashYaml = false;
        text = Unwrap(text, metadata);
        var content = WithoutPreamble(text);
        if (content.Length == 0)
        {
            issues.DocumentError("No nodes found.");
            return [];
        }

        if (WireGuardConfig.TryParse(content, issues) is { } wireGuard)
            return wireGuard;

        var labeledLinks = false;
        if (content[0] is '{' or '[' && TryReadJson(content, issues, out labeledLinks) is { } json)
            return json;

        // Preserve the indentation of the first YAML key.
        var start = text.Length - content.Length;
        while (start > 0 && text[start - 1] is ' ' or '\t') start--;
        if (!labeledLinks && ClashProxyList.TryParse(text[start..], issues, out var groupAsClash) is { } clash)
        {
            isClashYaml = groupAsClash;
            // A // preamble is stripped for import but is not a YAML comment for group detection.
            foreach (var line in text.AsSpan(0, start).EnumerateLines())
                if (line.TrimStart().StartsWith("//"))
                    isClashYaml = null;
            return clash;
        }

        // A provider can send real link lists as text/html. Only inspect markup
        // after the structured readers have consumed their own values.
        if (ContainsMarkup(content))
        {
            issues.DocumentError("Unsupported subscription format.");
            return [];
        }
        return ReadLinks(text, issues, metadata != null);
    }

    // Null allows YAML or a labeled list to claim the document. An empty result
    // is final, so links embedded in invalid credentials or routes cannot escape.
    private static List<Server>? TryReadJson(string content, NodeImportIssues issues, out bool labeledLinks)
    {
        labeledLinks = false;
        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                (root.TryGetProperty("proxies", out _) || root.TryGetProperty("proxy-providers", out _)))
                return null;

            var nodes = Sip008Parser.TryParse(root, issues) ?? JsonProxyList.TryParse(root, issues);
            if (nodes != null) return nodes;
            issues.DocumentError("Unsupported subscription format.");
        }
        catch (JsonException e)
        {
            labeledLinks = HasLinkListHeading(content);
            if (labeledLinks || content.Contains("proxies", StringComparison.Ordinal) ||
                content.Contains("proxy-providers", StringComparison.Ordinal))
                return null;
            issues.DocumentError("Invalid JSON.", e.LineNumber + 1);
        }
        catch (InvalidOperationException)
        {
            // Accessing a JSON key or version can expose invalid escaped UTF-16.
            issues.DocumentError("Invalid JSON.");
        }
        return [];
    }

    private static List<Server> ReadLinks(string text, NodeImportIssues issues, bool subscription)
    {
        var nodes = new List<Server>();
        // The public protocol registry can change between imports.
        var schemes = new Dictionary<string, IServerUtil?>(StringComparer.OrdinalIgnoreCase);
        var lineNumber = 0;
        foreach (var line in text.GetLines(removeEmptyLines: false))
        {
            lineNumber++;
            var trimmed = line.Trim().TrimStart('\uFEFF');
            if (trimmed.Length == 0 || IsComment(trimmed)) continue;
            if (!trimmed.Contains("://", StringComparison.Ordinal) && TryDecodeLinks(trimmed) is { } decoded)
            {
                foreach (var link in decoded.GetLines())
                    ReadLine(link.Trim());
            }
            else
                ReadLine(trimmed);
        }
        return nodes;

        void ReadLine(string value)
        {
            if (IsComment(value)) return;
            // Include unknown schemes in the split. Their credentials must never
            // become part of the preceding node's remark or path.
            var offset = 0;
            var delimiter = value.IndexOf("://", StringComparison.Ordinal);
            while (delimiter >= 0 && (delimiter = value.IndexOf("://", delimiter + 3, StringComparison.Ordinal)) >= 0)
            {
                var split = delimiter;
                while (split > offset && !char.IsWhiteSpace(value[split - 1])) split--;
                if (split <= offset || !Uri.CheckSchemeName(value[split..delimiter])) continue;
                ShareLink.ReadUri(value[offset..split].TrimEnd(), nodes, issues, schemes, lineNumber, subscription: true);
                offset = split;
            }
            ShareLink.ReadUri(value[offset..], nodes, issues, schemes, lineNumber, subscription || offset > 0);
        }
    }

    private static bool IsComment(ReadOnlySpan<char> line) => line.StartsWith("#") || line.StartsWith("//");

    private static string WithoutPreamble(string text)
    {
        var span = text.AsSpan().TrimStart();
        while (IsComment(span))
        {
            var end = span.IndexOfAny('\r', '\n');
            if (end < 0) return string.Empty;
            span = span[(end + 1)..].TrimStart();
        }
        return text[(text.Length - span.Length)..];
    }

    private static bool ContainsMarkup(string content)
    {
        if (!content.Contains('<')) return false;
        // Match declarations, closing tags, tags with attributes and common HTML
        // fragments. A region label such as <HK> alone is not evidence of a page.
        const string markup = @"<(?:!|\?|/[a-z]|[a-z][\w:-]*\s+[\w:-]+\s*=|" +
            @"(?:html|head|title|body|meta|link|script|style|form|input|div|span|pre|br|hr|p|a|h[1-6])(?:[\s/>]|$))";
        foreach (var row in content.GetLines())
        {
            var line = row.TrimStart().TrimStart('\uFEFF', '\u200B').TrimStart();
            // Keep markup in node remarks and comments literal. A gateway can put
            // the first HTML tag after a status message or a standalone panel URL.
            if (IsComment(line) || ShareLink.StartsWithScheme(line)) continue;
            if (Regex.IsMatch(line, markup, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return true;
        }
        return false;
    }

    private static bool HasLinkListHeading(string content, bool encodedLines = false)
    {
        // A damaged text row may follow a label. Never scan past the start of a
        // structured document looking for a URI that might be embedded in it.
        var hasLabel = false;
        foreach (var raw in content.GetLines())
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (IsComment(line)) continue;
            if (encodedLines)
            {
                try { line = WithoutPreamble(ShareLink.URLSafeBase64Decode(line).TrimStart('\uFEFF')).TrimEnd(); }
                catch (FormatException) { return false; }
                if (line.Length == 0) continue;
            }
            if (IsListLabel(line))
            {
                hasLabel = true;
                continue;
            }
            if (!hasLabel) return false;
            if (ShareLink.StartsWithScheme(line) || !encodedLines && TryDecodeLinks(line) != null) return true;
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
            var decoded = ShareLink.URLSafeBase64Decode(line).TrimStart('\uFEFF');
            return ShareLink.StartsWithScheme(WithoutPreamble(decoded)) && !ContainsMarkup(decoded) ? decoded : null;
        }
        catch (FormatException) { return null; }
    }

    internal static string Unwrap(string text, SubscriptionMetadata? metadata = null)
    {
        text = text.TrimStart('\uFEFF');
        metadata?.ReadComments(text);
        var body = WithoutPreamble(text);
        if (body.Length == 0 || body[0] is '[' or '{' or '<') return text;
        var delimiter = body.AsSpan().IndexOfAny(':', '\r', '\n');
        if (delimiter >= 0 && body[delimiter] == ':') return text;

        // Discard standalone outer comments only for the whole-document attempt.
        // A footer must not make a folded Base64 line look like a complete URI.
        if (delimiter >= 0 && (body.Contains('#') || body.Contains("//", StringComparison.Ordinal)))
            body = string.Join('\n', body.GetLines().Where(line =>
                !IsComment(line.AsSpan().TrimStart())));
        if (body.Contains(':')) return text;

        try
        {
            var bytes = ShareLink.DecodeBase64Bytes(body);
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
                if (prefix.Length > 0 && !IsFoldedPathUrl(prefix, decoded.AsSpan(before.Length)))
                {
                    // A fold inside "vless://" can leave a valid-looking "ss://" suffix.
                    if (prefix.Contains(':')) return true;
                    var scheme = prefix + ShareLink.GetUriScheme(WithoutPreamble(links));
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

    private static bool IsFoldedPathUrl(string prefix, ReadOnlySpan<byte> rest)
    {
        // A wrap can land at or inside "https://" in path=/proxy?target=https://...
        // Inspect the entire decoded line, since the URL itself may wrap again.
        var query = prefix.IndexOf('?');
        if (query < 0 || prefix.Contains('#') || !ShareLink.StartsWithScheme(prefix)) return false;
        var field = prefix.AsSpan(Math.Max(query, prefix.LastIndexOf('&')) + 1);
        if (!field.StartsWith("path=", StringComparison.OrdinalIgnoreCase)) return false;
        var partialScheme = field[(field.LastIndexOf('=') + 1)..];
        if (!"https".AsSpan().StartsWith(partialScheme, StringComparison.OrdinalIgnoreCase)) return false;
        var end = rest.IndexOfAny((byte)'\r', (byte)'\n');
        var url = partialScheme.ToString() + Encoding.UTF8.GetString(end < 0 ? rest : rest[..end]);
        // Never fold credentials from a separately encoded HTTP proxy into a path.
        return Uri.TryCreate(url, UriKind.Absolute, out var target) &&
            target.Scheme is "https" or "http" && target.UserInfo.Length == 0;
    }
}
