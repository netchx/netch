using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using Netch.Controllers;
using static Netch.App.Helpers.Ui;
using Netch.Enums;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Services;
using Netch.Utils;

namespace Netch.App.Services;

/// <summary>
///     The running scene and its live statistics, shared by the home page and the tray. Lives on the UI
///     thread; core events arrive on other threads and are queued onto it.
/// </summary>
public sealed partial class Session : ObservableObject
{
    public const int RateHistoryLength = 30;

    public static Session Current { get; } = new();

    private readonly Queue<double> _rateHistory = new(Enumerable.Repeat(0d, RateHistoryLength));
    private DispatcherQueue _dispatcher = null!;
    private DispatcherQueueTimer _clock = null!;
    private CancellationTokenSource? _probeCts;
    private Task<string?>? _natTest;
    private TaskCompletionSource? _coreReplacement;
    private DateTime _startedAt;
    private Scene? _resumeScene;
    private ProcessDriver? _resumeDriver;
    private Task _suspending = Task.CompletedTask;
    private CancellationTokenSource? _driverStart;

    [ObservableProperty]
    public partial string? ProtectionNotice { get; private set; }

    private Session()
    {
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(IsBusy), nameof(IsRunning))]
    public partial State State { get; private set; }

    /// <summary>The scene that is running, or was started last.</summary>
    [ObservableProperty]
    public partial Scene? ActiveScene { get; private set; }

    /// <summary>Core progress text while starting, e.g. "Starting sing-box".</summary>
    [ObservableProperty]
    public partial string? Progress { get; private set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    public bool DriverSettingsNeeded { get; private set; }

    public bool CanChangeDriver => IsIdle && !IsBusy && _startingScene == null;

    public Scene? SceneToEdit { get; private set; }

    public string? NodeIdToEdit { get; private set; }

    [ObservableProperty]
    public partial TimeSpan Elapsed { get; private set; }

    /// <summary>HTTP round trip through the proxy in ms; null while testing or after a timeout.</summary>
    [ObservableProperty]
    public partial int? Latency { get; private set; }

    [ObservableProperty]
    public partial bool LatencyTesting { get; private set; }

    [ObservableProperty]
    public partial string? NatResult { get; private set; }

    [ObservableProperty]
    public partial bool NatTesting { get; private set; }

    [ObservableProperty]
    public partial bool TrafficAvailable { get; private set; }

    [ObservableProperty]
    public partial ulong UploadBytes { get; private set; }

    [ObservableProperty]
    public partial ulong TotalBytes { get; private set; }

    [ObservableProperty]
    public partial ulong BytesPerSecond { get; private set; }

    [ObservableProperty]
    public partial ulong UploadBytesPerSecond { get; private set; }

    /// <summary>Bytes per second over the last <see cref="RateHistoryLength" /> seconds, oldest first.</summary>
    public IReadOnlyCollection<double> RateHistory => _rateHistory;

    public bool IsIdle => State is State.Waiting or State.Stopped;

    public bool IsBusy => _coreReplacement != null || State is State.Starting or State.Stopping;

    public bool IsRunning => State == State.Started;

    public event Func<Scene, string, IReadOnlyList<DependencyIssue>, Task<bool>>? DependencyCheckFailed;

    /// <summary>Must run on the UI thread before anything else uses the session.</summary>
    public void Attach(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        WinDivertController.RecoverProtection();
        RefreshProtection();
        _clock = dispatcher.CreateTimer();
        _clock.Interval = TimeSpan.FromSeconds(1);
        _clock.Tick += (_, _) => Elapsed = DateTime.Now - _startedAt;

        AppEvents.StatusReported += text => _dispatcher.TryEnqueue(() =>
        {
            if (IsBusy)
                Progress = text;
        });
        AppEvents.BandwidthAvailabilityChanged += available => _dispatcher.TryEnqueue(() => TrafficAvailable = available);
        AppEvents.BandwidthDirectionsUpdated += (downloaded, uploaded) => _dispatcher.TryEnqueue(() => OnTrafficUpdated(downloaded, uploaded));
        SystemEvents.PowerModeChanged += (_, e) => _dispatcher.TryEnqueue(() => OnPowerModeChanged(e.Mode));
    }

    /// <summary>The active or most recently used scene, with the stored selection as the initial default.</summary>
    public Scene? CurrentScene
    {
        get
        {
            var scenes = SceneService.Scenes;
            if (ActiveScene is { } active && scenes.Contains(active))
                return active;

            var recent = scenes.MaxBy(scene => scene.LastUsed ?? DateTime.MinValue);
            return recent?.LastUsed != null ? recent
                : scenes.Find(scene => scene.Id == Global.Settings.StartupSceneId) ?? recent;
        }
    }

    public Task ToggleAsync(Scene scene) => IsRunning && ActiveScene == scene ? StopAsync() : StartAsync(scene);

    /// <summary>Starts <paramref name="scene" />, stopping the running scene first.</summary>
    public async Task StartAsync(Scene scene)
    {
        if (IsBusy || _preparingCore || App.IsExiting)
            return;

        await StartCoreAsync(scene, prepareOptional: true);
    }

    internal Task StartEditedAsync(Scene original, Scene draft) =>
        !IsRunning || ActiveScene != original || IsBusy || _preparingCore || App.IsExiting
            ? Task.CompletedTask
            : StartCoreAsync(draft, prepareOptional: true, original: original);

    public void ClearError()
    {
        DriverSettingsNeeded = false;
        SceneToEdit = null;
        NodeIdToEdit = null;
        ErrorMessage = null;
    }

    // A download can keep the old connection running. Allow Stop and Cancel while
    // reserving both cards through dependency checks, retries and the final save.
    private Scene? _startingScene;
    internal bool IsSceneLocked(Scene scene) => _startingScene == scene ||
        (ActiveScene == scene && (_startingScene != null || IsBusy));

    private bool _preparingCore;

    private async Task<bool> PrepareOptionalCoreAsync(Server server, IReadOnlyList<Mode>? modes = null,
        Func<Task<bool>>? beforeDisconnect = null)
    {
        if (_preparingCore || App.IsExiting)
            return false;

        _preparingCore = true;
        try
        {
            var release = OptionalCore.ForServer(server);
            if (release == null)
                return true;

            var core = Downloads.Cores.Single(c => c.Name == release.Name);
            var path = Downloads.CorePath(core);
            var present = File.Exists(path);
            var installed = await CoreVersion.InstalledAsync(path);
            var masque = server.ConfigType == EConfigType.MASQUE;
            if (masque && !CoreVersion.SupportsMasque(installed) && !CoreVersion.SupportsMasque(release.Version))
            {
                ErrorMessage = i18N.Translate(CoreVersion.MasqueRequirement);
                await ShowAsync(App.MainWindow?.Content?.XamlRoot, "MASQUE", Text(ErrorMessage));
                return false;
            }

            var missingCompanion = release == OptionalCore.Singbox &&
                (OptionalCore.InstallPending(path) ||
                 server.ConfigType == EConfigType.Naive && !Downloads.CompleteCore(Downloads.CoreFiles(core)));
            if (CoreVersion.IsStable(installed) && (!masque || CoreVersion.SupportsMasque(installed)) && !missingCompanion)
                return true;
            var version = release.RepairVersion(installed);

            // Avoid prompting for a core that cannot serve this mode (e.g. Naive over TUN).
            if (modes != null)
            {
                try { MainController.EnsureUdpCompatibility(server, ModeComposer.Compose(modes).EffectiveModes); }
                catch (MessageException ex)
                {
                    ErrorMessage = ex.Message;
                    return false;
                }
            }

            var body = TF("This node requires {0} {1}. After installation, Netch will continue automatically. You can also install a ZIP from Downloads.",
                "此节点需要 {0} {1}。安装后将自动继续，也可以在下载页从 ZIP 安装。", core.Name, version);
            if (present)
                body += "\n" + T("This will replace the installed core.", "此操作将替换已安装的核心。");
            if (!await ConfirmInMainWindowAsync(T("Install optional core", "安装可选核心"), body,
                    T("Download and continue", "下载并继续")) || App.IsExiting || IsBusy)
                return false;

            if (Downloads.Checking || Downloads.Applying)
                throw new InvalidOperationException(T("A download or update check is in progress. Try again when it finishes.",
                    "正在下载或检查更新，请完成后重试。"));

            var install = Downloads.InstallAsync(core, core.Release(version),
                beforeDisconnect ?? (() => Task.FromResult(false)));
            if (!install.IsCompleted)
                App.MainWindow?.Navigate("Downloads");
            return await install && !App.IsExiting && !IsBusy && Downloads.CompleteCore(Downloads.CoreFiles(core));
        }
        catch (Exception e)
        {
            Log.Warning(e, "Optional core installation failed");
            ErrorMessage = e.Message;
            await ShowAsync(App.MainWindow?.Content?.XamlRoot, T("Installation failed", "安装失败"), Text(e.Message));
            return false;
        }
        finally
        {
            _preparingCore = false;
        }
    }

    internal async Task StartCoreAsync(Scene scene, bool prepareOptional = false, Scene? original = null)
    {
        if (_startingScene != null || App.IsExiting)
            return;

        var target = original ?? scene;
        _startingScene = target;
        OnPropertyChanged(nameof(CanChangeDriver));
        try
        {
            while (true)
            {
                try
                {
                    await StartAttemptAsync(scene, prepareOptional, original);
                    return;
                }
                catch (DependencyException dep)
                {
                    Progress = null;
                    State = State.Stopped;
                    if (App.IsExiting)
                        return;
                    if (DependencyCheckFailed is not { } handler ||
                        !await handler(scene, dep.ScopeTitle, dep.Issues).WaitAsync(App.ExitToken))
                    {
                        ErrorMessage = dep.Message;
                        return;
                    }
                    if (App.IsExiting || !IsIdle || !SceneService.Scenes.Contains(target))
                        return;
                    // Re-resolve the same draft after the dialog. Only a successful start commits it.
                }
            }
        }
        catch (OperationCanceledException) when (App.IsExiting) { }
        finally
        {
            _startingScene = null;
            RefreshProtection();
            OnPropertyChanged(nameof(CanChangeDriver));
        }
    }

    private async Task StartAttemptAsync(Scene scene, bool prepareOptional, Scene? original)
    {
        ClearError();
        var target = original ?? scene;
        var server = SceneService.FindServer(scene);
        var modes = SceneService.FindModes(scene, out var requestedCount);
        if (server == null || requestedCount == 0 || modes.Count != requestedCount)
        {
            SceneToEdit = target;
            ErrorMessage = $"{scene.Name}: " + i18N.Translate(server == null
                ? "The node of this scene no longer exists. Choose another node."
                : requestedCount <= 1
                    ? "The mode of this scene no longer exists. Edit the scene to choose another mode."
                    : "One or more modes in this scene no longer exist. Edit the scene to update its modes.");
            return;
        }

        if (!ModeComposer.ValidateSelection(modes, out var validationError))
        {
            SceneToEdit = target;
            ErrorMessage = $"{scene.Name}: {validationError}";
            return;
        }

        if (ServerValidator.ValidateLegacyMux(server) is { } muxError)
        {
            SceneToEdit = target;
            NodeIdToEdit = server.Id;
            ErrorMessage = $"{scene.Name} · {Helpers.Format.NodeName(server)}: {i18N.Translate(muxError)}";
            return;
        }

        bool UsesRoutes() => scene.HasSceneRoutes || SceneService.RouteGroups(scene, modes).Count > 1;

        // Refuse an unavailable driver before downloading a core, discarding hot rules or
        // disconnecting a working scene. MainController also guards non-UI starts.
        var tracker = ConnectionTrackerService.Instance;
        var hasProcess = modes.Any(m => m.Type == ModeType.ProcessMode);
        var resumeRules = hasProcess && !IsRunning && tracker.CanResumeRules(scene);
        var winDivert = hasProcess && Global.Settings.Redirector.Driver == ProcessDriver.WinDivert;
        if (hasProcess && (Global.Settings.Redirector.Driver != ProcessDriver.NF || WinDivertController.RecoveryPending))
        {
            try
            {
                var routes = UsesRoutes() ? SceneRoutePlan.Build(scene, modes, Global.Settings.Server) : null;
                var composition = ModeComposer.Compose(modes, independentProcessRoutes: routes != null);
                // A different scene must be checked without the previous scene's overrides.
                var pending = resumeRules ? tracker.PendingHotRules : new HotRuleOverlay();
                if (ProcessDriverPolicy.GetStartError(server, composition, routes, pending) is { } error)
                {
                    DriverSettingsNeeded = true;
                    ErrorMessage = $"{scene.Name} · {error}";
                    return;
                }
            }
            catch (Exception e)
            {
                SceneToEdit = target;
                ErrorMessage = $"{scene.Name} · {e.Message}";
                return;
            }
        }

        if (prepareOptional)
        {
            var previous = (ActiveScene, State);
            var originalRoutes = target.Duplicate(target.Name);
            var originalModes = target.GetEffectiveModeIds();
            var stoppedForInstall = false;

            bool SelectionCurrent() =>
                SceneService.Scenes.Contains(target) && target.HasSameRoutes(originalRoutes) &&
                ReferenceEquals(SceneService.FindServer(scene), server) &&
                SceneService.FindModes(scene, out var count).SequenceEqual(modes) && count == requestedCount;

            async Task<bool> ConfirmSwitchAsync()
            {
                if (App.IsExiting || IsBusy || previous != (ActiveScene, State) || !SelectionCurrent())
                    return false;
                if (IsRunning && ConnectionTrackerService.Instance.HasUnsavedHotRules)
                {
                    if (!await HotRulePersistence.ConfirmBeforeLeaveAsync() || App.IsExiting || IsBusy ||
                        previous != (ActiveScene, State) || ConnectionTrackerService.Instance.HasUnsavedHotRules)
                        return false;

                    // Saving an overlay can reload modes and change the active scene's mode IDs.
                    if (original != null && originalModes.SequenceEqual(scene.GetEffectiveModeIds(), StringComparer.OrdinalIgnoreCase))
                    {
                        scene.HotRuleModeId = original.HotRuleModeId;
                        scene.SetModeIds(original.GetEffectiveModeIds());
                    }
                    modes = SceneService.FindModes(scene, out requestedCount);
                    if (!SelectionCurrent() || modes.Count == 0 || !ModeComposer.ValidateSelection(modes, out _))
                    {
                        ErrorMessage = T("The scene changed. Start it again.", "场景已更改，请重新启动。");
                        return false;
                    }
                }
                return true;
            }

            async Task<bool> BeforeDisconnectAsync()
            {
                stoppedForInstall = await ConfirmSwitchAsync();
                return stoppedForInstall;
            }

            if ((!UsesRoutes() && !await PrepareOptionalCoreAsync(server, modes, BeforeDisconnectAsync)) || App.IsExiting || IsBusy)
                return;
            if (!SelectionCurrent())
            {
                ErrorMessage = T("The scene changed. Start it again.", "场景已更改，请重新启动。");
                return;
            }
            if (stoppedForInstall)
            {
                if (State != State.Stopped || ActiveScene != previous.ActiveScene)
                    return;
            }
            else if (!await ConfirmSwitchAsync())
                return;
        }

        SceneRoutePlan? plan = null;
        if (UsesRoutes())
        {
            try { plan = SceneRoutePlan.Build(scene, modes, Global.Settings.Server); }
            catch (Exception e)
            {
                SceneToEdit = target;
                ErrorMessage = $"{scene.Name} · {e.Message}";
                return;
            }
        }
        if (IsRunning)
            await StopCoreAsync();

        if (tracker.HasUnsavedHotRules && !resumeRules)
        {
            if (!await ConfirmInMainWindowAsync(T("Unsaved session rules", "有未保存的临时规则"),
                    T("Discard the previous session's temporary rules and connect to this scene?",
                        "放弃上一场景未保存的临时规则并连接当前场景？"),
                    T("Discard and connect", "放弃并连接"), defaultCancel: true) ||
                App.IsExiting || !IsIdle || !SceneService.Scenes.Contains(target))
                return;
            tracker.DiscardHotRules();
        }

        ActiveScene = target;

        State = State.Starting;
        using var driverStart = winDivert ? CancellationTokenSource.CreateLinkedTokenSource(App.ExitToken) : null;
        _driverStart = driverStart;
        try
        {
            await MainController.StartAsync(server, modes, plan, driverStart?.Token ?? default);
        }
        catch (OperationCanceledException) when (driverStart?.IsCancellationRequested == true)
        {
            Progress = null;
            State = State.Stopped;
            return;
        }
        catch (Exception e) when (e is not DependencyException)
        {
            Progress = null;
            State = State.Stopped;
            ErrorMessage = $"{scene.Name} · {Helpers.Format.NodeName(server)}: {e.Message}";
            return;
        }
        finally { _driverStart = null; }

        if (original != null)
            original.ApplyEdits(scene);
        target.LastUsed = DateTime.Now;
        if (original == null)
            Configuration.SaveAsync().Forget();
        else
        {
            try { await Configuration.SaveAsync(throwOnError: true); }
            catch (Exception e)
            {
                Log.Warning(e, "Could not persist the running scene");
                ErrorMessage = T("Could not save the scene. Check the configuration file and try again.",
                    "无法保存场景，请检查配置文件后重试。");
            }
        }
        var helper = MainController.WinDivert;
        if (winDivert && (helper?.IsRunning != true || App.IsExiting || driverStart?.IsCancellationRequested == true))
        {
            await MainController.StopAsync();
            State = State.Stopped;
            Progress = null;
            if (!App.IsExiting)
                ErrorMessage = i18N.Translate("WDSocks exited unexpectedly.");
            return;
        }
        Progress = null;
        ResetStatistics();
        _startedAt = DateTime.Now;
        Elapsed = TimeSpan.Zero;
        _clock.Start();
        if (!WinDivertController.RecoveryPending)
            ProtectionNotice = null;
        State = State.Started;

        Task.Run(Bandwidth.NetTrafficAsync).Forget();

        _probeCts = new CancellationTokenSource();
        var token = _probeCts.Token;
        TestLatencyAsync(token).Forget();
        if (modes.Any(mode => mode is not Models.Modes.WebProxyMode.WebProxyMode))
            TestNatAsync(token).Forget();
        if (plan == null)
            PingNodeAsync(server, token).Forget();
        if ((plan != null || helper != null) && MainController.ServerController is Guard core)
            WatchCoreAsync(core, token).Forget();
        if (helper != null)
            WatchWinDivertAsync(helper, token).Forget();
    }

    private async Task WatchWinDivertAsync(WinDivertController helper, CancellationToken token)
    {
        try
        {
            await helper.ForwardingEnded.WaitAsync(token);
            if (token.IsCancellationRequested || !IsRunning || MainController.WinDivert != helper)
                return;
            await StopCoreAsync();
            ErrorMessage = i18N.Translate("WDSocks exited unexpectedly.");
            if (ProtectionNotice == null)
                ErrorMessage += " " + i18N.Translate("No active protection was confirmed.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private bool _monitoringProtection;

    private void RefreshProtection()
    {
        if (!WinDivertController.RecoveryPending)
            ProtectionNotice = null;
        else if (!_monitoringProtection && !App.IsExiting)
            MonitorProtectionAsync().Forget();
    }

    private async Task MonitorProtectionAsync()
    {
        _monitoringProtection = true;
        try
        {
            do
            {
                ProtectionNotice = WinDivertController.CanReleaseProtection
                    ? i18N.Translate("WinDivert protection is active. Reconnect with WinDivert or close the protected apps before switching drivers.")
                    : i18N.Translate("Protection is unconfirmed. Close the target application and wait for cleanup.");
                await Task.Delay(1000, App.ExitToken);
            } while (WinDivertController.RecoveryPending);
            ProtectionNotice = null;
        }
        catch (OperationCanceledException) when (App.IsExiting) { }
        finally { _monitoringProtection = false; }
    }

    private async Task WatchCoreAsync(Guard controller, CancellationToken token)
    {
        try
        {
            await controller.Instance.WaitForExitAsync(token);
            if (token.IsCancellationRequested || !IsRunning || MainController.ServerController != controller)
                return;
            await StopCoreAsync();
            ErrorMessage = TF("{0} exited. The scene has stopped.", "{0} 已退出，场景已停止。", controller.Name);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidOperationException) when (token.IsCancellationRequested) { }
    }

    public async Task StopAsync()
    {
        if (_driverStart != null)
        {
            _driverStart.Cancel();
            return;
        }
        if (IsBusy)
            return;

        if (IsRunning && ConnectionTrackerService.Instance.HasUnsavedHotRules &&
            !await HotRulePersistence.ConfirmBeforeLeaveAsync())
            return;

        if (IsBusy)
            return;

        await StopCoreAsync();
    }

    private static InvalidOperationException SessionBusyError() =>
        new(Helpers.Ui.T("The session is busy. Try again when it is ready.", "场景正在切换，请稍后重试。"));

    private static async Task<bool> RunWithActiveProxyAsync(Func<string, Task> action)
    {
        var activeSocks = MainController.Socks5Server
            ?? throw new InvalidOperationException(Helpers.Ui.T("The temporary proxy could not start.", "临时代理未能启动。"));
        await action(WebUtil.BuildSocks5ProxyUri(activeSocks));
        return true;
    }

    public async Task<bool> RunWithProxyAsync(Func<Task<Server?>> selectNodeAsync, Func<string, Task> action)
    {
        if (IsBusy || App.IsExiting)
            throw SessionBusyError();

        if (IsRunning)
            return await RunWithActiveProxyAsync(action);

        var node = await selectNodeAsync();
        if (node == null)
            return false;

        if (IsBusy || App.IsExiting)
            throw SessionBusyError();

        if (IsRunning)
            return await RunWithActiveProxyAsync(action);

        if (!await PrepareOptionalCoreAsync(node) || !IsIdle || IsBusy || App.IsExiting)
            return false;

        State = State.Starting;
        try
        {
            await MainController.StartAsync(node);
            return await RunWithActiveProxyAsync(action);
        }
        finally
        {
            await MainController.StopAsync();
            Progress = null;
            State = State.Stopped;
        }
    }

    internal async Task StopCoreAsync()
    {
        if (!IsRunning)
            return;

        State = State.Stopping;
        ConnectionTrackerService.Instance.RememberInterruptedRules(ActiveScene);
        await CancelProbesAsync();
        await MainController.StopAsync();
        RefreshProtection();
        _clock.Stop();
        Bandwidth.Stop();
        TrafficAvailable = false;
        State = State.Stopped;
    }

    /// <summary>Stops whatever the core is running, including a start still in progress. Used on exit.</summary>
    public async Task ShutdownAsync()
    {
        ConnectionTrackerService.Instance.PendingHotRules.Clear();

        if (_coreReplacement is { } replacement)
            await replacement.Task;

        await CancelProbesAsync();
        await MainController.StopAsync();
        Bandwidth.Stop();
    }

    public async Task<string> TestNodeNatAsync(Server server)
    {
        if (_coreReplacement != null)
            throw new InvalidOperationException(Helpers.Ui.T("Wait for the core update to finish.", "请等待核心更新完成。"));

        if (IsRunning && ActiveScene is { } active && active.ResolveRoute(null, true) is { } udp &&
            udp.ServerId == server.Id && string.IsNullOrEmpty(udp.PreProxyServerId))
        {
            if (_probeCts is { } probes && await TestNatAsync(probes.Token) is { } result)
                return result;
            return i18N.Translate("NAT test cancelled.");
        }

        if (!IsIdle)
            throw new InvalidOperationException(i18N.Translate("Disconnect before testing another node."));

        if (!await PrepareOptionalCoreAsync(server) || !IsIdle || IsBusy || App.IsExiting)
            return T("NAT test cancelled.", "已取消 NAT 测试。");

        State = State.Starting;
        try
        {
            await MainController.StartAsync(server);
            var result = await MainController.DiscoveryNatTypeAsync();
            return result.Result ?? "Error";
        }
        finally
        {
            await MainController.StopAsync();
            State = State.Stopped;
        }
    }

    internal async Task RunCoreReplacementAsync(Func<Task> replace)
    {
        if (IsBusy || App.IsExiting)
            throw new InvalidOperationException(Helpers.Ui.T("The session is busy. Try updating again when it is ready.",
                "场景正在切换，请在切换完成后重试更新。"));

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _coreReplacement = completion;
        try
        {
            OnPropertyChanged(nameof(IsBusy));
            await replace();
        }
        finally
        {
            _coreReplacement = null;
            completion.SetResult();
            OnPropertyChanged(nameof(IsBusy));
        }
    }

    public async Task RetestLatencyAsync()
    {
        if (IsRunning && !LatencyTesting && _probeCts != null)
            await TestLatencyAsync(_probeCts.Token);
    }

    public async Task RetestNatAsync()
    {
        if (IsRunning && _probeCts != null)
            await TestNatAsync(_probeCts.Token);
    }

    partial void OnStateChanged(State value)
    {
        AppEvents.State = value;
        DelayTestHelper.Enabled = IsIdle;
    }

    private void ResetStatistics()
    {
        Latency = null;
        NatResult = null;
        TotalBytes = BytesPerSecond = UploadBytesPerSecond = UploadBytes = 0;
        TrafficAvailable = false;
        _rateHistory.Clear();
        for (var i = 0; i < RateHistoryLength; i++)
            _rateHistory.Enqueue(0);
        OnPropertyChanged(nameof(RateHistory));
    }

    private void OnTrafficUpdated(ulong downloaded, ulong uploaded)
    {
        if (!IsRunning)
            return;

        BytesPerSecond = downloaded >= TotalBytes ? downloaded - TotalBytes : 0;
        UploadBytesPerSecond = uploaded >= UploadBytes ? uploaded - UploadBytes : 0;
        TotalBytes = downloaded;
        UploadBytes = uploaded;

        _rateHistory.Dequeue();
        _rateHistory.Enqueue(BytesPerSecond);
        OnPropertyChanged(nameof(RateHistory));
    }

    private async Task TestLatencyAsync(CancellationToken token)
    {
        LatencyTesting = true;
        try
        {
            var latency = await MainController.HttpConnectAsync(token);
            if (!token.IsCancellationRequested)
                Latency = latency;
        }
        finally
        {
            LatencyTesting = false;
        }
    }

    private Task<string?> TestNatAsync(CancellationToken token) =>
        _natTest is { IsCompleted: false } running ? running : _natTest = MeasureNatAsync(token);

    private async Task<string?> MeasureNatAsync(CancellationToken token)
    {
        NatTesting = true;
        try
        {
            var result = await MainController.DiscoveryNatTypeAsync(token);
            if (!token.IsCancellationRequested)
                return NatResult = result.Result ?? "Error";
            return null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e)
        {
            Log.Warning(e, "NAT type test failed");
            if (token.IsCancellationRequested)
                return null;
            return NatResult = "Error";
        }
        finally
        {
            NatTesting = false;
        }
    }

    /// <summary>Keeps the active node's delay current while connected.</summary>
    private static async Task PingNodeAsync(Server server, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (Global.Settings.StartedPingInterval >= 0)
                {
                    var previous = server.Delay;
                    if (await server.PingAsync(token) != previous)
                        AppEvents.RaiseNodeDelaysChanged();
                    await Task.Delay(Math.Max(1, Global.Settings.StartedPingInterval) * 1000, token);
                }
                else
                {
                    await Task.Delay(5000, token);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task CancelProbesAsync()
    {
        if (_probeCts == null)
            return;

        await _probeCts.CancelAsync();
        if (_natTest is { } natTest)
            await natTest;
        _natTest = null;
        _probeCts.Dispose();
        _probeCts = null;
    }

    private async void OnPowerModeChanged(PowerModes mode)
    {
        switch (mode)
        {
            case PowerModes.Suspend when _driverStart != null:
                _driverStart.Cancel();
                break;
            case PowerModes.Suspend when IsRunning:
                Log.Information("OS Suspend, Stop");
                _resumeScene = ActiveScene;
                _resumeDriver = MainController.ActiveProcessDriver;
                _suspending = StopCoreAsync();
                await _suspending;
                break;
            case PowerModes.Resume when _resumeScene != null:
                Log.Information("OS Resume, Restart");
                var scene = _resumeScene;
                var driver = _resumeDriver;
                _resumeScene = null;
                _resumeDriver = null;
                await _suspending;
                if (IsIdle && !App.IsExiting && ActiveScene == scene &&
                    (driver == null || driver == Global.Settings.Redirector.Driver))
                    await StartCoreAsync(scene, prepareOptional: true);
                break;
        }
    }
}
