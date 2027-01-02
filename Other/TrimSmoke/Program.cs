using System.Management;
using System.Text.Json;
using Microsoft.Win32.TaskScheduler;
using WindowsFirewallHelper;
using Netch;
using Netch.App.Services;
using Netch.Enums;
using Netch.Models;
using Netch.Models.Modes.WebProxyMode;
using Netch.Servers;
using Netch.Services;
using Netch.Utils;
using QRCoder;

// The runner starts us in a disposable directory with the linked runtime and synthetic data only.
static void Check(bool ok, string scenario)
{
    if (!ok)
        throw new InvalidOperationException(scenario);
}

Check(Path.GetDirectoryName(typeof(object).Assembly.Location) == Global.NetchDir &&
      Path.GetDirectoryName(typeof(JsonSerializer).Assembly.Location) == Global.NetchDir,
    "The probe loaded a shared runtime instead of the published runtime.");

Bootstrap.PrepareDataDirectories();
i18N.Load("zh-CN");
Check(i18N.LangCode == "zh-CN" && i18N.Data.Count > 0, "Built-in translations");

var settings = new Setting { OutboundDNS = "9.9.9.9" };
settings.Subscription.Add(new Subscription { Remark = "test", Link = "https://example.org/" });
foreach (var util in ServerEditorHelper.GetOrderedProtocols())
{
    var server = ServerEditorHelper.CreateDefault(util);
    Check(server.GetType() == util.ServerType, util.TypeName);
    server.Address = "node.example";
    server.Port = 8888;
    settings.Server.Add(server);
}
Check(settings.Server.Count == Enum.GetValues<EConfigType>().Length, "Protocol registration");
await Configuration.WriteSettingsAsync(settings);
var saved = await Configuration.LoadSettingsAsync(Configuration.FileFullName);
Check(saved.OutboundDNS == settings.OutboundDNS && saved.Subscription.Single().Remark == "test" &&
      saved.Server.Count == settings.Server.Count, "Settings round trip");
for (var i = 0; i < saved.Server.Count; i++)
    Check(saved.Server[i].GetType() == settings.Server[i].GetType() && saved.Server[i].Id == settings.Server[i].Id &&
          saved.Server[i].Address == "node.example" && saved.Server[i].Port == 8888, "Saved protocol");

var modes = ModeService.ReadModes(Path.GetFullPath("mode"));
Check(modes.Count > 0 && modes.Count == int.Parse(args[0]), "Bundled modes");
foreach (var mode in modes)
    Check(ModeHelper.SerializeMode(mode).Length > 0, mode.FullName);
// Exercise the shipped C++ matcher in the trimmed host with no NF binaries.
var processModes = modes.OfType<Netch.Models.Modes.ProcessMode.Redirector>().ToArray();
Global.Settings.Redirector.Driver = ProcessDriver.WinDivert;
foreach (var mode in processModes)
{
    ModeHelper.CompleteSceneDefaults(mode);
    ProcessDriverPolicy.ValidateEditorRules(mode);
}
Global.Settings.Redirector.Driver = ProcessDriver.NF;
Check(processModes.Length > 0, "No bundled process modes");
Console.WriteLine($"WinDivert editor validated {processModes.Length}/{processModes.Length} process modes without NF.");
var pac = PacScriptBuilder.BuildPacScript(new WebProxyMode { PacPreset = PacRulePreset.CustomRulesOnly, Handle = ["example.org"] });
Check(pac.Contains("example.org"), "PAC rules");
var state = new SystemProxyRecoveryState(new SystemProxySnapshot(3, "example.org:7890", "local", ""), "Global", "127.0.0.1:2801");
SystemProxyStateStore.SaveState(state);
Check(JsonSerializer.Deserialize(File.ReadAllText(SystemProxyStateStore.DefaultStatePath), CoreJson.Local.SystemProxyRecoveryState) == state,
    "System proxy snapshot");

var socks = new SocksServer("node.example", 1080);
Check(ShareLink.ParseText(ShareLink.GetNetchLink(socks)).Single().Port == 1080, "Netch link");
Check(ShareLink.ParseText("proxies:\n  - {name: Example, type: socks5, server: node.example, port: 1080}").Single().Port == 1080, "Clash YAML");
const string mieru = "mieru://CjIKAm9rEgoKBGRlbW8SAnB3OgIIARoUEgxub2RlLmV4YW1wbGUaBAhQEAI6BBoCECo6AA==";
Check(ShareLink.ParseText(mieru).Single().ProtoExtra.MieruTrafficPattern == "CAEaAhAq", "Mieru messages");
Check(PngByteQRCodeHelper.GetQRCode(mieru, QRCodeGenerator.ECCLevel.L, 6).Length > 0, "QR code");

var mihomo = MihomoConfig.Build(socks, socks.Address, "127.0.0.1", 2801);
var singbox = SingboxController.BuildBatchProbeConfig([("probe", socks)], 2801, "sample");
var xray = V2rayConfigUtils.GenerateClientConfig(new VLESSServer
{
    Address = socks.Address, Port = 443, Password = "12345678-1234-1234-1234-123456789012", Network = "xhttp", Path = "/abc"
}, "127.0.0.1", 2801);
foreach (var config in new object[] { mihomo, singbox, xray })
    Check(JsonSerializer.Serialize(config, ProxyConfigJson.Instance.Object).Contains(socks.Address), "Core config");

Check(JsonSerializer.Deserialize("""{"active":[{"id":37}]}""", CoreJson.Default.ProcessConnectionsDump).Active.Single().Id == 37,
    "Connection snapshot");
Check(JsonSerializer.Deserialize("""{"nextSeq":54,"events":[{"seq":53}]}""", CoreJson.Default.ProcessConnectionEventBatch).NextSeq == 54,
    "Connection events");

var cache = new UpdateCacheStore("data/update-cache.json");
cache.Save(new UpdateCacheState { LastAutoCheckUtc = DateTimeOffset.UtcNow });
Check(cache.Load().LastAutoCheckUtc != null, "Update cache");
_ = new UpdateFeed("data/updates");
using var vector = JsonDocument.Parse(File.ReadAllText("UpdateVector.json"));
var keys = vector.RootElement.GetProperty("public").Deserialize(CoreJson.Default.UpdateKeys);
var envelope = vector.RootElement.GetProperty("update").Deserialize(SignedUpdateJson.Default.SignedEnvelope);
Check(envelope.Verify("update", keys).Stable.Version == "2.3.1", "Signed update fixture");

var modePath = ModeService.Instance.GetRelativePath(modes[0].FullName);
using (var history = new FileStream("data/downloads.json", FileMode.Open, FileAccess.Read, FileShare.None))
using (var pacState = new FileStream(Path.Combine("data/pac", ModeService.ManifestFileName), FileMode.Open, FileAccess.Read, FileShare.None))
using (var ruleState = new FileStream(Path.Combine("mode", ModeService.ManifestFileName), FileMode.Open, FileAccess.Read, FileShare.None))
{
    Check(Downloads.History.Count == 0 && Downloads.LastPacSynchronized == null, "Locked download files");
    Check(Downloads.Origin(modePath) == ModeOrigin.Modified, "Locked mode baseline");
}
Check(Downloads.Origin(modePath) == ModeOrigin.Bundled, "Mode baseline after unlocking");
var conflicting = new ModeRuleManifest
{
    Source = ModeRuleSource.Key,
    Blobs = new() { [modePath.ToUpperInvariant()] = "old", [modePath.ToLowerInvariant()] = "new" }
};
Check(Downloads.Origin(modePath, conflicting) == ModeOrigin.Modified, "Ambiguous mode baseline");
Check(Downloads.History.Single().Version == "sample" && Downloads.LastPacSynchronized != null, "Download history and PAC state");
Check(Downloads.InstalledPacVersion(PacRulePreset.GfwList, new PacRuleStatus(true, null, true, null, 0)) == null,
    "Legacy PAC state without versions");

// Exercise COM activation without changing DNS, registering a task or modifying firewall rules.
using (var adapter = new ManagementClass("Win32_NetworkAdapterConfiguration"))
using (var input = adapter.GetMethodParameters("SetDNSServerSearchOrder"))
    Check(input != null, "WMI DNS method");
using (var task = TaskService.Instance.NewTask())
{
    task.Triggers.Add(new LogonTrigger());
    task.Actions.Add(new ExecAction(Global.NetchExecutable));
    Check(task.Actions.Count == 1, "Task Scheduler");
}
if (FirewallWAS.IsLocallySupported)
    Check(FirewallManager.Instance.Rules != null, "Firewall COM");

File.WriteAllText("passed.txt", $"Trim smoke passed with {saved.Server.Count} protocols and {modes.Count} modes.");
