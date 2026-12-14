using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Netch.Utils;

// Keep a single editable Xray "extra" object. Only translate fields with a Mihomo equivalent.
internal readonly record struct XhttpOptions(Dictionary<string, object>? Mihomo, bool Xray)
{
    internal static readonly (string Native, string Json)[] ReuseRanges =
    [
        ("max-concurrency", "maxConcurrency"),
        ("max-connections", "maxConnections"),
        ("c-max-reuse-times", "cMaxReuseTimes"),
        ("h-max-request-times", "hMaxRequestTimes"),
        ("h-max-reusable-secs", "hMaxReusableSecs")
    ];

    internal static string Range(string value, string field)
    {
        var parts = value.Split('-', 2, StringSplitOptions.TrimEntries);
        if (int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var min))
        {
            if (parts.Length == 1) return min.ToString(CultureInfo.InvariantCulture);
            if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var max) && max >= min)
                return FormattableString.Invariant($"{min}-{max}");
        }
        throw new SubscriptionParseException(SubscriptionIssueKind.InvalidValue, field, "Invalid XHTTP number or range.");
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

    internal static XhttpOptions Read(string? extra)
    {
        var options = new Dictionary<string, object>();
        if (string.IsNullOrWhiteSpace(extra)) return new(options, true);
        var mihomo = true;
        var xray = true;
        try
        {
            using var doc = JsonDocument.Parse(extra, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return default;
            // Xray matches known fields case-insensitively. Opaque extension keys can differ by case.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                switch (prop.Name.ToLowerInvariant())
                {
                    case "headers":
                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var header in prop.Value.EnumerateObject())
                        {
                            if (!SubscriptionTransport.IsHeaderName(header.Name) || header.Name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                                header.Value.GetString() is not { } value || value.Any(c => char.IsControl(c) && c != '\t') ||
                                !headers.TryAdd(header.Name, value)) return default;
                        }
                        options["headers"] = headers;
                        break;
                    case "nogrpcheader":
                        options["no-grpc-header"] = prop.Value.GetBoolean();
                        break;
                    case "xpaddingbytes":
                        var rawPadding = prop.Value.ToString();
                        var padding = Range(rawPadding, "x-padding-bytes");
                        // Raw extra is sent to Xray unchanged. Only the native path normalizes whitespace.
                        if (rawPadding.Any(char.IsWhiteSpace) || padding.StartsWith("0-", StringComparison.Ordinal) && padding != "0-0")
                            xray = false;
                        options["x-padding-bytes"] = padding;
                        break;
                    case "xmux":
                        var reuse = new Dictionary<string, object>();
                        var reuseKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var limits = 0;
                        foreach (var setting in prop.Value.EnumerateObject())
                        {
                            var name = setting.Name;
                            if (name.Equals("hKeepAlivePeriod", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!reuseKeys.Add(name)) return default;
                                reuse["h-keep-alive-period"] = setting.Value.GetInt64();
                            }
                            else
                            {
                                var key = ReuseRanges.FirstOrDefault(pair => name.Equals(pair.Json, StringComparison.OrdinalIgnoreCase)).Native;
                                if (key == null) { mihomo = false; continue; }
                                if (!reuseKeys.Add(name)) return default;
                                var raw = setting.Value.ToString();
                                if (raw.Any(char.IsWhiteSpace)) xray = false;
                                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed) && signed < 0)
                                {
                                    mihomo = false;
                                    continue;
                                }
                                var range = Range(raw, key);
                                if (key is "max-concurrency" or "max-connections" && range is not ("0" or "0-0"))
                                    limits++;
                                reuse[key] = range;
                            }
                        }
                        // Xray only allows one positive connection or concurrency limit.
                        if (limits > 1) xray = false;
                        options["reuse-settings"] = reuse;
                        break;
                    default:
                        // Preserve other Xray extensions verbatim, never silently drop them in Mihomo.
                        mihomo = false;
                        continue;
                }
                if (!seen.Add(prop.Name)) return default;
            }
            return new(mihomo ? options : null, xray);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return default;
        }
    }
}
