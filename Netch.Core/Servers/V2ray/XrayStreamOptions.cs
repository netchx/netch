using System.Text.Json;
using System.Text.Json.Serialization;
using Netch.Models;
using Netch.Utils;

namespace Netch.Servers;

// Xray builds downloadSettings as a second stream. Read just the fields needed
// to validate it, keeping the original JSON (including extension fields) intact.
internal static partial class XrayStreamOptions
{
    private sealed record StreamOptions(string? Network, string? Method, string? Security, string? Address,
        ushort? Port, TlsOptions? TlsSettings, RealityOptions? RealitySettings);

    private sealed record TlsOptions(string? Fingerprint, string? ServerName);
    private sealed record RealityOptions(string? Fingerprint, string? ServerName, string? PublicKey,
        string? Password, string? ShortId, string? SpiderX);

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(StreamOptions))]
    private partial class StreamJson : JsonSerializerContext;

    internal static string Network(string? network, string? method) =>
        (method ?? network ?? "tcp").ToLowerInvariant();

    internal static string? RealityKey(string? publicKey, string? password) =>
        string.IsNullOrEmpty(password) ? publicKey : password;

    internal static string? TlsFingerprint(Server server) =>
        string.IsNullOrEmpty(server.Fingerprint) ? Global.Settings.V2RayConfig.CoreBasicItem.DefFingerprint : server.Fingerprint;

    internal static bool IsValidDownload(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || value.Deserialize(StreamJson.Default.StreamOptions) is not { } stream)
            return false;

        var network = Network(stream.Network, stream.Method);
        if (network is not ("tcp" or "raw" or "ws" or "websocket" or "httpupgrade" or "grpc" or
            "xhttp" or "splithttp" or "kcp" or "mkcp" or "hysteria" or "masque" or "xdrive"))
            return false;

        switch (stream.Security?.ToLowerInvariant())
        {
            case null or "" or "none":
                return true;
            case "tls":
                return IsValidFingerprint(stream.TlsSettings?.Fingerprint, reality: false);
            case "reality":
                if (network is not ("tcp" or "raw" or "grpc" or "xhttp" or "splithttp") ||
                    stream.RealitySettings is not { } reality)
                    return false;
                return IsValidFingerprint(reality.Fingerprint, reality: true) &&
                    RealityKey(reality.PublicKey, reality.Password) is { } key && ServerValidator.IsRawKey(key, 32) &&
                    ServerValidator.IsValidRealityShortId(reality.ShortId) &&
                    (string.IsNullOrEmpty(reality.SpiderX) || reality.SpiderX.StartsWith('/'));
            default:
                return false;
        }
    }

    // Xray v26.11.9 also accepts named uTLS presets outside the editor's short list.
    internal static bool IsValidFingerprint(string? fingerprint, bool reality)
    {
        if (string.IsNullOrEmpty(fingerprint)) return true;
        var name = fingerprint.ToLowerInvariant();
        if (name is "unsafe" or "hellogolang") return !reality;
        return Constants.Fingerprints.Contains(name) || name is
            "randomizednoalpn" or "hellorandomized" or "hellorandomizedalpn" or "hellorandomizednoalpn" or
            "hellofirefox_auto" or "hellofirefox_55" or "hellofirefox_56" or "hellofirefox_63" or "hellofirefox_65" or
            "hellofirefox_99" or "hellofirefox_102" or "hellofirefox_105" or "hellofirefox_120" or "hellofirefox_148" or
            "hellochrome_auto" or "hellochrome_58" or "hellochrome_62" or "hellochrome_70" or "hellochrome_72" or
            "hellochrome_83" or "hellochrome_87" or "hellochrome_96" or "hellochrome_100" or "hellochrome_102" or
            "hellochrome_106_shuffle" or "hellochrome_120" or "hellochrome_131" or "hellochrome_133" or "hellochrome_155" or
            "hellochrome_100_psk" or "hellochrome_112_psk_shuf" or "hellochrome_114_padding_psk_shuf" or
            "hellochrome_115_pq" or "hellochrome_115_pq_psk" or "hellochrome_120_pq" or "helloandroid_11_okhttp" or
            "helloios_auto" or "helloios_11_1" or "helloios_12_1" or "helloios_13" or "helloios_14" or
            "helloedge_auto" or "helloedge_85" or "helloedge_106" or "hellosafari_auto" or "hellosafari_16_0" or
            "hellosafari_26_3" or "hello360_auto" or "hello360_7_5" or "hello360_11_0" or "helloqq_auto" or "helloqq_11_1";
    }
}
