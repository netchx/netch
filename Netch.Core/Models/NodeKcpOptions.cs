using Netch.Utils;

namespace Netch.Models;

// Only pin values present in the subscription. The remaining options follow the user's mKCP settings.
public sealed record NodeKcpOptions
{
    // Mihomo computes the window using 1000 / TTI and stores buffer lengths as uint32 bytes.
    public const int MaxTti = 1000;
    private const int BytesPerMiB = 1024 * 1024;
    public const int MaxBufferMiB = (int)(uint.MaxValue / BytesPerMiB);

    public int? Mtu { get; init; }
    public int? Tti { get; init; }
    public int? UplinkCapacity { get; init; }
    public int? DownlinkCapacity { get; init; }
    public bool? Congestion { get; init; }
    public int? ReadBufferSize { get; init; }
    public int? WriteBufferSize { get; init; }

    internal static long MihomoBufferBytes(int? nodeBytes, int globalMiB)
    {
        // Imported YAML values already use bytes, including zero for the core default.
        var bytes = nodeBytes ?? (long)globalMiB * BytesPerMiB;
        if (bytes is < 0 or > uint.MaxValue)
            throw new MessageException(i18N.TranslateFormat("Invalid value for {0}.", "mKCP buffer (MiB)"));
        return bytes;
    }

    internal static KcpItem Resolve(NodeKcpOptions? node)
    {
        var defaults = Global.Settings.V2RayConfig.KcpItem;
        return node == null ? defaults : new KcpItem
        {
            Mtu = node.Mtu ?? defaults.Mtu,
            Tti = node.Tti ?? defaults.Tti,
            UplinkCapacity = node.UplinkCapacity ?? defaults.UplinkCapacity,
            DownlinkCapacity = node.DownlinkCapacity ?? defaults.DownlinkCapacity,
            Congestion = node.Congestion ?? defaults.Congestion,
            // Keep the legacy global/Xray unit (MiB). Only Mihomo accepts byte overrides.
            ReadBufferSize = defaults.ReadBufferSize,
            WriteBufferSize = defaults.WriteBufferSize
        };
    }
}
