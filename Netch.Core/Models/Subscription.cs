namespace Netch.Models;

public class Subscription
{
    /// <summary>
    ///     启用状态
    /// </summary>
    public bool Enable { get; set; } = true;

    internal Subscription ShallowCopy() => (Subscription)MemberwiseClone();

    /// <summary>
    ///     链接
    /// </summary>
    public string Link { get; set; } = string.Empty;

    /// <summary>
    ///     备注
    /// </summary>
    public string Remark { get; set; } = string.Empty;

    public int UpdateIntervalHours { get; set; }

    public DateTimeOffset? LastChecked { get; set; }

    public DateTimeOffset? LastUpdated { get; set; }

    public bool UpdateFailed { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string LastImportIssue { get; internal set; } = string.Empty;

    public ulong? TrafficRemaining { get; set; }

    public DateTimeOffset? Expiration { get; set; }

    public string? WebPageUrl { get; set; }

    /// <summary>Call inside the settings transaction. Restore the previous response if saving fails.</summary>
    public Action? ChangeLink(string link)
    {
        if (Link == link)
            return null;

        var previous = (Link, LastChecked, LastUpdated, UpdateFailed, LastImportIssue, TrafficRemaining, Expiration, WebPageUrl);
        Link = link;
        LastChecked = LastUpdated = Expiration = null;
        UpdateFailed = false;
        LastImportIssue = string.Empty;
        TrafficRemaining = null;
        WebPageUrl = null;
        return () => (Link, LastChecked, LastUpdated, UpdateFailed, LastImportIssue, TrafficRemaining, Expiration, WebPageUrl) = previous;
    }

    /// <summary>留空跟随全局，非空保存实际请求值，不引用常用项。</summary>
    public string UserAgent { get; set; } = string.Empty;

    public string? CustomCoreId { get; set; }
}

public sealed record NamedUserAgent(string Name, string Value);
