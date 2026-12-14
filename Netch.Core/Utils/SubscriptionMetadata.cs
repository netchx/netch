using System.Globalization;

namespace Netch.Utils;

/// <summary>Per-response hints. HTTP headers take precedence over leading comment lines.</summary>
internal sealed class SubscriptionMetadata
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _fileName;

    internal SubscriptionMetadata(HttpResponseMessage response)
    {
        foreach (var header in response.Headers)
            Add(header.Key, string.Join(";", header.Value));

        var disposition = response.Content.Headers.ContentDisposition;
        var file = disposition?.FileNameStar ?? disposition?.FileName;
        if (!string.IsNullOrWhiteSpace(file))
            _fileName = Path.GetFileNameWithoutExtension(file.Trim('"'));
    }

    internal void ReadComments(string text)
    {
        foreach (var line in text.GetLines())
        {
            var raw = line.TrimStart();
            var prefix = raw.StartsWith('#') ? 1 : raw.StartsWith("//", StringComparison.Ordinal) ? 2 : 0;
            if (prefix == 0) break;
            var colon = raw.IndexOf(':', prefix);
            if (colon > prefix) Add(raw[prefix..colon].Trim(), raw[(colon + 1)..]);
        }
    }

    private void Add(string name, string value)
    {
        name = name.ToLowerInvariant();
        if (name == "x-profile-update-interval") name = "profile-update-interval";
        if (name is "profile-title" or "profile-update-interval" or "subscription-userinfo" or "profile-web-page-url" &&
            !string.IsNullOrWhiteSpace(value))
            _values.TryAdd(name, value.Trim());
    }

    internal string? Title
    {
        get
        {
            var value = _values.GetValueOrDefault("profile-title");
            if (value?.StartsWith("base64:", StringComparison.OrdinalIgnoreCase) == true)
            {
                try { value = ShareLink.URLSafeBase64Decode(value[7..]); }
                catch (FormatException) { value = null; }
            }
            else if (value != null)
                value = Uri.UnescapeDataString(value);
            if (string.IsNullOrWhiteSpace(value)) value = _fileName;
            if (string.IsNullOrWhiteSpace(value) || value.Contains('\uFFFD') || value.Any(char.IsControl) ||
                NodeGroupHelper.IsManualGroup(value)) return null;
            return value.Trim();
        }
    }

    internal int? IntervalHours
    {
        get
        {
            var raw = _values.GetValueOrDefault("profile-update-interval");
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var unit = char.ToLowerInvariant(raw[^1]);
            if (unit is 'h' or 'd' or 's') raw = raw[..^1].Trim();
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
            var hours = unit switch { 'd' => n * 24L, 's' => (n + 3599L) / 3600L, _ => n };
            return hours is > 0 and <= 8760 ? (int)hours : null;
        }
    }

    internal string? WebPageUrl =>
        Uri.TryCreate(_values.GetValueOrDefault("profile-web-page-url"), UriKind.Absolute, out var url) &&
        url.Scheme is "https" or "http" && url.UserInfo.Length == 0 ? url.AbsoluteUri : null;

    internal string? UserInfo => _values.GetValueOrDefault("subscription-userinfo");
}
