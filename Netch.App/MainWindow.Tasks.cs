using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Netch.App.Helpers;
using Netch.App.Pages;
using Netch.App.Services;
using Netch.Services;
using Netch.Utils;
using static Netch.App.Helpers.Ui;

namespace Netch.App;

public sealed partial class MainWindow
{
    // Only running tasks, unacknowledged errors and brief completion notices live here.
    private readonly Dictionary<string, TaskItem> _tasks = [];
    private readonly Dictionary<TaskItem, TaskRow> _rows = [];
    private DispatcherQueueTimer? _taskTimer;
    private SubscriptionBatch? _lastBatch;
    private readonly TextBlock _taskTitle = Text("", 13);
    private readonly ProgressRing _taskRing = new() { Width = 15, Height = 15, MinWidth = 0, MinHeight = 0 };
    private readonly FontIcon _taskResult = GlyphIcon(Icons.CheckMark, 13);

    private sealed class TaskItem(string key, DownloadWork? download = null, SubscriptionBatch? batch = null)
    {
        public string Key { get; } = key;
        public DownloadWork? Download { get; } = download;
        public SubscriptionBatch? Batch { get; } = batch;
        public long Started { get; } = Environment.TickCount64;
        public long? Ended { get; set; }
        public string? Error { get; set; }
        public bool Running => Ended == null;
        public bool Failed => !Running && (Error != null || Batch?.Failed > 0);
        public string Name => Download?.Name ?? (Batch != null
            ? T("Subscription updates", "订阅更新") : T("Test latency", "测速"));
    }

    private void InitializeTaskCenter()
    {
        TaskStatusButton.Content = Row(_taskRing, _taskResult, _taskTitle, GlyphIcon("\uE70D", 10));
        _taskTitle.MaxWidth = 340;
        _taskTimer = DispatcherQueue.CreateTimer();
        _taskTimer.Tick += (_, _) => RenderTasks();
        SubscriptionUpdates.Changed += OnSubscriptionProgress;
        Downloads.WorkChanged += OnDownloadWork;
        AppEvents.DelayTestProgressChanged += OnLatencyProgress;
        TaskFlyout.Opening += (_, _) => RenderTasks(opening: true);
        TaskFlyout.Closed += (_, _) =>
        {
            _rows.Clear();
            TaskDetails.Children.Clear();
        };
    }

    private void CloseTaskCenter()
    {
        SubscriptionUpdates.Changed -= OnSubscriptionProgress;
        Downloads.WorkChanged -= OnDownloadWork;
        AppEvents.DelayTestProgressChanged -= OnLatencyProgress;
        _taskTimer?.Stop();
        _taskTimer = null;
    }

    private void OnSubscriptionProgress(SubscriptionRefresh? entry)
    {
        if (SubscriptionUpdates.Batch is not { } batch)
            return;
        const string key = "subscriptions";
        if (_lastBatch != batch)
        {
            _lastBatch = batch;
            _tasks[key] = new TaskItem(key, batch: batch);
        }
        if (!_tasks.TryGetValue(key, out var task) || (!task.Running && task.Error == null))
            return;
        if (entry != null && _rows.TryGetValue(task, out var row))
            row.GroupsDirty = true;
        if (!SubscriptionUpdates.Busy)
        {
            task.Error = SubscriptionUpdates.SaveFailed
                ? T("Could not save group changes. Check the configuration file and try again.",
                    "无法保存分组修改，请检查配置文件后重试。") : null;
            if (task.Error == null && batch.Updated + batch.Failed == 0)
                _tasks.Remove(key);
            else
                task.Ended = Environment.TickCount64;
        }
        RenderTasks();
    }

    private void OnDownloadWork(DownloadWork work)
    {
        var key = work.Transfer is { } t ? t.Core?.Name ?? t.PacPreset?.ToString() ?? "application"
            : work.RuleTotal > 0 ? "rules" : "check";
        if (work.Cancelled)
            _tasks.Remove(key);
        else
        {
            if (!_tasks.TryGetValue(key, out var task) || task.Download != work)
                _tasks[key] = task = new TaskItem(key, download: work);
            if (work.Finished)
            {
                task.Ended = Environment.TickCount64;
                task.Error = work.Error;
            }
        }
        RenderTasks();
    }

    private void OnLatencyProgress(bool running, int completed, int total)
    {
        // Results can arrive on several worker threads. Read live counts on the dispatcher
        // timer and queue only the start and terminal transitions.
        if (running && completed != 0)
            return;
        var cancelled = DelayTestHelper.LastRunCancelled;
        var error = DelayTestHelper.LastRunError;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (App.IsExiting || _taskTimer == null)
                return;
            const string key = "latency";
            if (running)
                _tasks[key] = new TaskItem(key);
            else if (cancelled)
                _tasks.Remove(key);
            else if (_tasks.TryGetValue(key, out var task))
            {
                task.Error = error;
                task.Ended = Environment.TickCount64;
            }
            RenderTasks();
        });
    }

    private void RenderTasks(bool opening = false)
    {
        if (App.IsExiting || _taskTimer == null)
            return;
        var now = Environment.TickCount64;
        foreach (var item in _tasks.Values)
            if (item.Ended is { } end && !item.Failed && now - end >= 3000)
                _tasks.Remove(item.Key);

        var visible = _tasks.Values.Where(t => !t.Running || now - t.Started >= 500).ToArray();
        var active = visible.Where(t => t.Running).ToArray();
        var failed = visible.Count(t => t.Failed);

        // Sample live byte counters without queueing one UI update per stream callback.
        _taskTimer.Stop();
        if (_tasks.Values.Any(t => !t.Failed))
        {
            var next = _tasks.Values.Where(t => !t.Failed).Min(t =>
                t.Ended is { } end ? end + 3000 - now : now - t.Started < 500 ? t.Started + 500 - now : 150);
            _taskTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, next));
            _taskTimer.Start();
        }

        if (visible.Length == 0)
        {
            TaskFlyout.Hide();
            TaskStatusButton.Visibility = Visibility.Collapsed;
            _taskRing.IsActive = false;
            return;
        }

        var title = active.Length switch
        {
            > 1 => TF("{0} tasks in progress", "{0} 个任务进行中", active.Length),
            1 => Describe(active[0]).Title,
            _ when failed == 1 => Describe(visible.First(t => t.Failed)).Title,
            _ when failed > 1 => TF("{0} tasks failed", "{0} 个任务失败", failed),
            _ when visible.Length == 1 => Describe(visible[0]).Title,
            _ => TF("{0} tasks completed", "已完成 {0} 个任务", visible.Length)
        };
        if (active.Length > 0 && failed > 0)
            title += " · " + TF("{0} tasks failed", "{0} 个任务失败", failed);
        var style = failed > 0 ? "NetchWarningText" : active.Length > 0 ? "NetchAccentText" : "NetchSuccessText";
        _taskTitle.Style = Resource<Style>(style);
        if (_taskTitle.Text != title)
        {
            _taskTitle.Text = title;
            AutomationProperties.SetName(TaskStatusButton, title);
        }
        _taskRing.IsActive = active.Length > 0;
        _taskRing.Visibility = _taskRing.IsActive ? Visibility.Visible : Visibility.Collapsed;
        _taskResult.Visibility = _taskRing.IsActive ? Visibility.Collapsed : Visibility.Visible;
        _taskResult.Glyph = failed > 0 ? Icons.Warning : Icons.CheckMark;
        _taskResult.Foreground = _taskTitle.Foreground;
        TaskStatusButton.Visibility = Visibility.Visible;

        if (!opening && !TaskFlyout.IsOpen)
            return;
        TaskHeading.Text = T("Background tasks", "后台任务");
        foreach (var old in _rows.Keys.Except(visible).ToArray())
        {
            TaskDetails.Children.Remove(_rows[old].Panel);
            _rows.Remove(old);
        }
        foreach (var item in visible)
        {
            if (!_rows.TryGetValue(item, out var row))
            {
                _rows[item] = row = new TaskRow(item, () => OpenTask(item));
                TaskDetails.Children.Add(row.Panel);
            }
            UpdateTaskRow(item, row);
        }
    }

    private sealed record TaskInfo(string Title, string Detail, double Percent = -1);

    private static TaskInfo Describe(TaskItem item)
    {
        if (item.Error != null)
            return new($"{item.Name} · {T("Failed", "失败")}", item.Error);
        if (item.Batch is { } batch)
        {
            var text = item.Running
                ? TF("Subscriptions · {0}/{1} complete", "订阅 · 已完成 {0}/{1}", batch.Completed, batch.Items.Count)
                : batch.Failed > 0 ? TF("Subscriptions · {0} failed", "订阅 · {0} 项失败", batch.Failed)
                : TF("{0} subscriptions updated", "已更新 {0} 个订阅", batch.Updated);
            return new(text, text, 100d * batch.Completed / batch.Items.Count);
        }
        if (!item.Running)
            return new($"{item.Name} · {T("Completed", "完成")}", item.Download == null
                ? TF("Tested {0} nodes ({1} reachable).", "已完成 {0} 个节点测速（{1} 个可用）。",
                    DelayTestHelper.CurrentTotal, DelayTestHelper.LastReachableCount) : T("Completed", "完成"));

        if (item.Download is not { } work)
        {
            var total = DelayTestHelper.CurrentTotal;
            var done = DelayTestHelper.CurrentCompleted;
            var mode = Format.ProbeModeLabel(DelayTestHelper.ActiveMode ?? DelayTestHelper.LastRunMode);
            return new($"{item.Name} · {done}/{total}", $"{mode} · {done}/{total}", total > 0 ? 100d * done / total : -1);
        }
        if (work.Transfer is { } transfer)
        {
            var progress = transfer.Progress;
            var display = TransferDisplay.Read(transfer, progress);
            var phase = progress.Stage == TransferStage.Downloading && !display.Paused &&
                !transfer.Token.IsCancellationRequested && display.Percent.Length > 0
                ? display.Percent : $"{display.Stage} {display.Percent}".TrimEnd();
            return new($"{item.Name} · {phase}", display.Description, progress.Percent);
        }
        if (work.RuleTotal > 0)
        {
            var stage = work.Writing ? T("Writing rules", "写入规则") : T("Fetching rules", "下载并校验规则");
            var label = $"{stage} · {work.RuleCompleted}/{work.RuleTotal}";
            return new(label, work.RuleName == null ? label : $"{label} · {work.RuleName}",
                100d * work.RuleCompleted / work.RuleTotal);
        }
        return new(T("Checking for updates…", "正在检查更新…"), T("Checking…", "正在检查…"));
    }

    private sealed class TaskRow
    {
        public StackPanel Panel { get; } = Stack();
        public StackPanel Actions { get; } = Row();
        public ProgressBar Progress { get; } = new() { Maximum = 100, Height = 5 };
        public TextBlock Detail { get; } = Caption("");
        public StackPanel Groups { get; } = Stack();
        public (bool Running, bool Failed, bool Retry, bool Pause, bool Paused, bool Cancel)? Controls { get; set; }
        public bool GroupsDirty { get; set; } = true;

        public TaskRow(TaskItem item, Action open)
        {
            var link = new HyperlinkButton { Content = item.Name, Padding = new Thickness(0), MinHeight = 24 };
            link.Click += (_, _) => open();
            Panel.Spacing = 5;
            Actions.Spacing = 4;
            Groups.Spacing = 5;
            Detail.TextWrapping = TextWrapping.Wrap;
            Detail.MaxLines = 3;
            Panel.Children.Add(Split(link, Actions));
            Panel.Children.Add(Progress);
            Panel.Children.Add(Detail);
            if (item.Batch != null)
                Panel.Children.Add(Groups);
        }
    }

    private void UpdateTaskRow(TaskItem item, TaskRow row)
    {
        var info = Describe(item);
        if (row.Detail.Text != info.Detail)
        {
            row.Detail.Text = info.Detail;
            ToolTipService.SetToolTip(row.Detail, info.Detail);
            AutomationProperties.SetName(row.Progress, info.Detail);
        }
        row.Detail.Style = Resource<Style>(item.Failed ? "NetchWarningText" :
            item.Running ? "NetchSecondaryText" : "NetchSuccessText");
        row.Progress.Visibility = item.Running ? Visibility.Visible : Visibility.Collapsed;
        row.Progress.IsIndeterminate = item.Running && info.Percent < 0;
        if (info.Percent >= 0)
            row.Progress.Value = Math.Clamp(info.Percent, 0, 100);

        if (item.Batch is { } batch && row.GroupsDirty)
        {
            row.GroupsDirty = false;
            ShowSubscriptionDetails(row.Groups, batch);
        }

        var transfer = item.Running ? item.Download?.Transfer : null;
        var retry = item.Failed && (item.Batch != null ? !SubscriptionUpdates.Busy && (item.Error != null || item.Batch.Items.Any(i => i.CanRetry))
            : item.Download is { } work ? work.Retry != null && !Downloads.Applying && !Downloads.Checking
            : !DelayTestHelper.IsTesting && DelayTestHelper.FailedRunTargets.Count > 0);
        var controls = (item.Running, item.Failed, retry, transfer?.CanPause == true, transfer?.IsPaused == true, transfer?.CanCancel == true);
        if (row.Controls == controls)
            return;
        row.Controls = controls;
        var buttons = row.Actions.Children;
        buttons.Clear();
        if (transfer != null)
        {
            if (transfer.CanPause)
                buttons.Add(IconButton(transfer.IsPaused ? Icons.Play : Icons.Pause,
                    transfer.IsPaused ? T("Resume", "继续") : T("Pause", "暂停"),
                    () => { Downloads.TogglePause(transfer); RenderTasks(); }));
            if (transfer.CanCancel)
                buttons.Add(IconButton(Icons.Cancel, T("Cancel", "取消"),
                    () => { Downloads.Cancel(transfer); RenderTasks(); }));
        }
        if (item.Running && item.Batch == null && item.Download == null)
            buttons.Add(Ui.Button(T("Stop", "停止"), DelayTestHelper.Cancel));
        if (item.Failed)
        {
            buttons.Add(IconButton(Icons.Cancel, T("Dismiss", "关闭提示"), () =>
            {
                _tasks.Remove(item.Key);
                RenderTasks();
            }));
            if (retry)
                buttons.Add(Ui.Button(item.Batch != null && item.Error == null ? T("Retry failed", "重试失败项") : T("Retry", "重试"),
                    () => RetryTaskAsync(item).Forget(), accent: true));
        }
    }

    private void OpenTask(TaskItem item)
    {
        TaskFlyout.Hide();
        if (item.Download is not { } work)
        {
            Navigate("Nodes");
            return;
        }
        object? section = work.RuleTotal > 0 ? true : work.Transfer?.PacPreset != null ? "pac" : null;
        if (ContentFrame.Content is DownloadsPage page)
            page.ShowSection(section);
        else
            Navigate("Downloads", section);
    }

    private async Task RetryTaskAsync(TaskItem item)
    {
        TaskFlyout.Hide();
        try
        {
            if (item.Batch != null)
                await SubscriptionUpdates.RetryAsync();
            else if (item.Download is { Retry: { } retry } work)
            {
                if (work.Transfer is { } transfer && (transfer.IsApplication || transfer.Core != null))
                {
                    var message = work.Archive is { } archive
                        ? TF("Install and run the core from {0}? Only use ZIP files you trust.",
                            "安装并运行 {0} 中的核心？请仅使用可信来源的 ZIP 文件。", archive)
                        : T("Download and install now?", "立即下载并安装？");
                    if (transfer.Core is { } core && Downloads.InUse(core) && Session.Current.ActiveScene is { } scene)
                        message += "\n" + TF("{0} in use by “{1}”. Updating will disconnect and reconnect the scene.",
                            "{0} 正被场景「{1}」使用，更新时会先断开，完成后自动重连。", core.Name, scene.Name);
                    if (!await ConfirmInMainWindowAsync(work.Name, message, transfer.IsApplication
                            ? T("Update and restart", "更新并重启") : T("Retry", "重试"), defaultCancel: true))
                        return;
                }
                if (!App.IsExiting && _tasks.GetValueOrDefault(item.Key) == item)
                    await retry();
            }
            else
            {
                var ids = DelayTestHelper.FailedRunTargets.ToHashSet();
                var servers = Global.Settings.Server.Where(s => ids.Contains(s.Id)).ToArray();
                if (servers.Length > 0 && !DelayTestHelper.IsTesting)
                    await DelayTestHelper.PerformTestAsync(servers, modeOverride: DelayTestHelper.LastRunMode);
            }
        }
        catch (Exception e)
        {
            Log.Warning(e, "Background task retry failed");
            if (!App.IsExiting)
                await ShowAsync(RootGrid.XamlRoot, T("Operation failed", "操作失败"), Text(e.Message));
        }
    }

    private static void ShowSubscriptionDetails(StackPanel list, SubscriptionBatch batch)
    {
        list.Children.Clear();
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
    }
}
