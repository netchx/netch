using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Netch.Models;
using Netch.Servers;

namespace Netch.Utils;

// Keep a single editable Xray "extra" object. Only translate fields with a Mihomo equivalent.
internal readonly record struct XhttpOptions(Dictionary<string, object>? Mihomo, bool Xray, JsonElement? Extra = null)
{
    internal static readonly (string Native, string Json)[] ReuseRanges =
    [
        ("max-concurrency", "maxConcurrency"),
        ("max-connections", "maxConnections"),
        ("c-max-reuse-times", "cMaxReuseTimes"),
        ("h-max-request-times", "hMaxRequestTimes"),
        ("h-max-reusable-secs", "hMaxReusableSecs")
    ];

    internal static string Range(string value, string field) =>
        MihomoRange(value) ?? throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, field,
            "Invalid XHTTP number or range.");

    private static string? MihomoRange(string value)
    {
        var parts = value.Split('-', 2, StringSplitOptions.TrimEntries);
        if (int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var min))
        {
            if (parts.Length == 1) return min.ToString(CultureInfo.InvariantCulture);
            if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var max) && max >= min)
                return FormattableString.Invariant($"{min}-{max}");
        }
        return null;
    }

    // Xray Int32Range also accepts signed bounds, reversed ranges and an empty
    // string for zero. Preserve the original value when forwarding it to Xray.
    private static (int Min, int Max)? XrayRange(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return (number, number);
        if (value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString().AsSpan();
        if (text.IsEmpty) return (0, 0);
        var dash = text[1..].IndexOf('-') + 1;
        const NumberStyles style = NumberStyles.AllowLeadingSign;
        if (dash == 0)
            return int.TryParse(text, style, CultureInfo.InvariantCulture, out number) ? (number, number) : null;
        if (!int.TryParse(text[..dash], style, CultureInfo.InvariantCulture, out var left) ||
            !int.TryParse(text[(dash + 1)..], style, CultureInfo.InvariantCulture, out var right))
            return null;
        return (Math.Min(left, right), Math.Max(left, right));
    }

    private static bool ValidSessionIds(string? table, (int Min, int Max) length)
    {
        if (string.IsNullOrEmpty(table)) return true;
        if (length.Min <= 0 || !table.All(char.IsAscii)) return false;
        var symbols = table switch
        {
            "ALPHABET" or "alphabet" => 26,
            "Alphabet" => 52,
            "BASE36" or "base36" => 36,
            "Base62" => 62,
            "HEX" or "hex" => 16,
            "number" => 10,
            _ => table.Length
        };
        // Xray requires at least 2^31 possible IDs across all permitted lengths.
        if (symbols < 2) return false;
        if (length.Max >= 31) return true;
        double count = 0;
        for (var i = length.Min; i <= length.Max; i++)
            count += Math.Pow(symbols, i);
        return count >= 1L << 31;
    }

    internal static void Merge(JsonObject target, JsonObject additions, string? section = null)
    {
        foreach (var (key, value) in additions)
        {
            var existing = target.FirstOrDefault(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (existing.Key == null)
                target[key] = value?.DeepClone();
            else if (existing.Value is JsonObject current && value is JsonObject nested)
                Merge(current, nested, key);
            else if (JsonNode.DeepEquals(existing.Value, value))
                continue;
            else if ((section == null && key == "xPaddingBytes" || section == "xmux" && key != "hKeepAlivePeriod") &&
                     existing.Value is JsonValue previous && value is JsonValue && Range(previous.ToString(), key) == value.ToString())
                target[existing.Key] = value.DeepClone();
            else
                throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, "xhttp-opts",
                    "Native XHTTP options conflict with the extra object.");
        }
    }

    // The same names are accepted directly in xhttpSettings and in its nested extra.
    // Canonical spellings preserve Xray's JSON names when importing a direct option.
    internal static readonly HashSet<string> DirectFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "headers", "xPaddingBytes", "xPaddingObfsMode", "xPaddingKey", "xPaddingHeader", "xPaddingPlacement",
        "xPaddingMethod", "uplinkHTTPMethod", "sessionIDPlacement", "sessionIDKey", "sessionIDTable", "sessionIDLength",
        "seqPlacement", "seqKey", "uplinkDataPlacement", "uplinkDataKey", "uplinkChunkSize", "noGRPCHeader",
        "noSSEHeader", "scMaxEachPostBytes", "scMinPostsIntervalMs", "scMaxBufferedPosts", "scStreamUpServerSecs",
        "serverMaxHeaderBytes", "xmux", "downloadSettings", "h2Params"
    };

    // A single selection/build owns the translated options. Never attach them to an editable node.
    internal static XhttpOptions? ForServer(Server server) =>
        CoreSelector.UsesXhttp(server) ? Read(server.Extra, server.HeaderType) : null;

    private static XhttpOptions Read(string? extra, string? mode)
    {
        var options = new Dictionary<string, object>();
        if (string.IsNullOrWhiteSpace(extra)) return new(options, true);
        var mihomo = true;
        var xray = true;
        string? sessionTable = null;
        (int Min, int Max) sessionLength = default;
        try
        {
            var root = JsonElement.Parse(extra, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (root.ValueKind != JsonValueKind.Object) return default;
            var seen = new HashSet<string>();
            foreach (var prop in root.EnumerateObject())
            {
                var value = prop.Value;
                if (value.ValueKind == JsonValueKind.Null) continue;
                // Keep opaque extensions untouched for Xray. Their keys may differ by case.
                if (!DirectFields.TryGetValue(prop.Name, out var name) || name == "h2Params")
                {
                    mihomo = false;
                    continue;
                }
                if (!seen.Add(name)) return default;
                switch (name)
                {
                    case "headers":
                        if (ReadHeaders(value) is not { } headers) return default;
                        options["headers"] = headers;
                        break;
                    case "noGRPCHeader":
                        options["no-grpc-header"] = value.GetBoolean();
                        break;
                    case "xPaddingBytes":
                        if (XrayRange(value) is not ({ Min: > 0 } or (0, 0))) xray = false;
                        if (MihomoRange(value.ToString()) is { } padding) options["x-padding-bytes"] = padding;
                        else mihomo = false;
                        break;
                    case "xmux":
                        var reuse = ReadReuse(value);
                        if (reuse.Mihomo != null) options["reuse-settings"] = reuse.Mihomo;
                        else mihomo = false;
                        xray &= reuse.Xray;
                        break;
                    case "sessionIDLength":
                        if (XrayRange(value) is not { } length) return default;
                        sessionLength = length;
                        mihomo = false;
                        break;
                    case "sessionIDTable":
                        sessionTable = value.GetString();
                        mihomo = false;
                        break;
                    default:
                        if (!IsValidXrayOption(name, value, mode)) return default;
                        mihomo = false;
                        break;
                }
            }
            return new(mihomo ? options : null, xray && ValidSessionIds(sessionTable, sessionLength), root);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return default;
        }
    }

    private static bool IsValidXrayOption(string name, JsonElement value, string? mode) => name switch
    {
        "downloadSettings" => mode != "stream-one" && XrayStreamOptions.IsValidDownload(value),
        "xPaddingObfsMode" or "noSSEHeader" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "scMaxBufferedPosts" => value.TryGetInt64(out _),
        "serverMaxHeaderBytes" => value.TryGetInt32(out var bytes) && bytes >= 0,
        "uplinkChunkSize" or "scMaxEachPostBytes" or "scMinPostsIntervalMs" or "scStreamUpServerSecs" =>
            XrayRange(value) != null,
        "xPaddingPlacement" => value.GetString() is "" or "cookie" or "header" or "query" or "queryInHeader",
        "xPaddingMethod" => value.GetString() is "" or "repeat-x" or "tokenish",
        "sessionIDPlacement" or "seqPlacement" => value.GetString() is "" or "path" or "cookie" or "header" or "query",
        "uplinkDataPlacement" => value.GetString() is "" or "auto" or "body" ||
            mode == "packet-up" && value.GetString() is "cookie" or "header",
        "uplinkHTTPMethod" => value.ValueKind == JsonValueKind.String &&
            (mode == "packet-up" || !string.Equals(value.GetString(), "GET", StringComparison.OrdinalIgnoreCase)),
        _ => value.ValueKind == JsonValueKind.String
    };

    private static Dictionary<string, string>? ReadHeaders(JsonElement element)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in element.EnumerateObject())
        {
            if (!ProxyHeaders.IsValidName(header.Name) || header.Name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                header.Value.GetString() is not { } value || !ProxyHeaders.IsValidValue(value) ||
                !headers.TryAdd(header.Name, value)) return null;
        }
        return headers;
    }

    private static XhttpOptions ReadReuse(JsonElement element)
    {
        var reuse = new Dictionary<string, object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mihomo = true;
        var xray = true;
        var limits = 0;
        foreach (var setting in element.EnumerateObject())
        {
            var name = setting.Name;
            if (name.Equals("hKeepAlivePeriod", StringComparison.OrdinalIgnoreCase))
            {
                if (!seen.Add(name)) return default;
                reuse["h-keep-alive-period"] = setting.Value.GetInt64();
                continue;
            }

            var key = ReuseRanges.FirstOrDefault(pair => name.Equals(pair.Json, StringComparison.OrdinalIgnoreCase)).Native;
            if (key == null) { mihomo = false; continue; }
            if (!seen.Add(name)) return default;
            var bounds = XrayRange(setting.Value);
            if (bounds == null) xray = false;
            else if (key is "max-concurrency" or "max-connections" && bounds.Value.Max > 0) limits++;
            if (MihomoRange(setting.Value.ToString()) is { } range) reuse[key] = range;
            else mihomo = false;
        }
        // Xray only allows one positive connection or concurrency limit.
        return new(mihomo ? reuse : null, xray && limits <= 1);
    }
}
