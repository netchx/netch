using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Netch.Enums;
using Netch.JsonConverter;
using Netch.Models;
using Netch.Services;

namespace Netch.Utils;

public static class Configuration
{
    /// <summary>
    ///     数据目录
    /// </summary>
    public static string DataDirectoryFullName => Path.Combine(Global.NetchDir, "data");

    public static string FileFullName => Path.Combine(DataDirectoryFullName, FileName);

    private static string BackupFileFullName => Path.Combine(DataDirectoryFullName, BackupFileName);

    private const string FileName = "settings.json";

    private const string BackupFileName = "settings.json.bak";

    private static readonly AsyncLock _lock = new();

    private static readonly JsonSerializerOptions JsonSerializerOptions = Global.NewCustomJsonSerializerOptions();

    static Configuration()
    {
        JsonSerializerOptions.Converters.Add(new ServerConverterWithTypeDiscriminator());
        JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    }

    public static async Task LoadAsync()
    {
        try
        {
            if (!File.Exists(FileFullName))
            {
                await SaveAsync();
                return;
            }

            await using var _ = await _lock.EnterAsync();

            if (await LoadCoreAsync(FileFullName))
                return;

            Log.Information("Load backup configuration \"{FileName}\"", BackupFileFullName);
            if (await LoadCoreAsync(BackupFileFullName))
                return;

            var preservedFiles = new[] { FileFullName, BackupFileFullName }
                .Select(PreserveCorruptFile)
                .Where(path => path != null)
                .ToArray();
            var preservedMessage = preservedFiles.Length == 0
                ? string.Empty
                : $"\nPreserved files:\n{string.Join("\n", preservedFiles)}";
            throw new InvalidDataException($"Both configuration files are invalid.{preservedMessage}");
        }
        catch (Exception e)
        {
            Log.Error(e, "Load configuration failed");
            // Native message box: the core cannot depend on a UI framework, and no window exists yet.
            Windows.Win32.PInvoke.MessageBox(Windows.Win32.Foundation.HWND.Null,
                $"Netch could not load its configuration. The original files were preserved when possible.\n\n{e.Message}",
                "Netch configuration error",
                Windows.Win32.UI.WindowsAndMessaging.MESSAGEBOX_STYLE.MB_OK | Windows.Win32.UI.WindowsAndMessaging.MESSAGEBOX_STYLE.MB_ICONERROR);
            Environment.Exit(-1);
        }
    }

    private static string? PreserveCorruptFile(string filename)
    {
        if (!File.Exists(filename))
            return null;

        var preservedName = $"{filename}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        try
        {
            File.Move(filename, preservedName);
            return preservedName;
        }
        catch (Exception e)
        {
            Log.Error(e, "Preserve corrupt configuration file \"{FileName}\" failed", filename);
            return null;
        }
    }

    private static async ValueTask<bool> LoadCoreAsync(string filename)
    {
        try
        {
            Setting settings;

            await using (var fs = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true))
            {
                settings = (await JsonSerializer.DeserializeAsync<Setting>(fs, JsonSerializerOptions))!;
            }

            CheckSetting(settings);
            Global.Settings = settings;
            return true;
        }
        catch (Exception e)
        {
            Log.Error(e, "Load configuration file \"{FileName}\" error ", filename);
            return false;
        }
    }

    internal static void CheckSetting(Setting settings)
    {
        settings.Profiles.RemoveAll(p => p.ServerRemark == string.Empty || p.ModeRemark == string.Empty);

        settings.CustomSubscriptionUserAgents ??= [];
        settings.CustomSubscriptionUserAgents.RemoveAll(entry =>
            string.IsNullOrWhiteSpace(entry?.Name) || string.IsNullOrWhiteSpace(entry.Value));

        if (settings.Subscription != null)
        {
            foreach (var sub in settings.Subscription)
            {
                sub.Remark = (sub.Remark ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(sub.UserAgent))
                    sub.UserAgent = "";
            }
        }

        var subscriptionRemarks = (settings.Subscription ?? [])
            .Select(sub => sub.Remark)
            .Where(remark => remark.Length > 0 && !NodeGroupHelper.IsManualGroup(remark))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (settings.Server != null)
        {
            // SceneService resolves the first node with a given ID. Retain that binding
            // when repairing duplicate IDs imported by older subscription readers.
            var serverIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var server in settings.Server)
            {
                if (string.IsNullOrWhiteSpace(server.Id) || !serverIds.Add(server.Id))
                {
                    server.Id = Guid.NewGuid().ToString("N");
                    serverIds.Add(server.Id);
                }
                server.Group = NodeGroupHelper.NormalizeGroup(server.Group);
                if (server.IsSub && (NodeGroupHelper.IsManualGroup(server.Group) || !subscriptionRemarks.Contains(server.Group)))
                    server.IsSub = false;
                // Older Xray profiles stored all HTTP paths in one comma-separated field.
                // New imports keep a literal primary path and store alternatives separately.
                if (server.Path?.Contains(',') == true && server.ProtoExtra is { TcpHttpExtraPaths: null } &&
                    SubscriptionTransport.IsTcpHttp(server))
                {
                    var paths = server.Path.Split(',');
                    server.Path = paths[0];
                    server.ProtoExtra.TcpHttpExtraPaths = string.Join("\n", paths.Skip(1));
                }
            }
        }

        if (settings.Scenes != null)
        {
            foreach (var scene in settings.Scenes)
            {
                scene.Icon = SceneIcon.NormalizeKey(scene.Icon);
                scene.NormalizeModes();
            }
        }

        CustomCoreHelper.NormalizeAll(settings);

        if (settings.Profiles.Any(p => settings.Profiles.Any(p1 => p1 != p && p1.Index == p.Index)))
            for (var i = 0; i < settings.Profiles.Count; i++)
                settings.Profiles[i].Index = i;

        // The original defaults used TCP DNS for both split-DNS upstreams.
        // Migrate only those untouched defaults; explicitly customized DNS
        // transports remain unchanged.
        settings.AioDNS ??= new();
        var legacyChinaDns = $"tcp://{Constants.DefaultCNPrimaryDNS}:53";
        var legacyOtherDns = $"tcp://{Constants.DefaultPrimaryDNS}:53";
        if (string.Equals(settings.AioDNS.ChinaDNS, legacyChinaDns, StringComparison.OrdinalIgnoreCase))
            settings.AioDNS.ChinaDNS = $"udp://{Constants.DefaultCNPrimaryDNS}:53";
        if (string.Equals(settings.AioDNS.OtherDNS, legacyOtherDns, StringComparison.OrdinalIgnoreCase))
            settings.AioDNS.OtherDNS = $"udp://{Constants.DefaultPrimaryDNS}:53";

        settings.AioDNS.ChinaDNS = DnsEndpoint.Normalize(settings.AioDNS.ChinaDNS, $"udp://{Constants.DefaultCNPrimaryDNS}:53");
        settings.AioDNS.OtherDNS = DnsEndpoint.Normalize(settings.AioDNS.OtherDNS, $"udp://{Constants.DefaultPrimaryDNS}:53");
        settings.AioDNS.CustomChinaDns = EndpointPresetHelper.NormalizeCustomList(
            settings.AioDNS.CustomChinaDns,
            Constants.AioDnsChinaPresets,
            raw => DnsEndpoint.TryParse(raw, out var ep) ? ep.Normalized : null);
        settings.AioDNS.CustomOtherDns = EndpointPresetHelper.NormalizeCustomList(
            settings.AioDNS.CustomOtherDns,
            Constants.AioDnsOtherPresets,
            raw => DnsEndpoint.TryParse(raw, out var ep) ? ep.Normalized : null);

        settings.CustomOutboundDns = EndpointPresetHelper.NormalizeCustomList(
            settings.CustomOutboundDns,
            Constants.OutboundDnsPresets,
            DnsEndpoint.NormalizeOutbound);

        settings.CustomDelayTestUrls = EndpointPresetHelper.NormalizeCustomList(
            settings.CustomDelayTestUrls,
            Constants.DelayTestUrlPresets,
            raw => Uri.TryCreate(raw, UriKind.Absolute, out var parsed) &&
                   (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
                ? raw
                : null);

        settings.CustomStunServers = EndpointPresetHelper.NormalizeCustomList(
            settings.CustomStunServers,
            Socks5ServerTestUtils.GetStunPresetEndpoints(),
            raw => EndpointPresetHelper.TryParseStunEndpoint(raw, out var host, out var port)
                ? EndpointPresetHelper.FormatStunEndpoint(host, port)
                : null);

        settings.GitHubMirror = GitHubRateLimitPolicy.TryNormalizeHttpsUrl(settings.GitHubMirror, out var normalizedMirror)
            ? normalizedMirror
            : string.Empty;
        if (settings.DownloadChannel is DownloadChannel.GitHubMirror or DownloadChannel.Auto && settings.GitHubMirror.Length == 0)
            settings.GitHubMirror = Constants.GitHubMirrorPresets[0];

        settings.CustomGitHubMirrors = EndpointPresetHelper.NormalizeCustomList(
            settings.CustomGitHubMirrors,
            Constants.GitHubMirrorPresets,
            raw => GitHubRateLimitPolicy.TryNormalizeHttpsUrl(raw, out var norm) ? norm : null);
        if (settings.GitHubMirror.Length > 0)
            EndpointPresetHelper.RecordCustomValue(settings.CustomGitHubMirrors, Constants.GitHubMirrorPresets, settings.GitHubMirror);

        if (settings.AutoCheckUpdateIntervalHours < 0)
        {
            settings.AutoCheckUpdateIntervalHours = settings.CheckUpdateWhenOpened
                ? Constants.DefaultAutoCheckUpdateIntervalHours
                : 0;
        }
        else if (!Constants.AutoCheckUpdateIntervals.Contains(settings.AutoCheckUpdateIntervalHours))
        {
            settings.AutoCheckUpdateIntervalHours = settings.AutoCheckUpdateIntervalHours <= 0
                ? 0
                : Constants.AutoCheckUpdateIntervals.Where(h => h > 0)
                    .OrderBy(h => Math.Abs(h - settings.AutoCheckUpdateIntervalHours))
                    .First();
        }
        settings.CheckUpdateWhenOpened = settings.AutoCheckUpdateIntervalHours > 0;

        settings.WebProxy ??= new();
        if (settings.WebProxy.PacPort == 0)
            settings.WebProxy.PacPort = 2803;
        if (string.IsNullOrWhiteSpace(settings.WebProxy.DefaultBypass))
            settings.WebProxy.DefaultBypass = WebProxyConfig.DefaultBypassValue;

        if (ModeRuleSource.IsLegacy(settings) && settings.ModeBranch == "main")
            settings.ModeBranch = ModeRuleSource.Branch;

        NormalizeDelaySettings(settings);
    }

    public static void NormalizeDelaySettings(Setting settings)
    {
        if (settings.DelayTestConfigVersion is null or < 1)
        {
            if (settings.DetectionTick == 10)
                settings.DetectionTick = 0;

            if (!settings.ServerTCPing)
                settings.DelayTestMode = DelayTestMode.ICMPing;

            settings.DelayTestConfigVersion = 1;
        }

        if (!Enum.IsDefined(settings.DelayTestMode))
            settings.DelayTestMode = DelayTestMode.Hybrid;

        if (settings.DetectionTick < 0)
            settings.DetectionTick = 0;
        else if (settings.DetectionTick > 0)
            settings.DetectionTick = Math.Clamp(settings.DetectionTick, 10, 86400);

        settings.DelayTestTimeout = Math.Clamp(settings.DelayTestTimeout, Constants.MinDelayTestTimeout, Constants.MaxDelayTestTimeout);

        if (string.IsNullOrWhiteSpace(settings.DelayTestUrl) ||
            !Uri.TryCreate(settings.DelayTestUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            settings.DelayTestUrl = Constants.DefaultDelayTestUrl;
        }
        else
        {
            settings.DelayTestUrl = settings.DelayTestUrl.Trim();
        }
    }

    /// <summary>
    ///     保存配置
    /// </summary>
    public static Task SaveAsync() => SaveAsync(throwOnError: false);

    public static Task SaveAsync(bool throwOnError) => SaveAsync(Global.Settings, throwOnError);

    public static async Task SaveAsync(Setting settings, bool throwOnError)
    {
        // Explicit saves must wait for a concurrent subscription write instead of silently losing the edit.
        if (!throwOnError && _lock.IsLockHeld)
            return;

        try
        {
            await using var _ = await _lock.EnterAsync();
            await WriteSettingsAsync(settings);
        }
        catch (Exception e)
        {
            Log.Error(e, "Save Configuration error");
            if (throwOnError)
                throw;
        }
    }

    internal static ValueTask<AsyncLock.Releaser> BeginChangeAsync() => _lock.EnterAsync();

    public static async Task ApplyChangeAsync(Action apply, Action restore)
    {
        await using var _ = await BeginChangeAsync();
        try
        {
            apply();
            await WriteSettingsAsync(Global.Settings);
        }
        catch
        {
            try { restore(); }
            catch (Exception e) { Log.Warning(e, "Could not restore settings"); }
            throw;
        }
    }

    internal static async Task WriteSettingsAsync(Setting settings)
    {
        Log.Verbose("Save Configuration");
        Directory.CreateDirectory(DataDirectoryFullName);
        var tempFile = FileFullName + ".tmp";
        await using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
        {
            await JsonSerializer.SerializeAsync(fileStream, settings, JsonSerializerOptions);
        }

        await EnsureConfigFileExistsAsync();
        File.Replace(tempFile, FileFullName, BackupFileFullName);
    }

    private static async ValueTask EnsureConfigFileExistsAsync()
    {
        if (!File.Exists(FileFullName))
        {
            await using var fs = new FileStream(FileFullName, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, true);
        }
    }
}
