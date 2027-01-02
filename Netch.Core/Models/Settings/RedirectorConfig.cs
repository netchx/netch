using System.Text.Json;
using System.Text.Json.Serialization;

namespace Netch.Models;

public enum ProcessDriver
{
    NF,
    WinDivert,
    Unknown
}

// A future driver name must not invalidate the whole settings file or silently select NF.
internal sealed class ProcessDriverConverter : JsonConverter<ProcessDriver>
{
    public override ProcessDriver Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return ProcessDriver.NF;
        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return ProcessDriver.Unknown;
        }

        return reader.GetString()?.Trim().ToUpperInvariant() switch
        {
            null or "" or "NF" => ProcessDriver.NF,
            "WINDIVERT" => ProcessDriver.WinDivert,
            _ => ProcessDriver.Unknown
        };
    }

    public override void Write(Utf8JsonWriter writer, ProcessDriver value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public class RedirectorConfig
{
    [JsonConverter(typeof(ProcessDriverConverter))]
    public ProcessDriver Driver { get; set; } = ProcessDriver.NF;

    public bool FilterTCP { get; set; } = true;

    public bool FilterUDP { get; set; } = true;

    public bool FilterDNS { get; set; } = true;

    public bool FilterParent { get; set; } = false;

    public bool HandleOnlyDNS { get; set; } = true;

    public bool DNSProxy { get; set; } = true;

    public string DNSHost { get; set; } = $"{Constants.DefaultPrimaryDNS}:53";

    public int ICMPDelay { get; set; } = 10;

    public bool FilterICMP { get; set; } = false;

    public bool LogConnectionsToFile { get; set; } = false;
}