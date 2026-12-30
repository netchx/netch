using System.Text.Json.Serialization;
using Netch.Models;
using Netch.Servers;

namespace Netch;

// Both the editor and the polymorphic server converter use these generated constructors.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Setting))]
[JsonSerializable(typeof(Server))]
[JsonSerializable(typeof(HttpServer))]
[JsonSerializable(typeof(SocksServer))]
[JsonSerializable(typeof(ShadowsocksServer))]
[JsonSerializable(typeof(ShadowsocksRServer))]
[JsonSerializable(typeof(VLESSServer))]
[JsonSerializable(typeof(Hysteria2Server))]
[JsonSerializable(typeof(TrojanServer))]
[JsonSerializable(typeof(VMessServer))]
[JsonSerializable(typeof(WireGuardServer))]
[JsonSerializable(typeof(TUICServer))]
[JsonSerializable(typeof(AnyTLSServer))]
[JsonSerializable(typeof(NaiveServer))]
[JsonSerializable(typeof(MASQUEServer))]
[JsonSerializable(typeof(ShadowTLSServer))]
[JsonSerializable(typeof(SSHServer))]
[JsonSerializable(typeof(TrustTunnelServer))]
[JsonSerializable(typeof(MieruServer))]
[JsonSerializable(typeof(ShadowQUICServer))]
[JsonSerializable(typeof(AmneziaWGServer))]
[JsonSerializable(typeof(ExternalCliServer))]
internal partial class NodeJson : JsonSerializerContext;
