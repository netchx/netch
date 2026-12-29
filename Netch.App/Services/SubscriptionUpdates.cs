using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Netch.App.ViewModels;
using Netch.Models;
using Netch.Services;
using Netch.Utils;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Services;

// All callers and progress callbacks run on the WinUI dispatcher.
internal static class SubscriptionUpdates
{
    public static bool Busy { get; private set; }
    public static SubscriptionBatch? Batch { get; private set; }
    public static event Action<SubscriptionRefresh?>? Changed;
    public static event Action? NodesChanged;

    public static bool SaveFailed { get; private set; }

    public static async Task RetryAsync()
    {
        if (Busy || App.IsExiting || Batch is not { } batch)
            return;
        if (!SaveFailed)
        {
            await StartAsync(batch.Items.Where(i => i.CanRetry).Select(i => i.Subscription), batch.ViaProxy);
            return;
        }

        // The downloaded nodes are already live. Retry the write without fetching them again.
        Busy = true;
        try
        {
            Changed?.Invoke(null);
            await Configuration.SaveAsync(throwOnError: true);
            SaveFailed = false;
        }
        finally
        {
            Busy = false;
            if (!App.IsExiting)
                Changed?.Invoke(null);
        }
    }

    public static async Task StartAsync(IEnumerable<Subscription> subscriptions, bool viaProxy = false, Server? preferred = null)
    {
        if (Busy || App.IsExiting)
            return;
        var next = new SubscriptionBatch(subscriptions, viaProxy);
        if (next.Items.Count == 0)
            return;

        Busy = true;
        try
        {
            if (viaProxy)
            {
                Changed?.Invoke(null);
                await Session.Current.RunWithProxyAsync(() => SelectProxyNodeAsync(preferred), RunAsync);
            }
            else
                await RunAsync(null);
        }
        catch (OperationCanceledException) when (App.IsExiting) { }
        catch (Exception e)
        {
            Log.Warning(e, "Update subscriptions failed");
            if (!App.IsExiting)
                await ShowAsync(App.MainWindow?.Content.XamlRoot, T("Operation failed", "操作失败"), Text(e.Message));
        }
        finally
        {
            Busy = false;
            if (!App.IsExiting)
            {
                Changed?.Invoke(null);
                if (Batch == next && next.Items.Any(i => i.NodesChanged))
                    NodesChanged?.Invoke();
            }
        }

        async Task RunAsync(string? proxy)
        {
            SaveFailed = false;
            Batch = next;
            Changed?.Invoke(null);
            await next.RunAsync(proxy, entry => Changed?.Invoke(entry), App.ExitToken);
            if (App.IsExiting)
                return;
            try
            {
                await Configuration.SaveAsync(throwOnError: true);
            }
            catch (Exception)
            {
                // Configuration already logged the write error.
                SaveFailed = true;
                if (!App.IsExiting && App.MainWindow is { AppWindow.IsVisible: false })
                    AppEvents.Notify(T("Could not save group changes. Check the configuration file and try again.",
                        "无法保存分组修改，请检查配置文件后重试。"), false);
                return;
            }
            if (!App.IsExiting && next.Failed > 0 && App.MainWindow is { AppWindow.IsVisible: false })
                AppEvents.Notify(TF("Subscriptions: {0} updated, {1} failed.", "订阅更新完成，{0} 个成功，{1} 个失败。",
                    next.Updated, next.Failed), false);
        }
    }

    private static async Task<Server?> SelectProxyNodeAsync(Server? preferred)
    {
        if (Global.Settings.Server.Count == 0)
            throw new InvalidOperationException(T("No nodes available to use as proxy.", "没有可用作代理的节点。"));

        if (App.MainWindow?.Content.XamlRoot is not { } root)
            return null;

        var nodes = Global.Settings.Server
            .OrderBy(server => DelayStatus.IsValid(server.Delay) ? server.Delay : int.MaxValue)
            .ToArray();
        preferred ??= Session.Current.CurrentScene is { } scene ? SceneService.FindServer(scene) : null;
        var index = Math.Max(0, Array.FindIndex(nodes, s => s == preferred));
        var label = T("Select proxy node", "选择代理节点");
        var selector = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = nodes.Select(server => new NodeOption(server)).ToArray(),
            ItemTemplate = Resource<DataTemplate>("NetchWizardNodeTemplate"),
            SelectedIndex = index,
            IsTextSearchEnabled = true
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(selector, label);
        var confirmed = await ShowAsync(root, label,
            Stack(Caption(T("Select a node to use as a temporary proxy for updating subscriptions.", "选择一个节点作为临时代理以更新订阅。")), selector),
            T("Update", "更新"));
        return confirmed && selector.SelectedItem is NodeOption option ? option.Server : null;
    }
}
