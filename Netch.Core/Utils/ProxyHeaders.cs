namespace Netch.Utils;

/// <summary>Shared header syntax for import, editing and core configuration.</summary>
public static class ProxyHeaders
{
    internal static bool IsValidName(string text) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));

    internal static bool IsValidValue(string text) => !text.Any(c => char.IsControl(c) && c != '\t');

    // Keep modern single-line values distinct from older settings that used ';' or '|'
    // to separate several headers. Existing multiline values are already unambiguous.
    internal static string PreserveLines(string value) =>
        value.AsSpan().ContainsAny(';', '|') && !value.AsSpan().ContainsAny('\r', '\n') ? value + "\n" : value;

    // Only unmarked legacy settings use ';' and '|' as separators. A separator
    // must introduce a valid field, otherwise it belongs to the preceding value.
    public static string ExpandLegacyLines(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.AsSpan().ContainsAny('\r', '\n')) return value;
        char[]? lines = null;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] is not (';' or '|')) continue;
            var next = value.AsSpan(i + 1);
            var colon = next.IndexOfAny(':', ';', '|');
            if (colon > 0 && next[colon] == ':' && IsValidName(next[..colon].Trim(" \t").ToString()))
                (lines ??= value.ToCharArray())[i] = '\n';
        }
        return lines == null ? value : new string(lines);
    }

    // HTTP and MASQUE accept repeated names. Preserve the order of their values.
    internal static Dictionary<string, List<string>> Parse(string? text)
    {
        var headers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in ExpandLegacyLines(text).GetLines())
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
                Add(headers, line[..colon].Trim(), line[(colon + 1)..].Trim());
        }
        return headers;
    }

    internal static void Add(Dictionary<string, List<string>> headers, string name, string value)
    {
        if (!headers.TryGetValue(name, out var values))
            headers[name] = values = [];
        values.Add(value);
    }

    // TCP camouflage and WebSocket have a separate Host field. Do not interpret
    // their cookies as legacy header lists or let a second Host override it.
    internal static bool TryReadTransportLine(string line, bool allowHost, out string name, out string value)
    {
        var colon = line.IndexOf(':');
        name = colon > 0 ? line[..colon] : string.Empty;
        value = colon > 0 ? line[(colon + 1)..].Trim() : string.Empty;
        return IsValidName(name) && IsValidValue(line) &&
            (allowHost || !name.Equals("Host", StringComparison.OrdinalIgnoreCase));
    }

    internal static Dictionary<string, string> ParseWebSocket(string? raw, string? host, string field, bool allowHost = false)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(host))
            headers["Host"] = host;
        foreach (var line in (raw ?? "").GetLines())
        {
            if (!TryReadTransportLine(line, allowHost, out var name, out var value) || !headers.TryAdd(name, value))
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, field, "Invalid or duplicate WebSocket header.");
        }
        return headers;
    }
}
