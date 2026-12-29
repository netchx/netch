using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Netch.App.Helpers;
using Netch.App.Services;
using Netch.Services;
using Netch.Utils;
using static Netch.App.Helpers.Ui;

namespace Netch.App;

public sealed partial class MainWindow
{
    private DispatcherQueueTimer? _subscriptionTimer;
    private SubscriptionBatch? _displayedBatch;

    private void OnSubscriptionProgress(SubscriptionRefresh? entry)
    {
        var batch = SubscriptionUpdates.Batch;
        if (batch == null)
            return;
        if (_displayedBatch != batch)
        {
            // Opening or cancelling the proxy picker must not revive a dismissed summary.
            if (batch.Completed > 0)
                return;
            HideSubscriptionStatus();
            _displayedBatch = batch;
            Schedule(TimeSpan.FromMilliseconds(500), RenderSubscriptionStatus);
        }
        if (SubscriptionUpdates.Busy)
        {
            if (SubscriptionStatus.Visibility == Visibility.Visible)
                RenderSubscriptionStatus();
            return;
        }

        _subscriptionTimer?.Stop();
        if (batch.Updated + batch.Failed == 0)
        {
            HideSubscriptionStatus();
            return;
        }
        RenderSubscriptionStatus();
        if (batch.Failed == 0)
            Schedule(TimeSpan.FromSeconds(3), HideSubscriptionStatus);
    }

    private void Schedule(TimeSpan delay, Action action)
    {
        _subscriptionTimer?.Stop();
        var timer = _subscriptionTimer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = delay;
        timer.Tick += (_, _) =>
        {
            if (timer == _subscriptionTimer && !App.IsExiting)
                action();
        };
        timer.Start();
    }

    private void HideSubscriptionStatus()
    {
        _subscriptionTimer?.Stop();
        SubscriptionFlyout.Hide();
        SubscriptionStatus.Visibility = Visibility.Collapsed;
        _displayedBatch = null;
    }

    private void RenderSubscriptionStatus()
    {
        if (_displayedBatch is not { } batch)
            return;

        var running = batch.Completed < batch.Items.Count;
        var label = running
            ? TF("Subscriptions · {0}/{1} complete", "订阅 · 已完成 {0}/{1}", batch.Completed, batch.Items.Count)
            : batch.Failed > 0
                ? TF("Subscriptions · {0} failed", "订阅 · {0} 项失败", batch.Failed)
                : TF("{0} subscriptions updated", "已更新 {0} 个订阅", batch.Updated);
        var text = Text(label, 13);
        text.Style = Resource<Style>(running ? "NetchAccentText" : batch.Failed > 0 ? "NetchWarningText" : "NetchSuccessText");
        UIElement icon = running
            ? new ProgressRing { Width = 15, Height = 15, IsActive = true, MinHeight = 0, MinWidth = 0 }
            : GlyphIcon(batch.Failed > 0 ? Icons.Warning : Icons.CheckMark, 13, text.Foreground);
        SubscriptionStatus.Content = Row(icon, text, GlyphIcon("\uE70D", 10));
        AutomationProperties.SetName(SubscriptionStatus, label);
        SubscriptionStatus.Visibility = Visibility.Visible;
        if (SubscriptionFlyout.IsOpen)
            ShowSubscriptionDetails();
    }

    private void ShowSubscriptionDetails()
    {
        if (_displayedBatch is not { } batch)
            return;
        var content = SubscriptionDetails.Children;
        content.Clear();
        content.Add(Text(T("Subscription updates", "订阅更新"), 16, strong: true));
        if (batch.Completed < batch.Items.Count)
            content.Add(new ProgressBar { Maximum = batch.Items.Count, Value = batch.Completed });

        var list = Stack();
        foreach (var entry in batch.Items)
        {
            var detail = entry.State switch
            {
                RefreshState.Waiting => T("Waiting", "等待更新"),
                RefreshState.Updating => T("Updating", "更新中"),
                RefreshState.Failed => entry.Error ?? T("Update failed", "更新失败"),
                RefreshState.Updated when entry.Subscription.LastImportIssue.Length > 0 =>
                    T("Some nodes skipped", "部分节点已跳过"),
                RefreshState.Updated => TF("{0} nodes", "{0} 个节点", entry.NodeCount),
                _ => T("Skipped", "已跳过")
            };
            var name = Text(entry.Subscription.Remark);
            ToolTipService.SetToolTip(name, name.Text);
            var state = Caption(detail);
            state.MaxWidth = 158;
            ToolTipService.SetToolTip(state, entry.State == RefreshState.Updated && entry.Subscription.LastImportIssue.Length > 0
                ? entry.Subscription.LastImportIssue : detail);
            state.Style = Resource<Style>(entry.State switch
            {
                RefreshState.Updating => "NetchAccentText",
                RefreshState.Failed => "NetchWarningText",
                RefreshState.Updated when entry.Subscription.LastImportIssue.Length > 0 => "NetchWarningText",
                RefreshState.Updated => "NetchSuccessText",
                _ => "NetchSecondaryText"
            });
            list.Children.Add(Split(name, state));
        }
        content.Add(new ScrollViewer { Content = list, MaxHeight = 260 });
        if (SubscriptionUpdates.Busy || batch.Failed == 0)
            return;

        var dismiss = Ui.Button(T("Dismiss", "关闭提示"), HideSubscriptionStatus);
        var actions = Row(dismiss);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        if (batch.Items.Any(i => i.CanRetry))
            actions.Children.Add(Ui.Button(T("Retry failed", "重试失败项"), () =>
            {
                SubscriptionFlyout.Hide();
                SubscriptionUpdates.RetryAsync().Forget();
            }, accent: true));
        content.Add(actions);
    }
}
