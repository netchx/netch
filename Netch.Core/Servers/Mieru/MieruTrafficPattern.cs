using ProtoBuf;

namespace Netch.Servers;

// Only inspect fields checked by mieru v3.40.0 apis/trafficpattern.Validate.
// The original protobuf is passed to the core, including unrecognized fields.
internal static class MieruTrafficPattern
{
    [ProtoContract]
    private sealed class Pattern
    {
        [ProtoMember(3)] public Fragment? TcpFragment { get; set; }
        [ProtoMember(4)] public Nonce? Nonce { get; set; }
        [ProtoMember(5)] public Padding? Padding { get; set; }
        [ProtoMember(6)] public LowEntropy? LowEntropy { get; set; }
    }

    [ProtoContract]
    private sealed class Fragment
    {
        [ProtoMember(2)] public int MaxSleepMs { get; set; }
    }

    [ProtoContract]
    private sealed class Nonce
    {
        [ProtoMember(3)] public int? MinLength { get; set; }
        [ProtoMember(4)] public int? MaxLength { get; set; }
        [ProtoMember(5)] public List<string> HexPrefixes { get; } = [];
    }

    [ProtoContract]
    private sealed class Padding
    {
        [ProtoMember(1)] public int Middle { get; set; }
        [ProtoMember(2)] public int End { get; set; }
    }

    [ProtoContract]
    private sealed class LowEntropy
    {
        [ProtoMember(1)] public int Mode { get; set; }
        [ProtoMember(2)] public int Rotation { get; set; }
    }

    internal static string? Validate(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return null;
        encoded = encoded.Trim();
        const string invalidBase64 = "Mieru traffic pattern must be valid Base64.";
        const string invalidPattern = "Invalid Mieru traffic pattern.";
        // Go's standard Base64 decoder ignores CR/LF, but not spaces or tabs.
        if (encoded.AsSpan().ContainsAny(' ', '\t')) return invalidBase64;
        byte[] data;
        try { data = Convert.FromBase64String(encoded); }
        catch (FormatException) { return invalidBase64; }

        Pattern pattern;
        try { pattern = Serializer.Deserialize<Pattern>(data.AsMemory()); }
        catch (Exception e) when (e is ProtoException or IOException or OverflowException or ArgumentException or InvalidOperationException)
        {
            return invalidPattern;
        }

        if (pattern.TcpFragment?.MaxSleepMs is < 0 or > 100) return invalidPattern;
        if (pattern.Nonce is { } nonce && (nonce.MinLength is < 0 or > 12 || nonce.MaxLength is < 0 or > 12 ||
            nonce.MinLength > nonce.MaxLength ||
            nonce.HexPrefixes.Any(hex => hex.Length > 24 || hex.Length % 2 != 0 || !hex.All(Uri.IsHexDigit))))
            return invalidPattern;
        if (pattern.Padding is { } padding && (padding.Middle is < 0 or > 255 || padding.End is < 0 or > 255))
            return invalidPattern;
        // Rotations use one nibble: right 0–15 or left 1–15 shifted four bits.
        if (pattern.LowEntropy is { } entropy && (entropy.Mode is < 0 or > 4 ||
            entropy.Rotation is < 0 or > 240 || entropy.Rotation > 15 && entropy.Rotation % 16 != 0))
            return invalidPattern;
        return null;
    }
}
