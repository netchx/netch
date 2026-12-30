using System.Text.Json;
using System.Text.Json.Serialization;
using Netch.Models;
using Netch.Models.GitHubRelease;
using Netch.Services;

namespace Netch;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ProcessConnectionsDump))]
[JsonSerializable(typeof(ProcessConnectionEventBatch))]
[JsonSerializable(typeof(SystemProxyRecoveryState))]
[JsonSerializable(typeof(ModeRuleManifest))]
[JsonSerializable(typeof(ModeRuleUpgrade.Bundle))]
[JsonSerializable(typeof(ModeRuleUpgrade.UpgradeState))]
[JsonSerializable(typeof(UpdateCacheState))]
[JsonSerializable(typeof(Release))]
[JsonSerializable(typeof(List<Release>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, string>>), TypeInfoPropertyName = "UpdateKeys")]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string[]))]
internal partial class CoreJson : JsonSerializerContext
{
    internal static readonly CoreJson Local = new(Global.NewCustomJsonSerializerOptions());
}
