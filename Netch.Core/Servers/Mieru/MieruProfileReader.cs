using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Netch.Models;
using Netch.Utils;
using ProtoBuf;

namespace Netch.Servers;

// Wire numbers follow mieru/pkg/appctl/proto/{clientcfg,base}.proto. Only read
// outbound profiles. Listener, RPC and local proxy credentials are never applied.
internal static class MieruProfileReader
{
    [ProtoContract]
    private sealed class Config
    {
        [ProtoMember(1)] public List<byte[]> Profiles { get; } = [];
    }

    [ProtoContract]
    private sealed class Profile
    {
        [ProtoMember(1)] public string Name { get; set; } = "";
        [ProtoMember(2)] public User? User { get; set; }
        [ProtoMember(3)] public List<byte[]> Servers { get; } = [];
        [ProtoMember(4)] public int? Mtu { get; set; }
        [ProtoMember(5)] public Multiplexing? Multiplexing { get; set; }
        [ProtoMember(6)] public int Handshake { get; set; }
        // These are embedded messages. Keep occurrences in wire order so unknown fields survive merging.
        [ProtoMember(7)] public List<byte[]> TrafficPatternParts { get; } = [];
        [ProtoMember(8)] public List<byte[]> DialerParts { get; } = [];
    }

    [ProtoContract]
    private sealed class User
    {
        [ProtoMember(1)] public string Name { get; set; } = "";
        [ProtoMember(2)] public string Password { get; set; } = "";
    }

    [ProtoContract]
    private sealed class Multiplexing
    {
        [ProtoMember(1)] public int Level { get; set; }
    }

    [ProtoContract]
    private sealed class Endpoint
    {
        [ProtoMember(1)] public string Ip { get; set; } = "";
        [ProtoMember(2)] public string Domain { get; set; } = "";
        [ProtoMember(3)] public List<byte[]> Bindings { get; } = [];
    }

    [ProtoContract]
    private sealed class Binding
    {
        [ProtoMember(1)] public int Port { get; set; }
        [ProtoMember(2)] public int Transport { get; set; }
        [ProtoMember(3)] public string Range { get; set; } = "";
    }

    internal static List<Server> Parse(string encoded, NodeImportIssues? issues, int line)
    {
        var parts = encoded.Split('#', 2);
        var bytes = ShareLink.DecodeBase64Bytes(Utils.Utils.UrlDecode(parts[0]));
        var config = Read<Config>(bytes);
        var remark = parts.Length == 2 ? Utils.Utils.UrlDecode(parts[1]) : "";
        var nodes = new List<Server>();

        // Decode repeated messages independently: a malformed binding or profile
        // must not hide the other servers in the same link.
        void Each(List<byte[]> values, string field, Action<byte[]> add)
        {
            if (values.Count == 0)
                throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, field, "Empty Mieru profile or endpoint.");
            for (var i = 0; i < values.Count; i++)
            {
                try { add(values[i]); }
                catch (SubscriptionParseException e)
                {
                    issues?.Record($"Mieru line {line}, {field}", i + 1, "Mieru", e);
                }
            }
        }

        Each(config.Profiles, "profile", data =>
        {
            var profile = Read<Profile>(data);
            if (profile.DialerParts.Any(part => part.Length > 0))
                throw new SubscriptionParseException(SubscriptionIssueKind.UnsupportedOption, "dialer", "Mieru proxy chaining is unsupported.");
            if (profile.User is not { Name.Length: > 0, Password.Length: > 0 } user)
                throw new SubscriptionParseException(SubscriptionIssueKind.MissingField, "user", "Mieru requires a username and a usable password.");
            byte[] pattern = profile.TrafficPatternParts switch
            {
                [] => [],
                [var single] => single,
                var fragments => fragments.SelectMany(part => part).ToArray()
            };
            var extra = new ProtocolExtraItem
            {
                MieruProfile = profile.Name,
                MieruMtu = profile.Mtu,
                MieruMultiplexing = (profile.Multiplexing?.Level ?? 0) switch
                {
                    0 => null, 1 => "MULTIPLEXING_OFF", 2 => "MULTIPLEXING_LOW",
                    3 => "MULTIPLEXING_MIDDLE", 4 => "MULTIPLEXING_HIGH",
                    _ => throw MieruUtil.Invalid("multiplexing", "Unknown Mieru multiplexing level.")
                },
                MieruHandshakeMode = profile.Handshake switch
                {
                    0 => null, 1 => "HANDSHAKE_STANDARD", 2 => "HANDSHAKE_NO_WAIT",
                    _ => throw MieruUtil.Invalid("handshake-mode", "Unknown Mieru handshake mode.")
                },
                MieruTrafficPattern = pattern.Length > 0 ? Convert.ToBase64String(pattern) : null
            };
            Each(profile.Servers, "server", server =>
            {
                var endpoint = Read<Endpoint>(server);
                var host = endpoint.Domain.IsNotEmpty() ? endpoint.Domain : endpoint.Ip;
                if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
                    throw MieruUtil.Invalid("server", "Invalid Mieru server address.");
                var name = remark.IsNotEmpty() ? remark : profile.Name;
                if (profile.Servers.Count > 1) name = $"{name} · {host}";
                Each(endpoint.Bindings, "binding", binding =>
                {
                    var pair = Read<Binding>(binding);
                    if (pair.Port != 0 && pair.Range.IsNotEmpty())
                        throw MieruUtil.Invalid("port", "Mieru binding cannot have a port and a range.");
                    var port = pair.Range.IsNotEmpty() ? pair.Range : pair.Port.ToString(CultureInfo.InvariantCulture);
                    var protocol = pair.Transport switch
                    {
                        1 => "UDP", 2 => "TCP", _ => throw MieruUtil.Invalid("protocol", "Unknown Mieru protocol.")
                    };
                    nodes.Add(MieruUtil.CreateNode(host.Trim('[', ']'), user.Name, user.Password, name, extra,
                        port, protocol, endpoint.Bindings.Count > 1));
                });
            });
        });
        return nodes;
    }

    private static T Read<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>(byte[] data)
    {
        try { return Serializer.Deserialize<T>(data.AsMemory()); }
        catch (Exception e) when (e is ProtoException or IOException or OverflowException or ArgumentException or InvalidOperationException)
        {
            throw new SubscriptionParseException(SubscriptionIssueKind.InvalidFormat, "protobuf", "Malformed Mieru configuration.");
        }
    }
}
