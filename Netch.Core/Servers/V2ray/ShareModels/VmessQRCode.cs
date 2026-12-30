using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Netch.Servers;

public class VmessQRCode
{
    /// <summary>
    ///     链接版本
    /// </summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int v { get; set; } = 2;

    /// <summary>
    ///     备注
    /// </summary>
    public string ps { get; set; } = string.Empty;

    /// <summary>
    ///     地址
    /// </summary>
    public string add { get; set; } = string.Empty;

    /// <summary>
    ///     端口
    /// </summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public ushort port { get; set; }

    /// <summary>
    ///     用户 ID
    /// </summary>
    public string id { get; set; } = string.Empty;

    /// <summary>
    ///     额外 ID
    /// </summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int aid { get; set; }

    /// <summary>
    ///     加密方式 (security)
    /// </summary>
    public string scy { get; set; } = "auto";

    /// <summary>
    ///     传输协议
    /// </summary>
    public string net { get; set; } = string.Empty;

    /// <summary>
    ///     伪装类型
    /// </summary>
    public string type { get; set; } = string.Empty;
    public string? method { get; set; }

    /// <summary>
    ///     伪装域名（HTTP，WS）
    /// </summary>
    public string host { get; set; } = string.Empty;

    /// <summary>
    ///     伪装路径/服务名称
    /// </summary>
    public string path { get; set; } = string.Empty;

    /// <summary>
    ///     是否使用 TLS
    /// </summary>
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string tls { get; set; } = string.Empty;

    /// <summary>
    ///     serverName
    /// </summary>
    public string sni { get; set; } = string.Empty;

    [JsonConverter(typeof(VmessAlpnConverter))]
    public string alpn
    {
        get => field ?? string.Empty;
        set
        {
            if (field != null && field != value) throw new JsonException();
            field = value;
        }
    }

    public string fp { get; set; } = string.Empty;

    // Collect every spelling, including repeated JSON keys, before resolving conflicts.
    internal List<string> CertificateFlags { get; } = [];
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? insecure
    {
        get => CertificateFlags.FirstOrDefault();
        set { if (!string.IsNullOrEmpty(value)) CertificateFlags.Add(value); }
    }
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? allowInsecure { set => insecure = value; }
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? allow_insecure { set => insecure = value; }
    [JsonPropertyName("allow-insecure")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? allowInsecureHyphen { set => insecure = value; }
    [JsonPropertyName("skip-cert-verify")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? skipCertVerifyHyphen { set => insecure = value; }
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? skipCertVerify { set => insecure = value; }
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? skip_cert_verify { set => insecure = value; }

    public JsonElement? extra
    {
        get;
        set
        {
            if (field is { } previous && (value is not { } next || !JsonElement.DeepEquals(previous, next)))
                throw new JsonException();
            field = value;
        }
    }
    public string? pbk { get; set; }
    [JsonPropertyName("support-x25519mlkem768")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? supportX25519Mlkem768 { get; set; }
    public string? sid { get; set; }
    public string? spx { get; set; }
    public string? pqv { get; set; }
    public string? ech { get; set; }
    public string? echForceQuery { get; set; }
    public string? pcs { get; set; }
    public string? vcn { get; set; }
    internal List<string> PacketEncodings { get; } = [];
    public string? packetEncoding
    {
        get => PacketEncodings.FirstOrDefault();
        set { if (!string.IsNullOrWhiteSpace(value)) PacketEncodings.Add(value); }
    }
    [JsonPropertyName("packet-encoding")]
    public string? packetEncodingHyphen { set => packetEncoding = value; }
    public string? packet_encoding { set => packetEncoding = value; }

    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? ed { get; set; }
    public string? eh { get; set; }
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? mtu { get; set; }
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? tti { get; set; }
    public JsonElement? fm { get; set; }
}

// Accept structured fields on import while keeping the string representation on export.
internal sealed class VmessAlpnConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString() ?? "";
        var protocols = JsonSerializer.Deserialize(ref reader, CoreJson.Default.StringArray);
        if (protocols == null || protocols.Any(p => string.IsNullOrWhiteSpace(p) || p.Contains(',') || p.Any(char.IsControl)))
            throw new JsonException();
        return string.Join(',', protocols.Select(p => p.Trim()));
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

internal sealed class FlexibleStringConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? string.Empty,
            JsonTokenType.True => "1",
            JsonTokenType.False => "0",
            JsonTokenType.Number when reader.TryGetInt64(out var number) => number.ToString(CultureInfo.InvariantCulture),
            JsonTokenType.Null => string.Empty,
            _ => throw new JsonException()
        };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
