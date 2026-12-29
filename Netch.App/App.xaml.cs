using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Netch.App.Services;
using Netch.Enums;
using Netch.Services;
using Netch.Utils;

namespace Netch.App;

public partial class App : Application
{
    private static bool _closeHintShown;
    private static WelcomeWindow? _wizard;
    private DispatcherQueueTimer? _updateTimer;
    private bool _updatingSubscriptions;

    public App()
    {
        InitializeComponent();
        // The process lives in the tray; it ends only through ExitAsync.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) => Log.Error(e.Exception, "Unhandled UI exception");
    }

    public static MainWindow? MainWindow { get; private set; }

    private static readonly CancellationTokenSource Shutdown = new();
    internal static CancellationToken ExitToken => Shutdown.Token;
    public static bool IsExiting { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        ModeService.Instance.Load(completeSceneDefaults: true);
        if (SceneService.Initialize())
            Configuration.SaveAsync().Forget();

        DelayTestHelper.UpdateTick(false);
        Session.Current.Attach(DispatcherQueue.GetForCurrentThread());
        Session.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Session.State) && Session.Current.IsRunning && Global.Settings.MinimizeWhenStarted)
                HideToTray();
        };

        Downloads.CleanInterruptedCoreOperations();
        AppUpdate.CleanInterruptedExtraction();
        MainWindow = new MainWindow();
        Tray.Current.Initialize();
        Program.SingleInstance.StartListening(OnInstanceMessage);
        MainWindow.Activate();
        Task.Run(BundleCache.CleanOldVersions).Forget();

        if (!Global.Settings.OnboardingCompleted && SceneService.Scenes.Count == 0 && Global.Settings.Server.Count == 0)
            OpenWizard();

        var startupScene = Session.Current.CurrentScene;
        var startup = Global.Settings.StartWhenOpened && startupScene != null
            ? Session.Current.StartAsync(startupScene) : Task.CompletedTask;

        _updateTimer = MainWindow.DispatcherQueue.CreateTimer();
        _updateTimer.Interval = TimeSpan.FromMinutes(1);
        _updateTimer.Tick += (_, _) =>
        {
            UpdateSubscriptionsAsync(false).Forget();
            if (startup.IsCompleted)
                Downloads.CheckIfDueAsync().Forget();
        };
        _updateTimer.Start();
        UpdateSubscriptionsAsync(Global.Settings.UpdateServersWhenOpened).Forget();

        CheckAfterStartupAsync(startup).Forget();
    }

    private static async Task CheckAfterStartupAsync(Task startup)
    {
        await startup;
        if (IsExiting)
            return;

        var probes = await Downloads.PopulateInstalledAsync();
        await Downloads.CheckIfDueAsync(probes);
    }

    private async Task UpdateSubscriptionsAsync(bool all)
    {
        if (IsExiting || _updatingSubscriptions)
            return;
        _updatingSubscriptions = true;
        try
        {
            var due = Global.Settings.Subscription.Where(s => s.Enable && (all || s.UpdateIntervalHours > 0 &&
                (s.LastChecked == null || DateTimeOffset.UtcNow - s.LastChecked.Value >= TimeSpan.FromHours(s.UpdateIntervalHours)))).ToArray();
            foreach (var item in due)
                await SubscriptionUtil.UpdateServerAsync(item, cancellationToken: ExitToken);
            if (!IsExiting && due.Length > 0)
                await Configuration.SaveAsync();
        }
        catch (OperationCanceledException) when (IsExiting) { }
        finally { _updatingSubscriptions = false; }
    }

    public static void OpenWizard()
    {
        if (_wizard == null)
        {
            _wizard = new WelcomeWindow();
            _wizard.Closed += (_, _) => _wizard = null;
        }
        _wizard.Activate();
    }

    public static void ShowMainWindow() => MainWindow?.BringToFront();

    public static void HideToTray()
    {
        if (MainWindow is not { AppWindow.IsVisible: true })
            return;

        MainWindow.AppWindow.Hide();
        if (_closeHintShown)
            return;

        _closeHintShown = true;
        Tray.Current.ShowBalloon(i18N.Translate("Netch is still running in the notification area."));
    }

    public static void ApplyTheme(AppTheme theme)
    {
        MainWindow?.ApplyTheme(theme);
        var requestedTheme = MainWindow?.Theme ?? ElementTheme.Default;
        Tray.Current.ApplyTheme(requestedTheme);
        _wizard?.ApplyTheme(requestedTheme);
    }

    /// <summary>Stops the proxy, saves the configuration and ends the process.</summary>
    public static async Task ExitAsync()
    {
        if (IsExiting)
            return;

        IsExiting = true;
        (Current as App)?._updateTimer?.Stop();
        Shutdown.Cancel();
        DelayTestHelper.Cancel();
        await Downloads.FinishBeforeExitAsync();
        _wizard?.Close();
        MainWindow?.AppWindow.Hide();
        await Session.Current.ShutdownAsync();
        ConnectionTrackerService.Instance.Shutdown();
        await Configuration.SaveAsync();

        foreach (var file in new[] { Constants.TempConfig, Constants.TempRouteFile })
            if (File.Exists(file))
                File.Delete(file);

        try
        {
            var dataDir = Path.Combine(Global.NetchDir, "data");
            if (Directory.Exists(dataDir))
            {
                foreach (var probeFile in Directory.EnumerateFiles(dataDir, "probe-*.json"))
                {
                    try
                    {
                        File.Delete(probeFile);
                    }
                    catch
                    {
                        // Best-effort cleanup of stale probe configs.
                    }
                }

                foreach (var probeDir in Directory.EnumerateDirectories(dataDir, "probe-*"))
                {
                    try
                    {
                        Directory.Delete(probeDir, recursive: true);
                    }
                    catch
                    {
                        // Best-effort cleanup of stale probe directories.
                    }
                }
            }
        }
        catch
        {
            // Best-effort cleanup of stale probe configs.
        }

        Tray.Current.Close();
        Current.Exit();
    }

    private static void OnInstanceMessage(int command)
    {
        if (command == Constants.Parameter.Show)
            MainWindow?.DispatcherQueue.TryEnqueue(ShowMainWindow);
    }
}
