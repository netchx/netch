using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Netch.Models;
using Netch.Services;
using Netch.Utils;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Dialogs;

public sealed partial class SceneEditorDialog
{
    private CancellationTokenSource? _probeCancellation;
    private SceneRoutePlan? _probePlan;
    private readonly SemaphoreSlim _probeSlots = new(3);
    private readonly Dictionary<(int Route, bool Udp), List<Action<string, string>>> _probeRows = new();
    private bool ShowingProbes => _probePlan != null;

    private void ClearProbes()
    {
        _probeCancellation?.Cancel();
        _probeCancellation?.Dispose();
        _probeCancellation = null;
        _probePlan = null;
        _probeRows.Clear();
    }

    private void ShowRouteTests(object sender, RoutedEventArgs args)
    {
        ClearError();
        if (ShowingProbes)
        {
            ClearProbes();
            RefreshRoutes();
            return;
        }
        if (!ViewModel.CanSave) return;
        try
        {
            _probePlan = SceneRoutePlan.Build(ViewModel.Draft,
                ViewModel.SelectedModes.Select(o => o.Mode).ToArray(), Global.Settings.Server);
        }
        catch (Exception ex)
        {
            ShowSaveError(ex.Message);
            return;
        }
        _probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(App.ExitToken);
        RefreshRoutes();
        foreach (var key in _probeRows.Keys)
            ProbeAsync(key).Forget();
    }

    private FrameworkElement BuildProbeRow(SceneRouteGroup group)
    {
        var plan = _probePlan!;
        var ids = ViewModel.Draft.GetEffectiveModeIds();
        var members = plan.Processes.Where(p =>
            group.ModeIds.Contains(ids[p.ModeId - 1], StringComparer.OrdinalIgnoreCase)).ToArray();
        var results = new StackPanel { Spacing = 3 };
        var buttons = new ProbeWrapPanel();
        results.Children.Add(buttons);

        void Add(string label, int id, bool udp)
        {
            if (id == 0)
            {
                buttons.Children.Add(Caption(label + " · " + i18N.Translate("Direct")));
                return;
            }

            var key = (id, udp);
            var button = new Button { Style = (Style)Resources["AccentLink"], MaxWidth = 350 };
            var detail = Caption("");
            detail.TextWrapping = TextWrapping.Wrap;
            detail.TextTrimming = TextTrimming.None;
            detail.Visibility = Visibility.Collapsed;
            results.Children.Add(detail);
            buttons.Children.Add(button);
            if (!_probeRows.TryGetValue(key, out var rows))
                _probeRows[key] = rows = [];
            rows.Add((summary, reason) =>
            {
                button.Content = $"{label} · {summary}";
                button.IsEnabled = summary != "…";
                detail.Text = reason;
                detail.Visibility = reason.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            });
            var retry = TF("Retest {0}", "重新测试 {0}", label);
            ToolTipService.SetToolTip(button, retry);
            AutomationProperties.SetName(button, retry);
            button.Click += (_, _) => ProbeAsync(key).Forget();
        }

        // A group can contain both TCP-only and UDP-only modes. A disabled protocol
        // on its first mode must not suppress the other members' tests.
        int Route(bool udp) => group.Binding == null
            ? udp ? plan.UdpRoute : plan.TcpRoute
            : members.Select(p => udp ? p.UdpRoute : p.TcpRoute).FirstOrDefault(id => id > 0);
        var udpId = Route(true);
        Add("TCP", Route(false), false);
        if (udpId == 0 || plan.Outbounds.Any(o => o.Id == udpId && o.RequiresUdp))
            Add("UDP", udpId, true);
        if (group.Binding == null && plan.DnsRoute > 0 && plan.DnsRoute != udpId)
            Add("DNS", plan.DnsRoute, true);
        return results;
    }

    private async Task ProbeAsync((int Route, bool Udp) key)
    {
        if (_probePlan is not { } plan || _probeCancellation == null || !_probeRows.TryGetValue(key, out var rows))
            return;
        var token = _probeCancellation.Token;
        foreach (var update in rows) update("…", "");
        try
        {
            await _probeSlots.WaitAsync(token);
            try
            {
                var route = plan.Outbounds[key.Route - 1];
                var result = await CoreDelayTester.TestRouteAsync(route, plan.CorePath, key.Udp, token);
                if (token.IsCancellationRequested) return;
                foreach (var update in rows) update(result.Summary, DescribeProbe(result));
            }
            finally { _probeSlots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            foreach (var update in rows) update(T("Failed", "失败"), ex.Message);
        }
    }

    private static string DescribeProbe(CoreDelayTester.RouteProbeResult result)
    {
        if (result.CoreFailed || result.FrontDelay == DelayStatus.Untested)
            return T("The local test listener did not start.", "本地测速端口启动失败。");
        if (result.FrontDelay is not { } delay)
            return result.SessionFailed ? T("Could not establish a proxy session.", "代理会话建立失败。") : "";
        if (!DelayStatus.IsValid(delay))
            return T("The front proxy also failed its separate test. Check it first.",
                "前置节点单独测速也失败，请先检查前置节点。");
        return result.SessionFailed
            ? TF("Front proxy alone: {0} ms. Could not establish the chained session. Check whether the front can reach the exit.",
                "前置节点单测 {0} ms。串联会话建立失败，请检查前置能否连接出口节点。", delay)
            : TF("Front proxy alone: {0} ms. The full route failed the HTTP test.",
                "前置节点单测 {0} ms，完整线路未通过 HTTP 测试。", delay);
    }
}
