using Netch.Models;

namespace Netch.Utils;

public static class SubscriptionUserAgents
{
    public const string Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36";

    // Subscription clients identify themselves independently of the core used to run a node.
    public static IReadOnlyList<NamedUserAgent> Presets { get; } =
    [
        new("Chrome · Windows", Chrome),
        new("Clash Verge Rev", "clash-verge/v2.5.10"),
        new("Mihomo · Clash.Meta", "clash.meta/v1.19.35"),
        new("FlClash · Android", "FlClash/v0.9.5 clash-verge Platform/android"),
        new("Clash Meta for Android", "ClashMetaForAndroid/2.11.38.Meta"),
        new("v2rayN", "v2rayN/7.25.6"),
        new("v2rayNG", "v2rayNG/2.3.15"),
        new("Hiddify · Windows", "HiddifyNext/5.9.15 (windows) like ClashMeta v2ray sing-box"),
        // Legacy compatibility option from FlClash.
        new("Clash for Windows", "ClashforWindows/0.19.23")
    ];

    public static string Resolve(string? userAgent, string? defaultUserAgent)
    {
        if (!string.IsNullOrWhiteSpace(userAgent))
            return userAgent;
        return string.IsNullOrWhiteSpace(defaultUserAgent) ? Chrome : defaultUserAgent;
    }

    public static bool IsValid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => c is < ' ' or > '~'))
            return false;

        using var request = new HttpRequestMessage();
        return request.Headers.UserAgent.TryParseAdd(value);
    }
}
