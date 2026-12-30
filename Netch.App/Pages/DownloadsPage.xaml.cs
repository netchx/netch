using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using Netch.App.Helpers;
using Netch.App.Services;
using Netch.Controllers;
using Netch.Enums;
using Netch.Models;
using Netch.Models.Modes.WebProxyMode;
using Netch.Services;
using Netch.Utils;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Pages;

public sealed partial class DownloadsPage : Page
{
    private const int TabCores = 0;
    private const int TabRules = 1;
    private const int TabPac = 2;
    private const int TabHistory = 4;

    private readonly ListView _tabs = Categories();
    private readonly TextBlock _coreCount = Caption("");
    private readonly TextBlock _coreDetail = Caption("");
    private readonly TextBlock _rulesCount = Caption("");
    private readonly TextBlock _rulesDetail = Caption("");
    private readonly TextBlock _pacCount = Caption("");
    private readonly TextBlock _pacDetail = Caption("");
    private readonly ContentControl _pane = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly TextBlock _checked = Caption("");
    private readonly Button _check;
    private readonly Button _apply;
    private readonly Button _openDownloadSettings;
    private readonly InfoBar _notice = new() { IsClosable = false };
    private readonly List<(RuleChange Rule, CheckBox Check, ComboBox? Conflict)> _selection = [];
    private readonly Dictionary<string, (bool Checked, int Action)> _selectedRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<RuleChange, Task<(string[] Added, string[] Removed)>> _rulePreviews = [];
    private ProgressBar? _progress;
    private TextBlock? _progressLabel;
    private Button? _pauseButton;
    private Button? _cancelButton;
    private bool _present;

    public DownloadsPage()
    {
        InitializeComponent();
        _check = AsyncButton(T("Check updates", "检查更新"), Downloads.CheckAsync, glyph: Icons.Refresh);
        _apply = AsyncButton("", () => RunUpdateAsync(ApplyAsync), true, ChangeApply);
        _openDownloadSettings = Button(T("Download settings", "下载设置"), () => App.MainWindow?.Navigate("Settings", "updates"));
        _tabs.Items.Add(DownloadCategory(T("App and cores", "程序与核心"), _coreCount, _coreDetail));
        _tabs.Items.Add(DownloadCategory(T("Mode rules", "模式规则"), _rulesCount, _rulesDetail));
        _tabs.Items.Add(DownloadCategory(T("PAC rules", "PAC 规则"), _pacCount, _pacDetail));
        _tabs.Items.Add(CategoryHeading(T("History", "历史")));
        var history = Category(T("Download history", "下载记录"));
        history.Height = 36;
        AddSelectionIndicator(history);
        _tabs.Items.Add(history);
        _tabs.SelectionChanged += (_, _) => Refresh();
        _tabs.SelectedIndex = TabCores;
        var tabs = Body(_notice, TwoColumns(_tabs, _pane, new GridLength(165)));
        tabs.RowSpacing = 0;
        Content = Ui.Page(Body(Header(T("Downloads", "下载"), _checked, _check, _apply), tabs));
    }

    private static ListViewItem DownloadCategory(string label, TextBlock count, TextBlock detail)
    {
        var item = Category(label);
        item.Content = new StackPanel { Spacing = 1, Children = { Split(Text(label, strong: true), count), detail } };
        item.Height = 54;
        item.Margin = new Thickness(0, 0, 0, 2.5);
        AddSelectionIndicator(item);
        return item;
    }

    private void RefreshCategories()
    {
        var transfer = Downloads.ActiveTransfer;
        var corePending = AvailableCores().Count(item => item.Core != transfer?.Core);
        var appPending = Downloads.IsAppUpdateAvailable && transfer is not { IsApplication: true } ? 1 : 0;
        var pending = corePending + appPending;
        var active = transfer is { PacPreset: null } ? 1 : 0;
        var hasCoreTabError = Downloads.IsProxyChannelBlocked ||
            Downloads.Errors.Keys.Any(k => k is not ("Rules" or "PAC"));
        _coreCount.Text = (pending + active).ToString();
        if (active > 0)
            _coreDetail.Text = TF("{0} updates · {1} in progress", "{0} 个更新 · {1} 个更新中", pending, active);
        else if (appPending > 0)
            _coreDetail.Text = TF("{0} updates (includes app)", "{0} 个更新（含主程序）", pending);
        else if (pending > 0)
            _coreDetail.Text = TF("{0} updates", "{0} 个更新", pending);
        else if (Downloads.Current && !hasCoreTabError)
            _coreDetail.Text = T("Up to date", "已是最新");
        else
            _coreDetail.Text = TF("{0} updates", "{0} 个更新", 0);
        _rulesCount.Text = Downloads.Rules.Count.ToString();
        if (Downloads.LastRulesSynchronized is not { } last)
        {
            _rulesDetail.Text = T("Not yet synced", "尚未同步");
        }
        else
        {
            var months = (int)((DateTimeOffset.Now - last).TotalDays / 30);
            _rulesDetail.Text = months > 0 ? TF("Synced {0} mo ago", "{0} 个月前同步", months)
                : TF("Synced {0}", "{0}同步", Format.LastUsed(last.LocalDateTime));
        }

        var pacPending = PacRuleService.RemotePresets.Count(p =>
            p != transfer?.PacPreset && Downloads.IsPacUpdateAvailable(p));
        var pacActive = transfer?.PacPreset != null ? 1 : 0;
        _pacCount.Text = (pacPending + pacActive).ToString();
        if (pacActive > 0)
        {
            _pacDetail.Text = TF("{0} updates · {1} in progress", "{0} 个更新 · {1} 个更新中", pacPending, pacActive);
        }
        else if (pacPending > 0 && Downloads.RemotePacVersion != null)
        {
            _pacDetail.Text = TF("{0} updates", "{0} 个更新", pacPending);
        }
        else if (Downloads.LastPacSynchronized is { } pacLast)
        {
            var pacMonths = (int)((DateTimeOffset.Now - pacLast).TotalDays / 30);
            _pacDetail.Text = pacMonths > 0
                ? TF("Synced {0} mo ago", "{0} 个月前同步", pacMonths)
                : TF("Synced {0}", "{0}同步", Format.LastUsed(pacLast.LocalDateTime));
        }
        else
        {
            var hasBundled = PacRuleService.RemotePresets.Any(p => PacRuleService.ResolveRuleFilePath(p) != null);
            _pacDetail.Text = hasBundled ? T("Bundled", "随包内置") : T("Not yet synced", "尚未同步");
        }
    }

    internal void ShowSection(object? section)
    {
        _tabs.SelectedIndex = section switch { true => TabRules, "pac" => TabPac, _ => TabCores };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _present = true;
        Downloads.Changed += Refresh;
        Downloads.ProgressChanged += UpdateProgress;
        Downloads.RuleApplied += OnRuleApplied;
        ShowSection(e.Parameter);
        if (e.Parameter is "check") _ = Downloads.CheckAsync();
        _ = Downloads.PopulateInstalledAsync();
        Refresh();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _present = false;
        Downloads.Changed -= Refresh;
        Downloads.ProgressChanged -= UpdateProgress;
        Downloads.RuleApplied -= OnRuleApplied;
        _progress = null;
        _progressLabel = null;
        _pauseButton = _cancelButton = null;
    }

    private void OnRuleApplied(string path) => _selectedRules.Remove(path);

    private void Refresh()
    {
        if (!_present)
            return;
        _checked.Text = Downloads.Checking ? T("Checking…", "正在检查…")
            : Downloads.LastChecked is { } time ? TF("Last checked {0:HH:mm}", "上次检查 {0:HH:mm}", time) : "";
        _check.IsEnabled = !Downloads.Checking && !Downloads.Applying && Downloads.ActiveTransfer == null;

        var labels = new DownloadNoticeLabels(
            ProxyBlockedTitle: T("Proxy scene not connected", "未连接代理场景"),
            ProxyBlockedMessage: T("Connect a scene to use the current proxy, or select another download channel.",
                "请先连接场景以使用当前代理，或选择其他下载通道。"),
            CheckFailedTitle: T("Check failed", "检查失败"),
            SingleFailedTitleFormat: T("{0} check failed", "{0} 检查失败"),
            MultiFailedTitleFormat: T("{0} checks failed", "{0} 项检查失败"),
            RateLimitTitle: T("GitHub API rate limit", "GitHub API 速率限制"),
            NameSeparator: i18N.LangCode is "zh-CN" or "zh-TW" or "ja-JP" ? "、" : ", ",
            CauseSeparator: i18N.LangCode is "zh-CN" or "zh-TW" or "ja-JP" ? "：" : ": ");

        var rateMsg = ModeRuleSource.IsCurrent(Global.Settings) ? null : Downloads.FormatRateLimitError();
        DownloadNotice? notice = _tabs.SelectedIndex switch
        {
            TabCores => DownloadNoticeFormatter.FormatCoreTabNotice(
                Downloads.IsProxyChannelBlocked,
                BuildOrderedCoreTabErrors(),
                Downloads.Cores.Length + 1,
                null,
                labels),
            TabRules => DownloadNoticeFormatter.FormatSingleScopeNotice(
                Downloads.IsProxyChannelBlocked,
                Downloads.Errors.GetValueOrDefault("Rules"),
                rateMsg,
                labels),
            TabPac => DownloadNoticeFormatter.FormatSingleScopeNotice(
                Downloads.IsProxyChannelBlocked,
                Downloads.Errors.GetValueOrDefault("PAC"),
                null,
                labels),
            _ => null
        };
        var restored = notice == null && !Downloads.Checking && (_tabs.SelectedIndex switch
        {
            TabCores => Downloads.CachedReleases,
            TabRules => ModeRuleSource.IsCurrent(Global.Settings) && Downloads.CachedRules,
            TabPac => Downloads.CachedRules,
            _ => false
        });
        if (restored)
            notice = new DownloadNotice("", i18N.Translate("Showing cached versions. Check again to confirm the latest version."), false);
        _notice.Severity = restored ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        _notice.Title = notice?.Title ?? "";
        _notice.Message = notice?.Message ?? "";
        _notice.ActionButton = notice is { ShowDownloadSettingsAction: true } ? _openDownloadSettings : null;
        _notice.IsOpen = notice != null;
        _notice.Margin = new Thickness(0, 0, 0, _notice.IsOpen ? 11 : 0);
        RefreshCategories();
        foreach (var stale in _rulePreviews.Keys.Except(Downloads.Rules).ToArray())
            _rulePreviews.Remove(stale);
        _selection.Clear();
        _progress = null;
        _progressLabel = null;
        _pauseButton = _cancelButton = null;
        _pane.Content = _tabs.SelectedIndex switch
        {
            TabRules => RulesPane(),
            TabPac => PacPane(),
            TabHistory => HistoryPane(),
            _ => CoresPane()
        };
        ChangeApply();
    }

    private static List<(string Name, string Error)> BuildOrderedCoreTabErrors()
    {
        var list = new List<(string Name, string Error)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (Downloads.Errors.TryGetValue(UpdateChecker.Name, out var appErr) && seen.Add(UpdateChecker.Name))
            list.Add((UpdateChecker.Name, appErr));
        foreach (var core in Downloads.Cores)
        {
            if (Downloads.Errors.TryGetValue(core.Name, out var coreErr) && seen.Add(core.Name))
                list.Add((core.Name, coreErr));
        }
        foreach (var entry in Downloads.Errors)
        {
            if (entry.Key is not ("Rules" or "PAC") && seen.Add(entry.Key))
                list.Add((entry.Key, entry.Value));
        }
        return list;
    }

    private void ChangeApply()
    {
        var tab = _tabs.SelectedIndex;
        var isRules = tab == TabRules;
        var count = tab switch
        {
            TabRules => _selection.Count(entry => entry.Check.IsChecked == true && entry.Conflict?.SelectedIndex != 0),
            TabPac => Downloads.RemotePacVersion != null ? Downloads.PendingPacCount : PacRuleService.RemotePresets.Length,
            TabHistory => 0,
            _ => AvailableCores().Count()
        };
        var visible = tab switch
        {
            TabHistory => false,
            TabRules or TabPac => true,
            _ => count > 0
        };
        _apply.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _apply.IsEnabled = count > 0 && !Downloads.Checking && !Downloads.Applying && Downloads.ActiveTransfer == null;
        _apply.Content = isRules
            ? TF("Sync selected ({0})", "同步所选 ({0})", count)
            : tab == TabPac
                ? TF("Update all ({0})", "全部更新 ({0})", count)
                : TF("Update cores ({0})", "更新核心 ({0})", count);
    }

    private static IEnumerable<(CorePackage Core, UpdateChoice Choice)> AvailableCores() =>
        Downloads.Cores.Select(core => (Core: core, Choice: Downloads.AvailableCore(core)))
            .Where(item => item.Choice != null)
            .Select(item => (item.Core, item.Choice!));

    private FrameworkElement CoresPane()
    {
        var transfer = Downloads.ActiveTransfer;
        var canUpdate = transfer == null && !Downloads.Checking && !Downloads.Applying;
        var rows = new StackPanel
        {
            Children = { new Border
            {
                Height = 30, Padding = new Thickness(12, 0, 12, 0), Child = Caption(T("Cores", "核心"))
            } }
        };
        foreach (var core in Downloads.Cores)
        {
            var role = core.Name switch
            {
                "sing-box" => T("Extended protocols", "扩展协议"),
                "Xray-core" => "XHTTP",
                "Mihomo" => T("Default proxy", "默认代理"),
                "tun2socks" => "TUN",
                "WinTUN" => T("Driver", "驱动"),
                _ => T("Share mode", "共享模式")
            };
            var heading = Row(Text(core.Name, strong: true), Pill(role));
            var isPcap = core == Downloads.Pcap2Socks;
            if (isPcap && Downloads.PcapDependencyIssues.Count > 0 && transfer?.Core != core)
            {
                rows.Children.Add(PcapDependencyRow(heading, canUpdate));
                continue;
            }

            var current = Downloads.Installed.GetValueOrDefault(core) ?? "";
            var versions = Downloads.Versions.GetValueOrDefault(core);
            var next = Downloads.LatestStable(core);
            var paths = Downloads.CoreFiles(core);
            var present = File.Exists(paths[0]);
            var incomplete = core.Recommended != null && paths.Any(File.Exists) && !Downloads.CompleteCore(paths);
            var repair = incomplete || (present && core.Recommended != null && !CoreVersion.IsStable(current) && Downloads.Installed.ContainsKey(core));
            var update = core.Recommended != null && (!present || repair)
                ? core.Release(core.Recommended.RepairVersion(present ? current : "")) : Downloads.AvailableCore(core);
            var inUse = Downloads.InUse(core);
            var options = new List<(string, Action)>();
            if (core.Repo.Length > 0 || versions?.Count > 0)
                options.Add((T("Choose version", "指定版本"), () => ChooseVersionAsync(core).Forget()));
            if (core.Recommended != null)
            {
                options.Add((T("Install from ZIP", "从 ZIP 安装"), () => RunUpdateAsync(() => ImportCoreAsync(core)).Forget()));
                if ((present || incomplete) && !inUse && paths[0] == Path.Combine(Bootstrap.BinDirectory, core.File))
                    options.Add((T("Uninstall", "卸载"), () => RunUpdateAsync(() => UninstallCoreAsync(core)).Forget()));
            }
            options.Add((T("Open release", "打开 Release"), () => Utils.Utils.Open(next?.ReleaseUrl ??
                (core.Repo.Length == 0 ? "https://www.wintun.net/" : $"https://github.com/{core.Repo}/releases"))));
            var notInstalled = !present;
            var version = Caption(incomplete ? T("Missing files", "文件不完整") : notInstalled ? T("Not installed", "未安装")
                : current.Length == 0 ? T("Version unavailable", "版本未知") : current);
            version.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
            var detail = Row(version);
            if (update != null)
            {
                if (current.Length > 0 && !repair && present)
                {
                    var target = Caption(update.Version);
                    target.Style = Resource<Style>("NetchAccentText");
                    target.FontFamily = version.FontFamily;
                    var arrow = GlyphIcon(Icons.ChevronRight, 10, target.Foreground);
                    arrow.VerticalAlignment = VerticalAlignment.Center;
                    var delta = Row(arrow, target);
                    delta.Spacing = 4;
                    detail.Children.Add(delta);
                }
                var button = AsyncButton(repair ? T("Repair", "修复") : notInstalled ? T("Download", "下载") : T("Update", "更新"),
                    () => RunUpdateAsync(async () =>
                    {
                        if (repair && present && !await ShowAsync(XamlRoot, $"{core.Name} {update.Version}",
                                Text(T("This will replace the installed core.", "此操作将替换已安装的核心。")), T("Repair", "修复")))
                            return;
                        await Downloads.InstallAsync(core, update);
                    }));
                button.IsEnabled = canUpdate;
                detail.Children.Add(button);
            }
            else if (next != null && string.Equals(next.Version, current, StringComparison.OrdinalIgnoreCase)
                && !Downloads.IsProxyChannelBlocked
                && Downloads.FreshCores && !Downloads.Errors.ContainsKey(core.Name))
            {
                var latest = StatusRow(Icons.CheckMark, T("Latest", "最新"), "NetchSuccessText", Resource<Brush>("SystemFillColorSuccessBrush"), 11);
                latest.Width = 82;
                latest.HorizontalAlignment = HorizontalAlignment.Right;
                detail.Children.Add(latest);
            }
            var more = IconButton(Icons.More, T("More actions", "更多操作"),
                flyout: Menu(options.ToArray()), style: Resource<Style>("NetchInlineButton"));
            more.IsEnabled = canUpdate;
            detail.Children.Add(more);
            if (transfer?.Core == core)
            {
                detail = ProgressView(transfer);
            }
            var row = Split(heading, detail);
            var surface = new Border
            {
                Height = transfer?.Core == core ? 44 : 45, Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6), Child = row
            };
            if (inUse)
                ToolTipService.SetToolTip(row, T("In use", "使用中"));
            if (transfer?.Core == core)
            {
                surface.Style = Resource<Style>("NetchActiveRow");
                var indicator = RowIndicator(25);
                indicator.Visibility = Visibility.Visible;
                row.Children.Add(indicator);
            }
            rows.Children.Add(surface);
        }

        var running = Downloads.Cores.Where(Downloads.InUse).Select(core => core.Name).ToArray();
        var reconnectText = Text(TF("{0} in use by “{1}”. Updating will disconnect and reconnect the scene.",
            "{0} 正被场景「{1}」使用，更新时会先断开，完成后自动重连。", string.Join(" / ", running), Session.Current.ActiveScene?.Name ?? ""));
        reconnectText.TextWrapping = TextWrapping.Wrap;
        var symbol = GlyphIcon(Icons.Warning, 12, Resource<Brush>("TextOnAccentFillColorPrimaryBrush"));
        symbol.HorizontalAlignment = HorizontalAlignment.Center;
        symbol.VerticalAlignment = VerticalAlignment.Center;
        var icon = new Border
        {
            Width = 21, Height = 21, VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(11), Style = Resource<Style>("NetchWarningIcon"),
            Child = symbol
        };
        var reconnect = new Border
        {
            Style = Resource<Style>("NetchWarningStrip"), Padding = new Thickness(13, 5, 13, 5),
            MinHeight = 40, Child = TwoColumns(icon, reconnectText, GridLength.Auto)
        };
        var currentVersion = "v" + UpdateChecker.Version;
        var release = Downloads.SelectedApp;
        var releaseUrl = release?.ReleaseUrl ?? Downloads.FallbackReleaseUrl;
        var appAvailable = release != null && Downloads.IsNewer(release.Tag, UpdateChecker.Version);
        UIElement versionLine = appAvailable
            ? new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children = { Caption(currentVersion), GlyphIcon(Icons.ChevronRight, 10, Resource<Brush>("TextFillColorSecondaryBrush")), Caption("v" + release!.Tag) }
            }
            : Caption(currentVersion);
        var appMeta = Stack(Text("Netch", 15, true), versionLine);
        if (releaseUrl != null)
        {
            var releaseNotes = new HyperlinkButton
            {
                Content = T("Release notes", "更新日志"), Padding = new Thickness(0), FontSize = 13,
                Height = 19, MinHeight = 0
            };
            releaseNotes.Click += async (_, _) =>
            {
                if (release == null)
                    Utils.Utils.Open(releaseUrl);
                else
                {
                    var notes = Text(i18N.LangCode.StartsWith("zh", StringComparison.Ordinal) ? release.Zh : release.En);
                    notes.TextWrapping = TextWrapping.Wrap;
                    notes.TextTrimming = TextTrimming.None;
                    notes.IsTextSelectionEnabled = true;
                    if (await ShowAsync(XamlRoot, $"Netch {release.Tag}", Scroll(notes), T("Open release", "打开 Release")))
                        Utils.Utils.Open(releaseUrl);
                }
            };
            appMeta.Children.Add(releaseNotes);
        }
        appMeta.Spacing = 2;
        var appButtons = Row();
        if (transfer is { IsApplication: true })
        {
            appButtons = ProgressView(transfer);
        }
        else if (appAvailable)
        {
            var button = AsyncButton(T("Update and restart", "更新并重启"),
                () => RunUpdateAsync(() => Downloads.UpdateApplicationAsync(release!)), true);
            button.IsEnabled = canUpdate;
            appButtons.Children.Add(button);
        }
        var app = Card(Split(Row(new Image { Width = 35, Height = 35, Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/Netch.png")) }, appMeta), appButtons));
        app.Padding = new Thickness(13, 7, 13, 7);
        var listCard = Card(Scroll(rows), 2);
        var layout = running.Length == 0 ? Body(app, listCard) : Body(reconnect, app, listCard);
        layout.RowSpacing = 9.5;
        return layout;
    }

    private FrameworkElement RulesPane()
    {
        var s = Global.Settings;
        var heading = Stack(Text(s.ModeRepository, 15, true), Caption($"{s.ModeBranch} · {s.ModeRepositoryPath}" +
                (Downloads.RemoteTree.Length >= 7 ? $" · {Downloads.RemoteTree[..7]}" : "")),
            Caption(TF("{0} local · {1} remote", "本地 {0} 个 · 远端 {1} 个", Global.Modes.Count, Downloads.RemoteRuleCount)));
        heading.Spacing = 3;
        var changeSource = AsyncButton(T("Change source", "更换来源"), ChangeSourceAsync);
        changeSource.IsEnabled = Downloads.ActiveTransfer == null && !Downloads.Applying && !Downloads.Checking;
        var card = Card(Split(heading, changeSource));
        card.Padding = new Thickness(13, 10, 13, 10);
        if (Downloads.Rules.Count == 0)
        {
            var message = Downloads.RemoteRuleCount == 0 || Downloads.Errors.ContainsKey("Rules") ||
                          ModeRuleSource.IsCurrent(Global.Settings) && !Downloads.FreshRules
                ? T("Check for updates to load online rules.", "检查更新以读取在线规则。")
                : T("No rule updates.", "没有可同步的规则。");
            return Body(card, EmptyStateCard(message));
        }

        var list = new StackPanel();
        foreach (var group in Downloads.Rules.GroupBy(rule => rule.Kind).OrderBy(group => group.Key))
        {
            var title = group.Key switch
            {
                RuleChangeKind.Added => T("Added", "新增"),
                RuleChangeKind.Updated => T("Updated", "更新"),
                _ => T("Conflict", "冲突")
            };
            var entries = new List<CheckBox>();
            var groupName = $"{title} · {group.Count()}";
            var groupBox = RuleCheckBox(groupName);
            groupBox.IsThreeState = true;
            var updatingGroup = false;
            var headingText = Caption(groupName);
            headingText.Tapped += (_, _) => { if (groupBox.IsEnabled) ToggleGroup(); };
            list.Children.Add(new Border
            {
                Height = 31, Padding = new Thickness(12, 0, 12, 0),
                Child = TwoColumns(groupBox, headingText, GridLength.Auto, 6)
            });
            groupBox.Checked += (_, _) => ToggleGroup();
            groupBox.Unchecked += (_, _) => ToggleGroup();
            groupBox.Indeterminate += (_, _) => ToggleGroup();
            void ToggleGroup()
            {
                if (updatingGroup)
                    return;
                var eligible = entries.Where(entry => entry.IsEnabled).ToArray();
                var check = eligible.Any(entry => entry.IsChecked != true);
                updatingGroup = true;
                foreach (var entry in eligible)
                    entry.IsChecked = check;
                updatingGroup = false;
                UpdateGroup();
            }
            void UpdateGroup()
            {
                if (updatingGroup)
                    return;
                var eligible = entries.Count(entry => entry.IsEnabled);
                var selected = entries.Count(entry => entry.IsEnabled && entry.IsChecked == true);
                updatingGroup = true;
                groupBox.IsEnabled = eligible > 0;
                groupBox.IsChecked = selected == 0 ? false : selected == eligible ? true : null;
                updatingGroup = false;
            }
            foreach (var rule in group.OrderBy(rule => rule.Path, StringComparer.OrdinalIgnoreCase))
            {
                var checkedBox = RuleCheckBox(rule.Path);
                var previous = _selectedRules.GetValueOrDefault(rule.Path, (rule.Kind != RuleChangeKind.Conflict, 0));
                checkedBox.IsChecked = previous.Item1;
                entries.Add(checkedBox);
                ComboBox? action = null;
                var actions = Row();
                if (rule.Kind == RuleChangeKind.Conflict)
                {
                    checkedBox.IsEnabled = previous.Item2 != 0;
                    action = Choice(T("Resolve conflict", "冲突处理"),
                        [T("Keep local", "保留本地"), T("Use remote", "使用远端"), T("Save a copy", "另存为副本")], previous.Item2);
                    action.Width = 98;
                    action.Padding = new Thickness(8, 0, 2, 0);
                    action.MinWidth = 0;
                    action.SelectionChanged += (_, _) =>
                    {
                        checkedBox.IsEnabled = action.SelectedIndex > 0;
                        checkedBox.IsChecked = checkedBox.IsEnabled;
                        SaveSelection();
                    };
                    actions.Children.Add(action);
                }

                var preview = Caption("");
                preview.TextAlignment = TextAlignment.Right;
                var removedPreview = Caption("");
                var previewColumn = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Width = 106,
                    HorizontalAlignment = HorizontalAlignment.Right };
                var previewEnd = new Grid { Width = 106 };
                previewEnd.Children.Add(previewColumn);
                if (rule.Kind != RuleChangeKind.Conflict)
                    actions.Children.Add(previewEnd);
                async Task ShowDiffAsync()
                {
                    var (added, removed) = await Downloads.DiffAsync(rule);
                    if (rule.Kind != RuleChangeKind.Conflict)
                    {
                        _rulePreviews[rule] = Task.FromResult((added, removed));
                        SetPreview(added.Length, removed.Length);
                    }
                    var diffText = string.Join(Environment.NewLine,
                        removed.Select(line => "− " + line).Concat(added.Select(line => "+ " + line)));
                    if (added.Length == 0 && removed.Length == 0 && rule.LocalSha != rule.Sha)
                        diffText = rule.Kind == RuleChangeKind.Conflict
                            ? T("No non-empty rule lines were added or removed, but the file bytes still differ (for example, blank lines, line order, duplicate entries, line endings, or a final newline). Conflicts default to keeping the local file; choose Use remote to sync it.",
                                "没有非空规则行被新增或删除，但文件字节仍有差异（例如空白行、行顺序、重复项、行尾或末尾换行）。冲突默认保留本地；如需同步，请选择“使用远端”。")
                            : T("No non-empty rule lines were added or removed, but the file bytes still differ (for example, blank lines, line order, duplicate entries, line endings, or a final newline). Syncing will write the remote file.",
                                "没有非空规则行被新增或删除，但文件字节仍有差异（例如空白行、行顺序、重复项、行尾或末尾换行）。同步会写入远端文件。");
                    var diff = Input($"+{added.Length}  −{removed.Length}", diffText, multiline: true);
                    diff.IsReadOnly = true;
                    await ShowAsync(XamlRoot, rule.Path, diff);
                }

                if (rule.Kind == RuleChangeKind.Updated)
                {
                    preview.FontFamily = removedPreview.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
                    removedPreview.Style = Resource<Style>("NetchErrorText");
                    var delta = Row(preview, removedPreview);
                    delta.Spacing = 4;
                    delta.HorizontalAlignment = HorizontalAlignment.Right;
                    previewColumn.Children.Add(new Grid { Width = 72, Children = { delta } });
                    var link = AsyncButton(T("Diff", "差异"), ShowDiffAsync);
                    link.Style = Resource<Style>("NetchInlineButton");
                    previewColumn.Children.Add(link);
                }
                else if (rule.Kind == RuleChangeKind.Added)
                {
                    preview.Width = 106;
                    previewColumn.Children.Add(preview);
                }
                var titleText = Text(rule.Path);
                titleText.Tapped += (_, _) => { if (checkedBox.IsEnabled) checkedBox.IsChecked = checkedBox.IsChecked != true; };
                var titlePanel = rule.Kind == RuleChangeKind.Conflict
                    ? new StackPanel { Children = { titleText, Caption(T("Both local and remote changed", "本地已修改，远端也有更新")) } }
                    : (UIElement)titleText;
                ((FrameworkElement)titlePanel).VerticalAlignment = VerticalAlignment.Center;
                actions.VerticalAlignment = VerticalAlignment.Center;
                var nameAndCheck = TwoColumns(checkedBox, titlePanel, GridLength.Auto, 6);
                var row = Split(nameAndCheck, actions);
                var surface = new Border
                {
                    Child = row, Height = rule.Kind == RuleChangeKind.Conflict ? 51 : 33,
                    Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(6)
                };
                if (action != null)
                {
                    var indicator = RowIndicator(31);
                    row.Children.Add(indicator);
                    action.GotFocus += (_, _) =>
                    {
                        surface.Style = Resource<Style>("NetchActiveRow");
                        indicator.Visibility = Visibility.Visible;
                    };
                    action.LostFocus += (_, _) =>
                    {
                        surface.ClearValue(FrameworkElement.StyleProperty);
                        indicator.Visibility = Visibility.Collapsed;
                    };
                    surface.ContextFlyout = Menu((T("Diff", "差异"), () => ShowRuleDiffAsync().Forget()));
                    async Task ShowRuleDiffAsync()
                    {
                        try { await ShowDiffAsync(); }
                        catch (Exception ex) { await ShowAsync(XamlRoot, rule.Path, Text(ex.Message)); }
                    }
                }
                else
                    row.EffectiveViewportChanged += LoadPreview;
                list.Children.Add(surface);
                async void LoadPreview(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
                {
                    if (sender.ActualHeight <= 0 || args.BringIntoViewDistanceY >= sender.ActualHeight)
                        return;
                    sender.EffectiveViewportChanged -= LoadPreview;
                    try
                    {
                        if (!_rulePreviews.TryGetValue(rule, out var pending))
                            _rulePreviews[rule] = pending = Downloads.DiffAsync(rule);
                        var (added, removed) = await pending;
                        SetPreview(added.Length, removed.Length);
                    }
                    catch (Exception e)
                    {
                        _rulePreviews.Remove(rule);
                        Log.Debug(e, "Read rule preview {Rule}", rule.Path);
                    }
                }
                void SetPreview(int added, int removed)
                {
                    if (rule.Kind == RuleChangeKind.Added)
                    {
                        preview.Text = TF("{0} rules", "{0} 条规则", added);
                        return;
                    }

                    preview.Style = Resource<Style>(added > 0 ? "NetchSuccessText" : "NetchSecondaryText");
                    preview.Text = added > 0 ? $"+{added}" : removed == 0
                        ? rule.LocalSha == rule.Sha ? T("Rules unchanged", "规则未变") : T("File bytes differ", "文件字节不同")
                        : "";
                    preview.Visibility = preview.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                    removedPreview.Text = removed > 0 ? $"−{removed}" : "";
                    removedPreview.Visibility = removed > 0 ? Visibility.Visible : Visibility.Collapsed;
                }
                _selection.Add((rule, checkedBox, action));
                checkedBox.Checked += (_, _) => SaveSelection();
                checkedBox.Unchecked += (_, _) => SaveSelection();

                void SaveSelection()
                {
                    _selectedRules[rule.Path] = (checkedBox.IsChecked == true, action?.SelectedIndex ?? 0);
                    UpdateGroup();
                    ChangeApply();
                }
            }
            UpdateGroup();
        }
        return Body(card, Card(Scroll(list), 2));
    }

    private FrameworkElement PacPane()
    {
        var transfer = Downloads.ActiveTransfer;
        var canUpdate = transfer == null && !Downloads.Checking && !Downloads.Applying;
        var branchInfo = $"{PacRuleService.Branch}" +
            (string.IsNullOrWhiteSpace(Downloads.RemotePacVersion) ? "" : $" · {Downloads.RemotePacVersion}");
        var heading = Stack(
            Text(PacRuleService.Repository, 15, true),
            Caption(branchInfo),
            Caption(T("Proxy list, GFWList, and China direct domain lists for WebProxy PAC.",
                "网页代理 PAC 使用的海外代理、精简 GFW 与中国大陆直连域名表。")));
        heading.Spacing = 3;
        var openRepo = Button(T("Open repository", "打开仓库"), () => Utils.Utils.Open(Downloads.RemotePacReleaseUrl));
        var sourceCard = Card(Split(heading, openRepo));
        sourceCard.Padding = new Thickness(13, 10, 13, 10);

        var rows = new StackPanel
        {
            Children =
            {
                new Border
                {
                    Height = 30, Padding = new Thickness(12, 0, 12, 0),
                    Child = Caption(T("PAC rule lists", "PAC 规则表"))
                }
            }
        };

        var font = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
        foreach (var preset in PacRuleService.RemotePresets)
        {
            var file = PacRuleService.GetFileName(preset) ?? "";
            var status = PacRuleService.GetRuleStatus(preset);
            var installedVer = Downloads.InstalledPacVersion(preset, status);
            var hasUpdate = PacRuleService.IsUpdateAvailable(status, installedVer, Downloads.RemotePacVersion);

            var presetName = preset switch
            {
                PacRulePreset.ProxyList => T("Proxy list (Loyalsoldier · overseas)", "海外代理列表（Loyalsoldier · proxy-list）"),
                PacRulePreset.GfwList => T("GFWList (Loyalsoldier · lightweight)", "精简 GFWList（Loyalsoldier · gfw）"),
                _ => T("Bypass China (Loyalsoldier · direct-list)", "绕过中国大陆（Loyalsoldier · direct-list）")
            };
            var statusSummary = status.Exists
                ? TF("{0:N0} rules · {1}", "{0:N0} 条规则 · {1}",
                    status.RuleCount,
                    status.IsUserUpdated && status.LastWriteTime is { } dt
                        ? Format.LastUsed(dt)
                        : T("Bundled", "随包内置"))
                : T("Not downloaded yet", "尚未下载");
            var subtitle = string.IsNullOrWhiteSpace(installedVer)
                ? $"{file} · {statusSummary}"
                : $"{file} · {installedVer} · {statusSummary}";

            var info = Stack(Text(presetName, strong: true), Caption(subtitle));
            info.Spacing = 1;
            info.VerticalAlignment = VerticalAlignment.Center;

            StackPanel detail;
            if (transfer?.PacPreset == preset)
            {
                detail = ProgressView(transfer);
            }
            else
            {
                detail = Row();
                if (!status.Exists || hasUpdate || Downloads.RemotePacVersion == null)
                {
                    if (status.Exists && Downloads.RemotePacVersion is { } remoteVer)
                    {
                        var target = Caption(remoteVer);
                        target.Style = Resource<Style>("NetchAccentText");
                        target.FontFamily = font;
                        var arrow = GlyphIcon(Icons.ChevronRight, 10, target.Foreground);
                        arrow.VerticalAlignment = VerticalAlignment.Center;
                        var delta = Row(arrow, target);
                        delta.Spacing = 4;
                        detail.Children.Add(delta);
                    }

                    var button = AsyncButton(status.Exists ? T("Update", "更新") : T("Download", "下载"),
                        () => DownloadPacAsync(preset));
                    button.IsEnabled = canUpdate;
                    detail.Children.Add(button);
                }
                else if (Downloads.FreshRules && !Downloads.IsProxyChannelBlocked &&
                         !PacRuleService.IsRollback(installedVer, Downloads.RemotePacVersion))
                {
                    var latest = StatusRow(Icons.CheckMark, T("Latest", "最新"),
                        "NetchSuccessText", Resource<Brush>("SystemFillColorSuccessBrush"), 11);
                    latest.Width = 82;
                    latest.HorizontalAlignment = HorizontalAlignment.Right;
                    detail.Children.Add(latest);
                }

                var more = IconButton(Icons.More, T("More actions", "更多操作"),
                    flyout: Menu(
                        (T("Redownload", "重新下载"), () => DownloadPacAsync(preset).Forget()),
                        (T("Open release", "打开 Release"), () => Utils.Utils.Open(Downloads.RemotePacReleaseUrl))),
                    style: Resource<Style>("NetchInlineButton"));
                more.IsEnabled = canUpdate;
                detail.Children.Add(more);
            }
            detail.VerticalAlignment = VerticalAlignment.Center;

            var row = Split(info, detail);
            var surface = new Border
            {
                Height = 52, Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6), Child = row
            };
            if (transfer?.PacPreset == preset)
            {
                surface.Style = Resource<Style>("NetchActiveRow");
                var indicator = RowIndicator(28);
                indicator.Visibility = Visibility.Visible;
                row.Children.Add(indicator);
            }
            rows.Children.Add(surface);
        }

        return Body(sourceCard, Card(Scroll(rows), 2));
    }

    private static Border PcapDependencyRow(UIElement heading, bool canRecheck)
    {
        var recheck = AsyncButton(T("Recheck", "重新检测"), Downloads.PopulateInstalledAsync);
        recheck.IsEnabled = canRecheck;
        var content = Stack(Split(heading, recheck));
        foreach (var issue in Downloads.PcapDependencyIssues)
        {
            var title = Text(issue.Title, strong: true);
            title.Style = Resource<Style>("NetchWarningText");
            title.TextWrapping = TextWrapping.Wrap;
            title.TextTrimming = TextTrimming.None;
            var detail = Caption(issue.Detail);
            detail.TextWrapping = TextWrapping.Wrap;
            detail.TextTrimming = TextTrimming.None;
            var description = Stack(title, detail);
            description.Spacing = 2;
            if (issue.ActionLabel is { } label && issue.ActionTarget is { } url)
                content.Children.Add(Split(description, Button(label, () => Utils.Utils.Open(url))));
            else
                content.Children.Add(description);
        }
        return new Border { Padding = new Thickness(12, 6, 12, 9), Child = content };
    }

    private Task DownloadPacAsync(PacRulePreset preset) => RunUpdateAsync(() => Downloads.UpdatePacRuleAsync(preset));

    private async Task RunUpdateAsync(Func<Task> update)
    {
        try { await update(); }
        catch (Exception e)
        {
            Log.Warning(e, "Update failed");
            var root = (_present ? XamlRoot : null) ?? App.MainWindow?.Content?.XamlRoot;
            await ShowAsync(root, T("Update failed", "更新失败"), Text(e.Message));
        }
    }

    private static CheckBox RuleCheckBox(string label)
    {
        var check = new CheckBox { MinWidth = 0, Width = 20, VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5),
            RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = 0.85, ScaleY = 0.85 } };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, label);
        return check;
    }

    private FrameworkElement HistoryPane()
    {
        if (Downloads.History.Count == 0)
            return EmptyStateCard(T("No downloads yet.", "暂无下载记录。"));

        var rows = new ListView { Padding = new Thickness(0, 0, Ui.ScrollBarGutter, 0) };
        foreach (var item in Downloads.History)
            rows.Items.Add(new ListViewItem
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = Split(Stack(Text($"{item.Name} · {item.Version}"), Caption(item.Message ?? "")),
                    Caption($"{item.Time:g} · {(item.Success ? T("Completed", "完成") : T("Incomplete", "未完成"))}"))
            });
        return Card(rows, 4);
    }

    private static Border EmptyStateCard(string message)
    {
        var caption = Caption(message);
        caption.VerticalAlignment = VerticalAlignment.Top;
        caption.TextWrapping = TextWrapping.Wrap;
        return Card(caption);
    }

    private async Task ChangeSourceAsync()
    {
        var s = Global.Settings;
        var repo = Input(T("GitHub repository (owner/repo)", "GitHub 仓库（所有者/仓库）"), s.ModeRepository);
        var branch = Input(T("Branch", "分支"), s.ModeBranch);
        var folder = Input(T("Directory", "目录"), s.ModeRepositoryPath);
        if (await ShowAsync(XamlRoot, T("Mode rule source", "模式规则来源"), Stack(repo, branch, folder), T("Save", "保存"), () =>
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(repo.Text.Trim(), @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$") ||
                branch.Text.Trim().Length == 0 || folder.Text.Trim(' ', '/').Length == 0)
                return T("Enter a valid repository, branch, and directory.", "请输入有效的仓库、分支和目录。");
            s.ModeRepository = repo.Text.Trim();
            s.ModeBranch = branch.Text.Trim();
            s.ModeRepositoryPath = folder.Text.Trim(' ', '/');
            return null;
        }))
        {
            _selectedRules.Clear();
            _rulePreviews.Clear();
            Downloads.SourceChanged();
            await Configuration.SaveAsync();
            await Downloads.CheckAsync();
        }
    }

    private async Task ImportCoreAsync(CorePackage core)
    {
        var picker = new FileOpenPicker(App.MainWindow!.AppWindow.Id);
        picker.FileTypeFilter.Add(".zip");
        if (await picker.PickSingleFileAsync() is not { } file)
            return;

        if (await ShowAsync(XamlRoot, core.Name, Text(TF(
            "Install and run the core from {0}? Only use ZIP files you trust.",
            "安装并运行 {0} 中的核心？请仅使用可信来源的 ZIP 文件。", file.Path)), T("Install", "安装")))
            await Downloads.InstallLocalAsync(core, file.Path);
    }

    private async Task UninstallCoreAsync(CorePackage core)
    {
        if (await ShowAsync(XamlRoot, core.Name, Text(T(
            "Remove this optional core? Your nodes and settings will be kept.",
            "移除此可选核心？节点与设置会保留。")), T("Uninstall", "卸载")))
            await Downloads.UninstallAsync(core);
    }

    private async Task ChooseVersionAsync(CorePackage core)
    {
        List<UpdateChoice> choices;
        try
        {
            choices = await Downloads.LoadCoreHistoryAsync(core);
        }
        catch (Exception e)
        {
            if (_present && XamlRoot is { } root)
                await ShowAsync(root, core.Name, Text(e.Message));
            return;
        }

        if (choices.Count == 0)
        {
            if (_present && XamlRoot is { } root)
                await ShowAsync(root, core.Name, Text(T("No versions available.", "暂无可用版本。")));
            return;
        }

        var version = Choice(T("Version", "版本"), choices.Select(choice => choice.Version));
        if (_present && XamlRoot is { } dialogRoot &&
            await ShowAsync(dialogRoot, core.Name, version, T("Download", "下载")) &&
            version.SelectedIndex >= 0)
            await RunUpdateAsync(() => Downloads.InstallAsync(core, choices[version.SelectedIndex]));
    }

    private async Task ApplyAsync()
    {
        if (_tabs.SelectedIndex == TabRules)
        {
            var selected = _selection.Where(entry => entry.Check.IsEnabled && entry.Check.IsChecked == true)
                .Select(entry => (entry.Rule, Action: entry.Conflict == null ? ConflictAction.Replace : (ConflictAction)entry.Conflict.SelectedIndex)).ToArray();
            await Downloads.SyncAsync(selected);
            return;
        }

        if (_tabs.SelectedIndex == TabPac)
        {
            var targets = PacRuleService.RemotePresets
                .Where(p => Downloads.RemotePacVersion == null || Downloads.IsPacUpdateAvailable(p))
                .ToArray();
            var updated = new List<PacRulePreset>();
            try
            {
                foreach (var preset in targets)
                {
                    if (!await Downloads.UpdatePacRuleAsync(preset, reloadActiveScene: false))
                        break;
                    updated.Add(preset);
                }
            }
            finally
            {
                Downloads.ReloadActivePacSceneIfNeeded(updated);
            }
            return;
        }

        foreach (var (core, choice) in AvailableCores().ToArray())
        {
            try
            {
                if (!await Downloads.InstallAsync(core, choice))
                    break;
            }
            catch (DependencyException) when (core == Downloads.Pcap2Socks)
            {
                // The dependency issue is shown on the core row.
            }
        }
    }

    private StackPanel ProgressView(DownloadTransfer transfer)
    {
        _progress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5 };
        _progressLabel = Caption("");
        var panel = Stack(_progress, _progressLabel);
        panel.Width = 230;
        panel.Spacing = 3;
        panel.VerticalAlignment = VerticalAlignment.Center;
        var style = Resource<Style>("NetchInlineButton");
        _pauseButton = IconButton(Icons.Pause, T("Pause", "暂停"), () => Downloads.TogglePause(transfer), style: style);
        _cancelButton = IconButton(Icons.Cancel, T("Cancel", "取消"), () => Downloads.Cancel(transfer), style: style);
        UpdateProgress();
        return Row(panel, _pauseButton, _cancelButton);
    }

    private void UpdateProgress()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(UpdateProgress);
            return;
        }
        if (!_present || _progress == null || _progressLabel == null || _pauseButton == null || _cancelButton == null ||
            Downloads.ActiveTransfer is not { } transfer)
            return;
        var progress = transfer.Progress;
        _progress.IsIndeterminate = progress.Percent < 0;
        if (progress.Percent >= 0)
            _progress.Value = progress.Percent;
        var (paused, _, _, label, description) = TransferDisplay.Read(transfer, progress);
        _progressLabel.Text = label;
        ToolTipService.SetToolTip(_progressLabel, description);
        AutomationProperties.SetName(_progress, description);

        _pauseButton.Visibility = transfer.CanPause ? Visibility.Visible : Visibility.Collapsed;
        _cancelButton.IsEnabled = transfer.CanCancel;
        var pauseLabel = paused ? T("Resume", "继续") : T("Pause", "暂停");
        if (_pauseButton.Content is FontIcon icon)
            icon.Glyph = paused ? Icons.Play : Icons.Pause;
        AutomationProperties.SetName(_pauseButton, pauseLabel);
        ToolTipService.SetToolTip(_pauseButton, pauseLabel);
    }

}
