using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Netch.Servers;

namespace Netch;

// Explicit runtime shapes for the object-valued fields of core and delay-probe configurations.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(V2rayConfig))]
[JsonSerializable(typeof(Dns4Ray))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, object>[]))]
[JsonSerializable(typeof(List<Dictionary<string, object>>))]
[JsonSerializable(typeof(Dictionary<string, string>[]))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(object))]
internal partial class ProxyConfigJson : JsonSerializerContext
{
    internal static readonly ProxyConfigJson Instance = new(Global.NewCustomJsonSerializerOptions());
}
