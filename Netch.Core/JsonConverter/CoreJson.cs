using System.Text.Json;
using System.Text.Json.Serialization;
using Netch.Models;
using Netch.Models.GitHubRelease;
using Netch.Services;

namespace Netch;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Controllers.WDSocksRules))]
[JsonSerializable(typeof(Controllers.WDSocksCommand))]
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

    // A case collision must not turn an arbitrary entry into an update or replacement baseline.
    internal static Dictionary<string, T> RestoreCacheIndex<T>(Dictionary<string, T>? source, T? conflictValue = null) where T : class
    {
        var result = new Dictionary<string, T>(source?.Count ?? 0, StringComparer.OrdinalIgnoreCase);
        if (source == null)
            return result;

        HashSet<string>? conflicts = null;
        foreach (var (key, value) in source)
        {
            if (value == null || (!result.TryAdd(key, value) && !Equals(result[key], value)))
                (conflicts ??= new(StringComparer.OrdinalIgnoreCase)).Add(key);
        }
        if (conflicts != null)
        {
            foreach (var key in conflicts)
            {
                if (conflictValue == null)
                    result.Remove(key);
                else
                    result[key] = conflictValue;
            }
        }
        return result;
    }
}
