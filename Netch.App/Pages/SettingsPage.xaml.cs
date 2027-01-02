using System.Net;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using Netch.App.Dialogs;
using Netch.App.Helpers;
using Netch.App.Services;
using Netch.Controllers;
using Netch.Enums;
using Netch.Models;
using Netch.Services;
using Netch.Utils;
using Windows.System;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Pages;

public sealed partial class SettingsPage : Page
{
    private static readonly object OptionalDividerTag = new();
    private static readonly object AddCustomSentinel = new();

    private enum SettingsCategory
    {
        General,
        Network,
        Cores,
        Updates,
        Maintenance
    }

    private readonly ListView _categories = Categories();
    private readonly ContentControl _pane = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly InfoBar _settingsError = new()
    {
        Severity = InfoBarSeverity.Error,
        Title = T("Setting could not be changed", "无法更改设置"),
        IsClosable = true
    };

    public SettingsPage()
    {
        InitializeComponent();
        _settingsError.Closed += (_, _) => _settingsError.Margin = new Thickness(0);

        _categories.Items.Add(CategoryItem(Icons.Settings, T("General", "常规"), SettingsCategory.General));
        _categories.Items.Add(CategoryItem(Icons.NetworkPort, T("Network", "网络"), SettingsCategory.Network));
        _categories.Items.Add(CategoryItem(Icons.Flash, T("Cores", "内核"), SettingsCategory.Cores));
        _categories.Items.Add(CategoryItem(Icons.Download, T("Updates and downloads", "更新与下载"), SettingsCategory.Updates));
        _categories.Items.Add(CategoryItem(Icons.Repair, T("Maintenance", "维护"), SettingsCategory.Maintenance));
        _categories.SelectionChanged += (_, _) =>
        {
            if (_categories.SelectedItem is ListViewItem { Tag: SettingsCategory category })
            {
                SetErrorOpen(false);
                ShowCategory(category);
            }
        };
        _categories.SelectedIndex = 0;

        var heading = Stack(Text(T("Settings", "设置"), 24, true), _settingsError);
        heading.Spacing = 0;
        var categoryWidth = i18N.LangCode is "zh-CN" or "zh-TW" ? 165 : 224;
        Content = Ui.Page(Body(heading, TwoColumns(_categories, _pane, new GridLength(categoryWidth))));
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is "updates" or "network")
        {
            var category = e.Parameter is "network" ? SettingsCategory.Network : SettingsCategory.Updates;
            _categories.SelectedItem = _categories.Items.OfType<ListViewItem>().First(item => item.Tag is SettingsCategory c && c == category);
        }
    }

    private void ShowCategory(SettingsCategory category)
    {
        var body = category switch
        {
            SettingsCategory.Network => NetworkPane(),
            SettingsCategory.Cores => CoresPane(),
            SettingsCategory.Updates => UpdatesPane(),
            SettingsCategory.Maintenance => MaintenancePane(),
            _ => GeneralPane()
        };
        body.Spacing = 14;
        body.Margin = new Thickness(0, 2, 0, 12);
        var scroll = Scroll(body);
        scroll.Margin = new Thickness(0, 0, -Ui.ScrollBarGutter, 0);
        _pane.Content = scroll;
    }

    private StackPanel GeneralPane()
    {
        var settings = Global.Settings;
        var theme = Choice(T("Appearance", "外观"),
            [T("Follow system", "跟随系统"), T("Light", "浅色"), T("Dark", "深色")], (int)settings.Theme);
        BindSelection(theme, index => (AppTheme)index, () => settings.Theme, value => settings.Theme = value,
            () => App.ApplyTheme(settings.Theme));

        var languages = i18N.GetTranslateList().ToArray();
        var language = Choice(T("Language", "语言"),
            languages.Select(s => s == "System" ? T("Follow system", "跟随系统") : i18N.GetDisplayName(s)),
            Math.Max(0, Array.FindIndex(languages, s => string.Equals(s, settings.Language, StringComparison.OrdinalIgnoreCase))));
        BindSelection(language, index => languages[index], () => settings.Language, value => settings.Language = value, () =>
        {
            i18N.Load(settings.Language);
            ModeService.Instance.Sort();
            App.MainWindow?.ReloadLanguage();
        });

        var startup = SettingToggle(settings.RunAtStartup, b =>
        {
            settings.RunAtStartup = b;
            Utils.Utils.RegisterNetchStartupItem();
        });
        var autoStart = SettingToggle(settings.StartWhenOpened, v => settings.StartWhenOpened = v);
        var minimizeOnStart = SettingToggle(settings.MinimizeWhenStarted, v => settings.MinimizeWhenStarted = v);
        var close = Choice(T("When closing the window", "关闭窗口时"),
            [T("Minimize to tray", "最小化到托盘"), T("Exit", "退出")], settings.ExitWhenClosed ? 1 : 0);
        BindSelection(close, index => index == 1, () => settings.ExitWhenClosed, value => settings.ExitWhenClosed = value);

        return Stack(
            Group(T("Appearance and language", "外观与语言"),
                SettingRow(Icons.Theme, T("Appearance", "外观"), theme),
                SettingRow(Icons.Language, T("Language", "语言"), language)),
            Group(T("Startup and window", "启动与窗口"),
                SettingRow(Icons.Power, T("Start at sign-in", "开机启动"), startup, T("Run as administrator", "以管理员身份启动")),
                SettingRow(Icons.Play, T("Start automatically at launch", "启动后自动开启"), autoStart,
                    T("Connect the last used scene", "自动连接最近使用的场景")),
                SettingRow(Icons.Minimize, T("Minimize to tray when started", "启动后最小化到托盘"), minimizeOnStart),
                SettingRow(Icons.CloseWindow, T("When closing the window", "关闭窗口时"), close)));
    }

    private StackPanel NetworkPane()
    {
        var settings = Global.Settings;
        var port = NumericBox(T("Local mixed port", "本地混合端口"), settings.Socks5LocalPort,
            raw => ushort.TryParse(raw, out var value) && value > 0
                ? (true, value, null)
                : (false, 0, T("Enter a port between 1 and 65535.", "请输入 1 至 65535 之间的端口。")),
            () => settings.Socks5LocalPort,
            value => settings.Socks5LocalPort = (ushort)value);

        var lan = SettingToggle(settings.LocalAddress, b => b ? "0.0.0.0" : "127.0.0.1", address => settings.LocalAddress = address);

        static string ProbeSummary(Setting setting) =>
            $"{Format.ProbeModeLabel(setting.DelayTestMode)} · {setting.DelayTestTimeout} ms · {EndpointPresetHelper.FormatStunEndpoint(setting.STUN_Server, setting.STUN_Server_Port)}";
        var probeSummary = SummaryText(ProbeSummary(settings));
        var webProxySummary = SummaryText(TF("Port {0}", "端口 {0}", settings.WebProxy.PacPort));
        var dnsSummary = SummaryText(settings.OutboundDNS, mono: true);
        var agentSummary = SummaryText(SubscriptionUserAgentPicker.DefaultName());

        return Stack(
            ProcessDriverGroup(),
            Group(T("Local proxy", "本地代理"),
                SettingRow(Icons.NetworkPort, T("Local mixed port", "本地混合端口"), port, "SOCKS5 / HTTP"),
                SettingRow(Icons.Share, T("Allow LAN connections", "允许局域网连接"), lan, T("Listen on 0.0.0.0", "监听 0.0.0.0"))),
            Group(T("Probing, web proxy and DNS", "测速 · 网页代理 · DNS"),
                ActionSettingRow(Icons.Probe, T("Latency test · STUN", "测速方式 · STUN"), probeSummary, async () =>
                {
                    await EditProbeAsync();
                    probeSummary.Text = ProbeSummary(settings);
                }),
                ActionSettingRow(Icons.Globe, T("Web proxy · PAC", "网页代理 · PAC"), webProxySummary, async () =>
                {
                    await EditWebProxyAsync();
                    webProxySummary.Text = TF("Port {0}", "端口 {0}", settings.WebProxy.PacPort);
                }, T("PAC port and default bypass list", "PAC 端口与默认绕过列表")),
                ActionSettingRow(Icons.Dns, "DNS", dnsSummary, async () =>
                {
                    await EditDnsAsync();
                    dnsSummary.Text = settings.OutboundDNS;
                }, T("AioDNS · Outbound DNS", "AioDNS · 出站 DNS"))),
            Group(T("Subscriptions", "订阅"),
                ActionSettingRow(Icons.Link, T("Subscription User-Agent", "订阅 User-Agent"), agentSummary, async () =>
                {
                    await EditSubscriptionUserAgentsAsync();
                    agentSummary.Text = SubscriptionUserAgentPicker.DefaultName();
                })));
    }

    private StackPanel ProcessDriverGroup()
    {
        var session = Session.Current;
        var settings = Global.Settings.Redirector;
        var label = T("Selected driver", "所选驱动");
        var drivers = new[] { ProcessDriver.NF, ProcessDriver.WinDivert };
        var choice = Choice(label, [T("NF (default)", "NF（默认）"), "WinDivert"], Array.IndexOf(drivers, settings.Driver));
        var selection = SettingRow(Icons.Switch, label, choice);
        var releaseTitle = i18N.Translate("End WinDivert protection");
        var release = AsyncButton(releaseTitle, async () =>
        {
            if (session.IsIdle && WinDivertController.CanReleaseProtection &&
                await ShowAsync(XamlRoot, releaseTitle,
                    Text(i18N.Translate("Protected apps may connect directly and expose your IP address. Continue?")),
                    i18N.Translate("Allow direct connections")) && session.IsIdle)
                await WinDivertController.ReleaseAfterConfirmationAsync();
        });
        var active = SummaryText("");
        var reason = Caption("");
        reason.TextWrapping = TextWrapping.Wrap;
        reason.TextTrimming = TextTrimming.None;
        reason.Margin = new Thickness(14, 9, 14, 10);
        var (notice, showNotice) = OptionalRow(reason);

        void Refresh()
        {
            choice.IsEnabled = session.CanChangeDriver;
            release.Visibility = session.CanChangeDriver && WinDivertController.CanReleaseProtection
                ? Visibility.Visible : Visibility.Collapsed;
            var running = MainController.ActiveProcessDriver;
            ushort winDivertPort = MainController.WinDivert?.ListenerPort ?? (ushort)0;
            active.Text = ProcessDriverDiagnostics.FormatActiveDriver(running, running == ProcessDriver.WinDivert && winDivertPort > 0 ? winDivertPort : null);
            var message = session.ProtectionNotice;
            if (message == null && running == null)
                message = string.Join(" ", EnvironmentChecker.GetIssuesForModes([new Models.Modes.ProcessMode.Redirector()])
                    .Select(issue => issue.Detail));
            reason.Text = message;
            showNotice(!string.IsNullOrEmpty(message));
        }

        void Changed(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(Session.State) or nameof(Session.IsBusy) or nameof(Session.CanChangeDriver) or nameof(Session.ProtectionNotice))
                Refresh();
        }

        ProcessDriver Select(int index) => session.CanChangeDriver ? drivers[index] :
            throw new MessageException(T("Disconnect before changing the driver.", "请先断开连接再更换驱动。"));

        BindSelection(choice, Select, () => settings.Driver, driver => settings.Driver = driver, () =>
        {
            if (session.DriverSettingsNeeded)
                session.ClearError();
            Refresh();
        }, () => session.CanChangeDriver);
        selection.Loaded += (_, _) =>
        {
            session.PropertyChanged += Changed;
            Refresh();
        };
        selection.Unloaded += (_, _) => session.PropertyChanged -= Changed;
        return Group(i18N.Translate("Process mode"), selection,
            SettingRow(Icons.Shield, T("Active driver", "运行驱动"), active), notice, release);
    }

    private async Task EditSubscriptionUserAgentsAsync()
    {
        var settings = Global.Settings;
        var previous = settings.SubscriptionUserAgent;
        var original = settings.CustomSubscriptionUserAgents;
        var favorites = original.ToList();
        var picker = new SubscriptionUserAgentPicker(previous, global: true);
        var rows = Stack();
        var name = Input(T("Name", "名称"));
        var value = Input("User-Agent");
        value.PlaceholderText = "MyClient/1.0";
        var edit = Stack(name, value);
        var list = Stack();
        var error = Caption("");
        error.Style = Resource<Style>("NetchErrorText");
        error.TextWrapping = TextWrapping.Wrap;
        int? editing = null;

        void ShowList()
        {
            editing = null;
            edit.Visibility = Visibility.Collapsed;
            list.Visibility = Visibility.Visible;
            rows.Children.Clear();
            foreach (var (index, item) in favorites.Index())
            {
                var change = IconButton(Icons.Edit, T("Edit", "编辑") + " " + item.Name, () => BeginEdit(index));
                var remove = IconButton(Icons.Delete, T("Delete", "删除") + " " + item.Name, () =>
                {
                    favorites.RemoveAt(index);
                    picker.RefreshFavorites(favorites);
                    ShowList();
                });
                var detail = Stack(Text(item.Name), Caption(item.Value));
                detail.Spacing = 1;
                ToolTipService.SetToolTip(detail, item.Value);
                rows.Children.Add(Split(detail, Row(change, remove)));
            }
        }

        void BeginEdit(int index)
        {
            editing = index;
            var item = favorites.ElementAtOrDefault(index);
            name.Text = item?.Name ?? "";
            value.Text = item?.Value ?? "";
            error.Visibility = Visibility.Collapsed;
            list.Visibility = Visibility.Collapsed;
            edit.Visibility = Visibility.Visible;
            name.Focus(FocusState.Programmatic);
        }

        string? ApplyFavorite()
        {
            if (editing is not int index)
                return null;
            var entry = new NamedUserAgent(name.Text.Trim(), value.Text.Trim());
            if (SubscriptionUserAgentPicker.ValidateFavorite(entry, favorites.Where((_, i) => i != index)) is { } message)
                return message;
            if (index == favorites.Count)
                favorites.Add(entry);
            else
                favorites[index] = entry;
            // Keep the selected value even when its former shortcut was changed or removed.
            picker.RefreshFavorites(favorites);
            ShowList();
            return null;
        }

        var add = Button(T("Add", "添加"), () => BeginEdit(favorites.Count), glyph: Icons.Add);
        list.Children.Add(Split(Text(T("Favorite User-Agents", "常用 User-Agent"), strong: true), add));
        list.Children.Add(rows);
        edit.Children.Add(error);
        edit.Children.Add(Row(Button(T("Apply", "应用"), () =>
        {
            if (ApplyFavorite() is { } message)
            {
                error.Text = message;
                error.Visibility = Visibility.Visible;
            }
        }), Button(T("Cancel", "取消"), ShowList)));
        ShowList();

        var editor = Stack(picker.View, list, edit);
        editor.Width = XamlRoot?.Size.Width > 0 ? Math.Min(440, Math.Max(280, XamlRoot.Size.Width - 110)) : 440;
        if (!await ShowAsync(XamlRoot, T("Subscription User-Agent", "订阅 User-Agent"), editor, T("Save", "保存"),
                () => ApplyFavorite() ?? picker.Validate(), contentMaxWidth: 520))
            return;

        var next = picker.Value == SubscriptionUserAgents.Chrome ? "" : picker.Value;
        await SaveSettingAsync(
            () => (settings.SubscriptionUserAgent, settings.CustomSubscriptionUserAgents) = (next, favorites),
            () => (settings.SubscriptionUserAgent, settings.CustomSubscriptionUserAgents) = (previous, original));
    }

    private StackPanel CoresPane()
    {
        var core = Global.Settings.V2RayConfig;
        var basic = core.CoreBasicItem;
        var kcp = core.KcpItem;
        var hysteria = core.HysteriaItem;

        var fpValues = Constants.Fingerprints.ToList();
        var currentFp = basic.DefFingerprint ?? "";
        if (!string.IsNullOrEmpty(currentFp) && !fpValues.Contains(currentFp))
            fpValues.Insert(0, currentFp);
        var fpLabels = fpValues.Select(fp => string.IsNullOrEmpty(fp) ? T("None", "无") : fp);
        var fingerprint = Choice(T("TLS fingerprint", "TLS 指纹"), fpLabels, Math.Max(0, fpValues.IndexOf(currentFp)));
        BindSelection(fingerprint, index => fpValues[index], () => basic.DefFingerprint ?? "", value => basic.DefFingerprint = value);

        var fragment = SettingToggle(basic.EnableFragment, v => basic.EnableFragment = v);
        var concurrency = NumericBox(T("Mux concurrency", "Mux 并发数"), core.Mux4RayItem.Concurrency ?? 8,
            NonNegativeIntValidator,
            () => core.Mux4RayItem.Concurrency ?? 8,
            n => core.Mux4RayItem.Concurrency = n);
        var (concurrencyRow, setConcurrencyVisible) = OptionalRow(SettingRow(Icons.Settings, T("Mux concurrency", "Mux 并发数"), concurrency));
        setConcurrencyVisible(basic.MuxEnabled);

        var mux = SettingToggle(basic.MuxEnabled, write: v => basic.MuxEnabled = v, saved: enabled => setConcurrencyVisible(enabled));
        var insecure = SettingToggle(basic.DefAllowInsecure, v => basic.DefAllowInsecure = v);
        var kcpSummary = SummaryText($"MTU {kcp.Mtu} · TTI {kcp.Tti}", mono: true);

        var upMbps = NumericBox(T("Upload (Mbps)", "上传（Mbps）"), hysteria.UpMbps,
            NonNegativeIntValidator, () => hysteria.UpMbps, n => hysteria.UpMbps = n);
        var downMbps = NumericBox(T("Download (Mbps)", "下载（Mbps）"), hysteria.DownMbps,
            NonNegativeIntValidator, () => hysteria.DownMbps, n => hysteria.DownMbps = n);
        var hopInterval = NumericBox(T("Hop interval (s)", "跳跃间隔（秒）"), hysteria.HopInterval,
            NonNegativeIntValidator, () => hysteria.HopInterval, n => hysteria.HopInterval = n);

        return Stack(
            BuildCustomCoresGroup(),
            Group("Xray / sing-box",
                SettingRow(Icons.Lock, T("TLS fingerprint", "TLS 指纹"), fingerprint),
                SettingRow(Icons.Filter, T("Fragment initial packets", "分片"), fragment),
                SettingRow(Icons.Switch, T("Use Mux", "Mux 多路复用"), mux,
                    T("VMess and VLESS on Xray, excluding XHTTP", "适用于 Xray 的 VMess 和 VLESS 节点，XHTTP 除外")),
                concurrencyRow,
                SettingRow(Icons.Shield, T("Allow insecure connections", "允许不安全连接"), insecure),
                ActionSettingRow(Icons.Settings, T("KCP parameters", "KCP 参数"), kcpSummary, async () =>
                {
                    if (await EditKcpAsync())
                        kcpSummary.Text = $"MTU {kcp.Mtu} · TTI {kcp.Tti}";
                })),
            Group("Hysteria",
                SettingRow(Icons.Upload, T("Upload (Mbps)", "上传（Mbps）"), upMbps),
                SettingRow(Icons.Download, T("Download (Mbps)", "下载（Mbps）"), downMbps),
                SettingRow(Icons.Refresh, T("Hop interval (s)", "跳跃间隔（秒）"), hopInterval)));
    }

    private StackPanel BuildCustomCoresGroup()
    {
        var cores = CustomCoreHelper.GetAll();
        var rows = new List<UIElement>(cores.Count + 1);
        foreach (var core in cores)
        {
            var modeLabel = core.Mode == CustomCoreMode.CliArguments && !string.IsNullOrWhiteSpace(core.ConfigTemplate)
                ? T("CLI arguments + config", "CLI 参数 + 配置模板")
                : CustomCoreModeLabel(core.Mode);
            var summary = $"{ServerHelper.GetDisplayName(core.Protocol)} · {modeLabel}" +
                (core.IsProtocolDefault ? $" · {T("Default", "默认")}" : string.Empty);
            var editRow = ActionSettingRow(Icons.Flash, core.Name, SummaryText(summary), () => EditCustomCoreAsync(core),
                CustomCoreHelper.NormalizeExecutableInput(core.ExecutablePath));
            var deleteBtn = IconButton(Icons.Delete, T("Delete", "删除"), () => DeleteCustomCoreAsync(core).Forget());
            deleteBtn.VerticalAlignment = VerticalAlignment.Center;
            deleteBtn.Margin = new Thickness(0, 0, 10, 0);
            rows.Add(Split(editRow, deleteBtn, 4));
        }

        var addSummary = cores.Count == 0
            ? T("Optional", "可选")
            : TF("{0} configured", "已配置 {0} 项", cores.Count);
        rows.Add(ActionSettingRow(Icons.Add, T("Add protocol custom core", "添加协议自定义核心"),
            SummaryText(addSummary), () => EditCustomCoreAsync(null),
            T("Bind custom CLI or modified core binary per protocol", "为指定协议绑定自定义 CLI 或魔改内核程序")));

        return Group(T("Protocol custom cores", "协议自定义核心"), rows.ToArray());
    }

    private static string CustomCoreModeLabel(CustomCoreMode mode) => mode switch
    {
        CustomCoreMode.MihomoConfig => T("Reuse Mihomo config", "复用 Mihomo 配置"),
        CustomCoreMode.SingboxConfig => T("Reuse sing-box config", "复用 sing-box 配置"),
        CustomCoreMode.XrayConfig => T("Reuse Xray config", "复用 Xray 配置"),
        _ => T("CLI arguments", "CLI 启动参数")
    };

    private async Task EditCustomCoreAsync(CustomCore? existing)
    {
        var protocols = ServerEditorHelper.GetOrderedProtocols()
            .Where(util => util.TypeName != nameof(EConfigType.ExternalCli))
            .ToArray();
        var initialProtocol = existing?.Protocol ?? EConfigType.Shadowsocks;
        var protoIndex = Math.Max(0, Array.FindIndex(protocols, u =>
            Enum.TryParse<EConfigType>(u.TypeName, out var parsed) && parsed == initialProtocol));

        var nameBox = Input(T("Name", "名称"), existing?.Name);
        var protocolBox = Choice(T("Protocol", "适用协议"), protocols.Select(ServerHelper.GetDisplayName), protoIndex);
        protocolBox.Header = T("Protocol", "适用协议");
        protocolBox.HorizontalAlignment = HorizontalAlignment.Stretch;

        EConfigType SelectedProtocol()
        {
            var pIdx = Math.Clamp(protocolBox.SelectedIndex, 0, protocols.Length - 1);
            return Enum.TryParse<EConfigType>(protocols[pIdx].TypeName, out var parsed)
                ? parsed
                : EConfigType.Shadowsocks;
        }

        var exeBox = Input(T("CLI executable", "CLI 可执行文件"), existing?.ExecutablePath);
        var browseBtn = AsyncButton(T("Browse .exe…", "浏览 .exe…"), async () =>
        {
            if (App.MainWindow is not { } window)
                return;
            var picker = new FileOpenPicker(window.AppWindow.Id);
            picker.FileTypeFilter.Add(".exe");
            if (await picker.PickSingleFileAsync() is { } file)
                exeBox.Text = file.Path;
        }, glyph: Icons.OpenFile);
        browseBtn.VerticalAlignment = VerticalAlignment.Bottom;
        var exeRow = Split(exeBox, browseBtn, 8);
        var exeHint = Caption(T(
            "Supports absolute paths or paths relative to the Netch directory.\nExample: bin\\SS-CLI.exe",
            "支持绝对路径或相对于 Netch 所在目录的路径。\n例如：bin\\SS-CLI.exe"));
        exeHint.TextWrapping = TextWrapping.Wrap;
        var exePanel = Stack(exeRow, exeHint);
        exePanel.Spacing = 5;

        var currentModes = CustomCoreHelper.GetSupportedModes(initialProtocol).ToArray();
        var initialMode = existing?.Mode ?? CustomCoreMode.CliArguments;
        if (Array.IndexOf(currentModes, initialMode) < 0)
            initialMode = CustomCoreMode.CliArguments;
        var modeIndex = Math.Max(0, Array.IndexOf(currentModes, initialMode));
        var modeBox = Choice(T("Launch mode", "启动方式"), currentModes.Select(CustomCoreModeLabel), modeIndex);
        modeBox.Header = T("Launch mode", "启动方式");
        modeBox.HorizontalAlignment = HorizontalAlignment.Stretch;

        var argsBox = Input(T("Arguments template", "参数模板"),
            existing?.ArgumentsTemplate ?? CustomCoreHelper.GetDefaultCliTemplate(initialProtocol),
            multiline: true);
        argsBox.AcceptsReturn = false;
        argsBox.MinHeight = 64;
        argsBox.MaxHeight = 120;
        ScrollViewer.SetVerticalScrollBarVisibility(argsBox, ScrollBarVisibility.Auto);

        var useConfigBox = new CheckBox
        {
            Content = T("Use config file template", "使用配置文件模板"),
            IsChecked = !string.IsNullOrWhiteSpace(existing?.ConfigTemplate)
        };
        var initialExtIdx = Math.Max(0, Array.IndexOf(CustomCoreHelper.SupportedConfigExtensions,
            CustomCoreHelper.NormalizeConfigExtension(existing?.ConfigFileExtension)));
        var extBox = Choice(T("Config file format", "配置文件格式"), CustomCoreHelper.SupportedConfigExtensions, initialExtIdx);
        extBox.Header = T("Config file format", "配置文件格式");
        extBox.HorizontalAlignment = HorizontalAlignment.Stretch;

        var configBox = Input(T("Config file template", "配置文件模板"), existing?.ConfigTemplate, multiline: true);
        configBox.FontFamily = new FontFamily("Consolas");
        configBox.MinHeight = 110;
        configBox.MaxHeight = 190;
        ScrollViewer.SetVerticalScrollBarVisibility(configBox, ScrollBarVisibility.Auto);
        var configPanel = Stack(extBox, configBox);

        TextBox lastFocusedBox = argsBox;
        argsBox.GotFocus += (_, _) => lastFocusedBox = argsBox;
        configBox.GotFocus += (_, _) => lastFocusedBox = configBox;

        var chipsHint = Caption(T("Click a placeholder to insert", "点击占位符插入（支持条件段与空值回退）"));
        var chipsPanel = new StackPanel { Spacing = 4 };
        void RebuildChips(EConfigType proto)
        {
            chipsPanel.Children.Clear();
            var tokens = CustomCoreHelper.GetPlaceholdersForProtocol(proto);
            const int maxRowChars = 40;
            StackPanel? row = null;
            var rowChars = 0;
            foreach (var token in tokens)
            {
                var weight = token.Length + 4;
                if (row == null || (row.Children.Count > 0 && rowChars + weight > maxRowChars))
                {
                    row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                    chipsPanel.Children.Add(row);
                    rowChars = 0;
                }

                var insertText = "{" + token + "}";
                var chip = new Button
                {
                    Content = insertText,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11.5,
                    Padding = new Thickness(7, 2, 7, 2),
                    MinHeight = 24,
                    MinWidth = 0
                };
                chip.Click += (_, _) =>
                {
                    var target = useConfigBox.IsChecked == true && ReferenceEquals(lastFocusedBox, configBox)
                        ? configBox
                        : argsBox;
                    var text = target.Text ?? string.Empty;
                    var start = Math.Clamp(target.SelectionStart, 0, text.Length);
                    var len = Math.Clamp(target.SelectionLength, 0, text.Length - start);
                    target.Text = text.Remove(start, len).Insert(start, insertText);
                    target.Focus(FocusState.Programmatic);
                    target.SelectionStart = start + insertText.Length;
                    target.SelectionLength = 0;
                };
                row.Children.Add(chip);
                rowChars += weight;
            }
        }
        RebuildChips(initialProtocol);

        var previewArgsText = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        var previewConfigText = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Visibility = Visibility.Collapsed
        };
        var previewCard = Card(Stack(Caption(T("Live preview", "实时预览")), previewArgsText, previewConfigText), 10);

        void RefreshPreview()
        {
            var proto = SelectedProtocol();
            var sample = CustomCoreHelper.CreateSampleServer(proto);
            var ext = CustomCoreHelper.SupportedConfigExtensions[
                Math.Clamp(extBox.SelectedIndex, 0, CustomCoreHelper.SupportedConfigExtensions.Length - 1)];
            var usingCfg = useConfigBox.IsChecked == true;
            var fakeConfigPath = usingCfg ? $@"data\custom-core-preview{ext}" : null;
            var previewPort = Global.Settings.Socks5LocalPort is > 0 ? Global.Settings.Socks5LocalPort : (ushort)2801;

            var renderedArgs = CustomCoreHelper.RenderArguments(argsBox.Text, sample, "1.2.3.4", "127.0.0.1", previewPort, fakeConfigPath);
            previewArgsText.Text = string.IsNullOrEmpty(renderedArgs) ? "—" : renderedArgs;

            if (usingCfg && !string.IsNullOrWhiteSpace(configBox.Text))
            {
                var renderedCfg = CustomCoreHelper.RenderConfigTemplate(configBox.Text, ext, sample, "1.2.3.4", "127.0.0.1", previewPort);
                if (renderedCfg.Length > 600)
                    renderedCfg = renderedCfg[..600] + "\n…";
                previewConfigText.Text = renderedCfg;
                previewConfigText.Visibility = Visibility.Visible;
            }
            else
            {
                previewConfigText.Visibility = Visibility.Collapsed;
            }
        }

        var syncing = false;
        var initialConfigPreset = CustomCoreHelper.GetPresetsForProtocol(initialProtocol)
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.ConfigTemplate));
        var previousDefaultArgs = CustomCoreHelper.NormalizeArgumentsInput(CustomCoreHelper.GetDefaultCliTemplate(initialProtocol));
        var previousDefaultConfig = CustomCoreHelper.NormalizeConfigTemplate(initialConfigPreset?.ConfigTemplate);
        var previousDefaultConfigArgs = CustomCoreHelper.NormalizeArgumentsInput(initialConfigPreset?.ArgumentsTemplate);
        StackPanel? argsPanel = null;

        void UpdateArgsPanelVisibility()
        {
            var idx = Math.Clamp(modeBox.SelectedIndex, 0, currentModes.Length - 1);
            var isCliArgs = currentModes[idx] == CustomCoreMode.CliArguments;
            if (argsPanel != null)
                argsPanel.Visibility = isCliArgs ? Visibility.Visible : Visibility.Collapsed;
            configPanel.Visibility = isCliArgs && useConfigBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            if (isCliArgs && string.IsNullOrWhiteSpace(argsBox.Text))
                argsBox.Text = CustomCoreHelper.GetDefaultCliTemplate(SelectedProtocol());
            RefreshPreview();
        }

        void ApplyPreset(CustomCorePreset preset)
        {
            syncing = true;
            try
            {
                argsBox.Text = preset.ArgumentsTemplate;
                if (!string.IsNullOrWhiteSpace(preset.ConfigTemplate))
                {
                    useConfigBox.IsChecked = true;
                    extBox.SelectedIndex = Math.Max(0, Array.IndexOf(CustomCoreHelper.SupportedConfigExtensions,
                        CustomCoreHelper.NormalizeConfigExtension(preset.ConfigFileExtension)));
                    configBox.Text = preset.ConfigTemplate;
                }
                else
                {
                    useConfigBox.IsChecked = false;
                    configBox.Text = string.Empty;
                }
            }
            finally
            {
                syncing = false;
            }
            var selectedProto = SelectedProtocol();
            var cfgPreset = CustomCoreHelper.GetPresetsForProtocol(selectedProto)
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.ConfigTemplate));
            previousDefaultArgs = CustomCoreHelper.NormalizeArgumentsInput(CustomCoreHelper.GetDefaultCliTemplate(selectedProto));
            previousDefaultConfig = CustomCoreHelper.NormalizeConfigTemplate(cfgPreset?.ConfigTemplate);
            previousDefaultConfigArgs = CustomCoreHelper.NormalizeArgumentsInput(cfgPreset?.ArgumentsTemplate);
            UpdateArgsPanelVisibility();
        }

        Button? fillBtn = null;
        fillBtn = Button(T("Fill preset", "填入常用参数"), () =>
        {
            var presets = CustomCoreHelper.GetPresetsForProtocol(SelectedProtocol());
            if (presets.Count <= 1)
            {
                if (presets.Count == 1)
                    ApplyPreset(presets[0]);
                return;
            }

            var menu = new MenuFlyout();
            foreach (var preset in presets)
            {
                var captured = preset;
                var item = new MenuFlyoutItem { Text = captured.Name };
                item.Click += (_, _) => ApplyPreset(captured);
                menu.Items.Add(item);
            }
            if (fillBtn != null)
                menu.ShowAt(fillBtn);
        });
        fillBtn.VerticalAlignment = VerticalAlignment.Center;

        argsPanel = Stack(argsBox, chipsHint, chipsPanel, Split(useConfigBox, fillBtn, 8), configPanel, previewCard);

        protocolBox.SelectionChanged += (_, _) =>
        {
            if (syncing)
                return;

            var nextProto = SelectedProtocol();
            var prevMode = currentModes[Math.Clamp(modeBox.SelectedIndex, 0, currentModes.Length - 1)];
            currentModes = CustomCoreHelper.GetSupportedModes(nextProto).ToArray();
            var nextModeIdx = Array.IndexOf(currentModes, prevMode);
            if (nextModeIdx < 0)
                nextModeIdx = 0;

            syncing = true;
            try
            {
                modeBox.ItemsSource = currentModes.Select(CustomCoreModeLabel).ToArray();
                modeBox.SelectedIndex = nextModeIdx;
                RebuildChips(nextProto);

                var nextDefaultArgs = CustomCoreHelper.GetDefaultCliTemplate(nextProto);
                var nextConfigPreset = CustomCoreHelper.GetPresetsForProtocol(nextProto)
                    .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.ConfigTemplate));
                if (existing == null)
                {
                    if (useConfigBox.IsChecked == true && nextConfigPreset != null)
                    {
                        if (string.IsNullOrWhiteSpace(configBox.Text) ||
                            string.Equals(CustomCoreHelper.NormalizeConfigTemplate(configBox.Text), previousDefaultConfig, StringComparison.Ordinal))
                        {
                            extBox.SelectedIndex = Math.Max(0, Array.IndexOf(CustomCoreHelper.SupportedConfigExtensions,
                                CustomCoreHelper.NormalizeConfigExtension(nextConfigPreset.ConfigFileExtension)));
                            configBox.Text = nextConfigPreset.ConfigTemplate;
                        }
                        if (string.IsNullOrWhiteSpace(argsBox.Text) ||
                            string.Equals(CustomCoreHelper.NormalizeArgumentsInput(argsBox.Text), previousDefaultConfigArgs, StringComparison.Ordinal))
                        {
                            argsBox.Text = nextConfigPreset.ArgumentsTemplate;
                        }
                    }
                    else if (useConfigBox.IsChecked != true &&
                        (string.IsNullOrWhiteSpace(argsBox.Text) ||
                         string.Equals(CustomCoreHelper.NormalizeArgumentsInput(argsBox.Text), previousDefaultArgs, StringComparison.Ordinal)))
                    {
                        argsBox.Text = nextDefaultArgs;
                    }
                }
                previousDefaultArgs = CustomCoreHelper.NormalizeArgumentsInput(nextDefaultArgs);
                previousDefaultConfig = CustomCoreHelper.NormalizeConfigTemplate(nextConfigPreset?.ConfigTemplate);
                previousDefaultConfigArgs = CustomCoreHelper.NormalizeArgumentsInput(nextConfigPreset?.ArgumentsTemplate);
            }
            finally
            {
                syncing = false;
            }

            UpdateArgsPanelVisibility();
        };

        modeBox.SelectionChanged += (_, _) =>
        {
            if (!syncing)
                UpdateArgsPanelVisibility();
        };

        void OnUseConfigToggled()
        {
            if (syncing)
                return;

            if (useConfigBox.IsChecked == true)
            {
                var configPreset = CustomCoreHelper.GetPresetsForProtocol(SelectedProtocol())
                    .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.ConfigTemplate));
                syncing = true;
                try
                {
                    if (string.IsNullOrWhiteSpace(configBox.Text) && configPreset != null)
                    {
                        extBox.SelectedIndex = Math.Max(0, Array.IndexOf(CustomCoreHelper.SupportedConfigExtensions,
                            CustomCoreHelper.NormalizeConfigExtension(configPreset.ConfigFileExtension)));
                        configBox.Text = configPreset.ConfigTemplate;
                    }
                    if (!argsBox.Text.Contains("{config_file}", StringComparison.OrdinalIgnoreCase))
                        argsBox.Text = configPreset?.ArgumentsTemplate ?? "-c {config_file}";
                }
                finally
                {
                    syncing = false;
                }
            }
            else if (argsBox.Text.Contains("{config_file}", StringComparison.OrdinalIgnoreCase))
            {
                syncing = true;
                try
                {
                    argsBox.Text = CustomCoreHelper.GetDefaultCliTemplate(SelectedProtocol());
                }
                finally
                {
                    syncing = false;
                }
            }

            UpdateArgsPanelVisibility();
        }

        useConfigBox.Checked += (_, _) => OnUseConfigToggled();
        useConfigBox.Unchecked += (_, _) => OnUseConfigToggled();
        extBox.SelectionChanged += (_, _) => { if (!syncing) RefreshPreview(); };
        argsBox.TextChanged += (_, _) => { if (!syncing) RefreshPreview(); };
        configBox.TextChanged += (_, _) => { if (!syncing) RefreshPreview(); };

        var defaultBox = new CheckBox
        {
            Content = T("Set as default core for this protocol", "设为该协议默认核心"),
            IsChecked = existing?.IsProtocolDefault ?? false
        };

        UpdateArgsPanelVisibility();

        var editor = Stack(nameBox, protocolBox, exePanel, modeBox, argsPanel, defaultBox);
        editor.Width = XamlRoot?.Size.Width > 0 ? Math.Min(480, Math.Max(320, XamlRoot.Size.Width - 110)) : 480;

        CustomCore? candidate = null;
        var title = existing == null
            ? T("Add protocol custom core", "添加协议自定义核心")
            : T("Edit protocol custom core", "编辑协议自定义核心");
        if (!await ShowAsync(XamlRoot, title, editor, T("Save", "保存"), () =>
        {
            var selectedProto = SelectedProtocol();
            var mIdx = Math.Clamp(modeBox.SelectedIndex, 0, currentModes.Length - 1);
            var selectedMode = currentModes[mIdx];
            var selectedExt = CustomCoreHelper.SupportedConfigExtensions[
                Math.Clamp(extBox.SelectedIndex, 0, CustomCoreHelper.SupportedConfigExtensions.Length - 1)];

            candidate = new CustomCore
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Name = nameBox.Text.Trim(),
                Protocol = selectedProto,
                ExecutablePath = CustomCoreHelper.NormalizeExecutableInput(exeBox.Text),
                Mode = selectedMode,
                ArgumentsTemplate = selectedMode == CustomCoreMode.CliArguments ? CustomCoreHelper.NormalizeArgumentsInput(argsBox.Text) : string.Empty,
                ConfigTemplate = selectedMode == CustomCoreMode.CliArguments && useConfigBox.IsChecked == true ? CustomCoreHelper.NormalizeConfigTemplate(configBox.Text) : string.Empty,
                ConfigFileExtension = CustomCoreHelper.NormalizeConfigExtension(selectedExt),
                IsProtocolDefault = defaultBox.IsChecked == true
            };
            return CustomCoreHelper.Validate(candidate) is { } err ? i18N.Translate(err) : null;
        }, contentMaxWidth: 560) || candidate == null)
            return;

        var snapshot = Global.Settings.CustomCores
            .Select(c => new CustomCore
            {
                Id = c.Id,
                Name = c.Name,
                Protocol = c.Protocol,
                ExecutablePath = c.ExecutablePath,
                Mode = c.Mode,
                ArgumentsTemplate = c.ArgumentsTemplate,
                ConfigTemplate = c.ConfigTemplate,
                ConfigFileExtension = c.ConfigFileExtension,
                IsProtocolDefault = c.IsProtocolDefault
            })
            .ToList();
        var serverOverrides = existing == null
            ? new List<(Server Server, string? CoreId)>()
            : Global.Settings.Server
                .Where(s => string.Equals(s.ProtoExtra.CustomCoreId, candidate.Id, StringComparison.OrdinalIgnoreCase))
                .Select(s => (Server: s, CoreId: s.ProtoExtra.CustomCoreId))
                .ToList();

        if (await SaveSettingAsync(
            () => CustomCoreHelper.Save(candidate),
            () =>
            {
                Global.Settings.CustomCores = snapshot;
                foreach (var (s, oldId) in serverOverrides)
                    s.ProtoExtra.CustomCoreId = oldId;
            }))
        {
            ShowCategory(SettingsCategory.Cores);
        }
    }

    private async Task DeleteCustomCoreAsync(CustomCore core)
    {
        var title = TF("Delete custom core \"{0}\"?", "删除自定义核心「{0}」？", core.Name);
        if (!await ShowAsync(XamlRoot, title,
            Text(T("Nodes and subscriptions using this core will revert to the default behavior.",
                "使用此核心的节点与订阅将恢复默认运行方式。")),
            T("Delete", "删除")))
            return;

        var coresSnapshot = Global.Settings.CustomCores.ToList();
        var serverOverrides = Global.Settings.Server
            .Where(s => string.Equals(s.ProtoExtra.CustomCoreId, core.Id, StringComparison.OrdinalIgnoreCase))
            .Select(s => (Server: s, CoreId: s.ProtoExtra.CustomCoreId))
            .ToList();
        var subOverrides = Global.Settings.Subscription
            .Where(s => string.Equals(s.CustomCoreId, core.Id, StringComparison.OrdinalIgnoreCase))
            .Select(s => (Sub: s, CoreId: s.CustomCoreId))
            .ToList();

        if (await SaveSettingAsync(
            () => CustomCoreHelper.Delete(core.Id),
            () =>
            {
                Global.Settings.CustomCores = coresSnapshot;
                foreach (var (s, oldId) in serverOverrides)
                    s.ProtoExtra.CustomCoreId = oldId;
                foreach (var (s, oldId) in subOverrides)
                    s.CustomCoreId = oldId;
            }))
        {
            ShowCategory(SettingsCategory.Cores);
        }
    }

    private StackPanel UpdatesPane()
    {
        var settings = Global.Settings;
        var channels = new[] { "GitHub", T("Current proxy", "通过当前代理"), T("GitHub mirror", "GitHub 镜像"), T("Automatic", "自动") };
        var channel = Choice(T("Download channel", "下载通道"), channels, (int)settings.DownloadChannel);

        var mirrorChoice = new ComboBox
        {
            Width = 276,
            FontFamily = new FontFamily("Consolas")
        };
        AutomationProperties.SetName(mirrorChoice, T("HTTPS mirror prefix", "HTTPS 镜像前缀"));

        var deleteMirror = IconButton(Icons.Delete, T("Remove custom entry", "删除自定义项"));
        deleteMirror.VerticalAlignment = VerticalAlignment.Center;
        deleteMirror.Margin = new Thickness(6, 0, 0, 0);
        var selectRow = Split(mirrorChoice, deleteMirror, 0);

        var inlineInput = Input(T("HTTPS mirror prefix", "HTTPS 镜像前缀"), search: true);
        inlineInput.Width = 190;
        inlineInput.PlaceholderText = "https://...";
        inlineInput.FontFamily = new FontFamily("Consolas");

        var syncingMirrors = false;
        var mirrorBusy = false;

        void RefreshDeleteButton()
        {
            var selected = mirrorChoice.SelectedItem is ComboBoxItem { Tag: string value } ? value : settings.GitHubMirror;
            deleteMirror.Visibility = EndpointPresetHelper.IsCustomValue(
                settings.CustomGitHubMirrors, Constants.GitHubMirrorPresets, selected)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        void RebuildMirrorItems(string? preferredSelection)
        {
            var normalizedPreferred = GitHubRateLimitPolicy.TryNormalizeHttpsUrl(preferredSelection, out var norm)
                ? norm
                : string.Empty;
            syncingMirrors = true;
            try
            {
                RebuildPresetItems(mirrorChoice, Constants.GitHubMirrorPresets, settings.CustomGitHubMirrors, normalizedPreferred);
                RefreshDeleteButton();
            }
            finally
            {
                syncingMirrors = false;
            }
        }

        var inlineRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };

        void EnterInlineMode()
        {
            inlineInput.Text = string.Empty;
            SetErrorOpen(false);
            selectRow.Visibility = Visibility.Collapsed;
            inlineRow.Visibility = Visibility.Visible;
            _ = DispatcherQueue.TryEnqueue(() => inlineInput.Focus(FocusState.Programmatic));
        }

        void CancelInline()
        {
            inlineInput.Text = string.Empty;
            SetErrorOpen(false);
            inlineRow.Visibility = Visibility.Collapsed;
            selectRow.Visibility = Visibility.Visible;
            RefreshDeleteButton();
        }

        Button? addMirrorBtn = null;
        Button? cancelMirrorBtn = null;

        void SetMirrorControlsEnabled(bool enabled)
        {
            channel.IsEnabled = enabled;
            mirrorChoice.IsEnabled = enabled;
            deleteMirror.IsEnabled = enabled;
            inlineInput.IsEnabled = enabled;
            if (addMirrorBtn != null) addMirrorBtn.IsEnabled = enabled;
            if (cancelMirrorBtn != null) cancelMirrorBtn.IsEnabled = enabled;
        }

        async Task CommitCustomMirrorAsync()
        {
            if (mirrorBusy)
                return;
            if (!GitHubRateLimitPolicy.TryNormalizeHttpsUrl(inlineInput.Text, out var normalized))
            {
                ReportSettingError(T("Enter a valid HTTPS URL.", "请输入有效的 HTTPS 地址。"));
                return;
            }

            SetErrorOpen(false);
            var previous = (settings.DownloadChannel, settings.GitHubMirror, Custom: settings.CustomGitHubMirrors.ToList());
            var nextCustom = settings.CustomGitHubMirrors.ToList();
            EndpointPresetHelper.RecordCustomValue(nextCustom, Constants.GitHubMirrorPresets, normalized);

            mirrorBusy = true;
            SetMirrorControlsEnabled(false);
            try
            {
                if (await SaveSettingAsync(
                    () =>
                    {
                        settings.GitHubMirror = normalized;
                        settings.CustomGitHubMirrors = nextCustom;
                    },
                    () =>
                    {
                        settings.DownloadChannel = previous.DownloadChannel;
                        settings.GitHubMirror = previous.GitHubMirror;
                        settings.CustomGitHubMirrors = previous.Custom;
                    }))
                {
                    inlineInput.Text = string.Empty;
                    inlineRow.Visibility = Visibility.Collapsed;
                    selectRow.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                channel.SelectedIndex = (int)settings.DownloadChannel;
                RebuildMirrorItems(settings.GitHubMirror);
                SetMirrorControlsEnabled(true);
                mirrorBusy = false;
            }
        }

        addMirrorBtn = Button(T("Add", "添加"), () => CommitCustomMirrorAsync().Forget(), accent: true);
        addMirrorBtn.VerticalAlignment = VerticalAlignment.Center;
        cancelMirrorBtn = Button(T("Cancel", "取消"), CancelInline);
        cancelMirrorBtn.VerticalAlignment = VerticalAlignment.Center;
        inlineRow.Children.Add(inlineInput);
        inlineRow.Children.Add(addMirrorBtn);
        inlineRow.Children.Add(cancelMirrorBtn);

        inlineInput.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                CommitCustomMirrorAsync().Forget();
            }
            else if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                CancelInline();
            }
        };

        var mirrorContainer = new StackPanel
        {
            Spacing = 0,
            Children = { selectRow, inlineRow }
        };
        var (mirrorRow, setMirrorVisible) = OptionalRow(
            SettingRow(Icons.Link, T("HTTPS mirror prefix", "HTTPS 镜像前缀"), mirrorContainer));
        setMirrorVisible(settings.DownloadChannel is DownloadChannel.GitHubMirror or DownloadChannel.Auto);
        RebuildMirrorItems(settings.GitHubMirror);

        async Task SelectMirrorAsync()
        {
            if (syncingMirrors || mirrorBusy || !mirrorChoice.IsEnabled)
                return;

            if (mirrorChoice.SelectedItem is not ComboBoxItem { Tag: var tag })
                return;

            if (ReferenceEquals(tag, AddCustomSentinel))
            {
                syncingMirrors = true;
                try
                {
                    mirrorChoice.SelectedItem = FindPresetItem(mirrorChoice, settings.GitHubMirror)
                        ?? mirrorChoice.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is string);
                    RefreshDeleteButton();
                }
                finally
                {
                    syncingMirrors = false;
                }
                EnterInlineMode();
                return;
            }

            if (tag is not string selectedMirror)
                return;

            SetErrorOpen(false);
            if (settings.DownloadChannel is DownloadChannel.GitHubMirror or DownloadChannel.Auto &&
                string.Equals(settings.GitHubMirror, selectedMirror, StringComparison.OrdinalIgnoreCase))
            {
                RefreshDeleteButton();
                return;
            }

            var previous = (settings.DownloadChannel, settings.GitHubMirror);
            mirrorBusy = true;
            SetMirrorControlsEnabled(false);
            try
            {
                await SaveSettingAsync(
                    () => settings.GitHubMirror = selectedMirror,
                    () => (settings.DownloadChannel, settings.GitHubMirror) = previous);
            }
            finally
            {
                channel.SelectedIndex = (int)settings.DownloadChannel;
                setMirrorVisible(settings.DownloadChannel is DownloadChannel.GitHubMirror or DownloadChannel.Auto);
                RebuildMirrorItems(settings.GitHubMirror);
                SetMirrorControlsEnabled(true);
                mirrorBusy = false;
            }
        }

        mirrorChoice.SelectionChanged += (_, _) => SelectMirrorAsync().Forget();

        async Task DeleteSelectedCustomMirrorAsync()
        {
            if (mirrorBusy)
                return;

            var target = mirrorChoice.SelectedItem is ComboBoxItem { Tag: string selected }
                ? selected
                : settings.GitHubMirror;
            var nextCustom = settings.CustomGitHubMirrors.ToList();
            if (!EndpointPresetHelper.RemoveCustomValue(nextCustom, Constants.GitHubMirrorPresets, target))
                return;

            var fallbackMirror = Constants.GitHubMirrorPresets[0];
            var previous = (settings.GitHubMirror, Custom: settings.CustomGitHubMirrors.ToList());
            mirrorBusy = true;
            SetMirrorControlsEnabled(false);
            try
            {
                await SaveSettingAsync(
                    () =>
                    {
                        settings.GitHubMirror = fallbackMirror;
                        settings.CustomGitHubMirrors = nextCustom;
                    },
                    () =>
                    {
                        settings.GitHubMirror = previous.GitHubMirror;
                        settings.CustomGitHubMirrors = previous.Custom;
                    });
            }
            finally
            {
                RebuildMirrorItems(settings.GitHubMirror);
                SetMirrorControlsEnabled(true);
                mirrorBusy = false;
            }
        }

        deleteMirror.Click += (_, _) => DeleteSelectedCustomMirrorAsync().Forget();

        async Task SelectChannelAsync()
        {
            if (mirrorBusy || !channel.IsEnabled || channel.SelectedIndex < 0)
                return;

            var selected = (DownloadChannel)channel.SelectedIndex;
            SetErrorOpen(false);
            if (inlineRow.Visibility == Visibility.Visible)
                CancelInline();
            setMirrorVisible(selected is DownloadChannel.GitHubMirror or DownloadChannel.Auto);

            var nextMirror = settings.GitHubMirror;
            if (selected is DownloadChannel.GitHubMirror or DownloadChannel.Auto &&
                !GitHubRateLimitPolicy.TryNormalizeHttpsUrl(settings.GitHubMirror, out nextMirror))
            {
                nextMirror = Constants.GitHubMirrorPresets[0];
            }

            if (selected == settings.DownloadChannel &&
                string.Equals(nextMirror, settings.GitHubMirror, StringComparison.OrdinalIgnoreCase))
            {
                RebuildMirrorItems(settings.GitHubMirror);
                return;
            }

            var previous = (settings.DownloadChannel, settings.GitHubMirror);
            mirrorBusy = true;
            SetMirrorControlsEnabled(false);
            try
            {
                if (await SaveSettingAsync(
                    () => (settings.DownloadChannel, settings.GitHubMirror) = (selected, nextMirror),
                    () => (settings.DownloadChannel, settings.GitHubMirror) = previous))
                {
                    Downloads.ClearProxyChannelBlocked();
                }
            }
            finally
            {
                channel.SelectedIndex = (int)settings.DownloadChannel;
                setMirrorVisible(settings.DownloadChannel is DownloadChannel.GitHubMirror or DownloadChannel.Auto);
                RebuildMirrorItems(settings.GitHubMirror);
                SetMirrorControlsEnabled(true);
                mirrorBusy = false;
            }
        }

        channel.SelectionChanged += (_, _) => SelectChannelAsync().Forget();

        var intervals = Constants.AutoCheckUpdateIntervals;
        var intervalLabels = new[]
        {
            T("Off", "关闭"),
            T("Every 6 hours", "每 6 小时"),
            T("Every 12 hours", "每 12 小时"),
            T("Daily", "每天"),
            T("Weekly", "每周")
        };
        var currentIntervalIndex = Math.Max(0, intervals.ToList().IndexOf(settings.AutoCheckUpdateIntervalHours));
        var autoUpdate = Choice(T("Automatic update checks", "自动检查更新"), intervalLabels, currentIntervalIndex);
        BindSelection(
            autoUpdate,
            index => intervals[index],
            () => settings.AutoCheckUpdateIntervalHours,
            hours =>
            {
                settings.AutoCheckUpdateIntervalHours = hours;
                settings.CheckUpdateWhenOpened = hours > 0;
            });

        var prereleases = SettingToggle(settings.CheckBetaUpdate, v => settings.CheckBetaUpdate = v);
        var appOnly = T("Only Netch can receive prereleases. Cores always use stable versions.",
            "仅 Netch 程序可接收预发布版本，核心始终使用正式版。");
        ToolTipService.SetToolTip(prereleases, appOnly);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(prereleases, appOnly);

        return Stack(
            Group(T("Download channel", "下载通道"),
                SettingRow(Icons.Download, T("Download channel", "下载通道"), channel,
                    T("Automatic tries GitHub first, then the selected mirror.", "自动模式先用 GitHub，下载失败时通过所选镜像重试一次。")),
                mirrorRow),
            Group(T("Automatic checks", "自动检查"),
                SettingRow(Icons.Refresh, T("Automatic update checks", "自动检查更新"),
                    autoUpdate,
                    T("App, cores and mode rules", "程序、核心和模式规则")),
                SettingRow(Icons.Cloud, T("Update subscriptions at launch", "打开时自动更新订阅"),
                    SettingToggle(settings.UpdateServersWhenOpened, v => settings.UpdateServersWhenOpened = v)),
                SettingRow(Icons.PreRelease, T("Include prereleases", "包含预发布版本"),
                    prereleases)));
    }

    private StackPanel MaintenancePane()
    {
        var uninstall = AsyncButton(T("Uninstall", "卸载"), UninstallAsync);
        uninstall.Style = Resource<Style>("NetchDangerButton");
        void SyncDangerBrushes()
        {
            uninstall.Resources["ButtonForegroundPointerOver"] = uninstall.Foreground;
            uninstall.Resources["ButtonForegroundPressed"] = uninstall.Foreground;
            uninstall.Resources["ButtonBorderBrushPointerOver"] = uninstall.BorderBrush;
            uninstall.Resources["ButtonBorderBrushPressed"] = uninstall.BorderBrush;
        }
        uninstall.Loaded += (_, _) => SyncDangerBrushes();
        uninstall.ActualThemeChanged += (_, _) => SyncDangerBrushes();

        return Stack(
            Group(T("System maintenance", "系统维护"),
                SettingRow(Icons.Repair, T("Flush DNS · Firewall rules", "清理 DNS · 防火墙规则"),
                    AsyncButton(T("Run", "执行"), ClearNetworkAsync),
                    T("Flush the DNS cache and remove Netch firewall rules", "清理系统 DNS 缓存并移除 Netch 防火墙规则")),
                SettingRow(Icons.Reset, T("Reset system proxy", "重置系统代理"),
                    AsyncButton(T("Reset", "重置"), ResetSystemProxyAsync),
                    T("Clear Windows system proxy and PAC settings", "清除 Windows 系统代理与 PAC 自动配置")),
                SettingRow(Icons.Warning, T("Uninstall NF driver service", "卸载 NF 驱动服务"),
                    uninstall,
                    T("Stop and uninstall the netfilter2 driver service", "停止并卸载 netfilter2 驱动服务"))),
            Group(T("WinDivert diagnostics", "WinDivert 诊断"),
                SettingRow(Icons.Shield, T("Check WinDivert components", "检查 WinDivert 组件"),
                    AsyncButton(T("Check", "检查"), CheckWinDivertAsync),
                    T("Verify WDSocks, driver files, services and protection", "校验 WDSocks、驱动文件、服务与保护状态")),
                SettingRow(Icons.FolderOpen, T("Open local component directory", "打开本地组件目录"),
                    Button(T("Open", "打开"), ProcessDriverDiagnostics.OpenLocalComponentDirectory),
                    T("Open the bin folder for driver and helper files", "打开存放驱动与辅助程序的 bin 目录"))));
    }

    private static FontIcon SecondaryIcon(string glyph, double size, double? width = null)
    {
        var icon = GlyphIcon(glyph, size);
        icon.Style = Resource<Style>("NetchSecondaryIcon");
        if (width.HasValue)
            icon.Width = width.Value;
        icon.VerticalAlignment = VerticalAlignment.Center;
        return icon;
    }

    private static ListViewItem CategoryItem(string glyph, string label, SettingsCategory category)
    {
        var row = Row(SecondaryIcon(glyph, 14, 16), Text(label, strong: true));
        row.Spacing = 8;
        var item = new ListViewItem
        {
            Content = row,
            Height = 36,
            Margin = new Thickness(0, 0, 0, 2),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Tag = category
        };
        AutomationProperties.SetName(item, label);
        AddSelectionIndicator(item);
        return item;
    }

    private static Border Divider() => new()
    {
        Height = 1,
        Margin = new Thickness(14, 0, 14, 0),
        Style = Resource<Style>("NetchDivider")
    };

    private static StackPanel Group(string title, params UIElement[] rows)
    {
        var list = new StackPanel { Spacing = 0 };
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0 && (rows[i] as FrameworkElement)?.Tag != OptionalDividerTag)
                list.Children.Add(Divider());
            list.Children.Add(rows[i]);
        }
        var heading = Text(title, 12.5, strong: true, secondary: true);
        heading.Margin = new Thickness(2, 0, 0, 6);
        return new StackPanel { Spacing = 0, Children = { heading, Card(list, 0) } };
    }

    private static (UIElement Row, Action<bool> SetVisible) OptionalRow(UIElement row)
    {
        var panel = new StackPanel
        {
            Spacing = 0,
            Tag = OptionalDividerTag,
            Children = { Divider(), row }
        };
        return (panel, visible => panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed);
    }

    private static Grid RowLabel(string iconGlyph, string title, string? description)
    {
        var glyph = SecondaryIcon(iconGlyph, 15, 18);
        UIElement label = description == null
            ? Text(title)
            : new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { Text(title), Text(description, 12, secondary: true) }
            };
        return TwoColumns(glyph, label, GridLength.Auto, 12);
    }

    private static Border SettingRow(string iconGlyph, string title, UIElement control, string? description = null)
    {
        ((FrameworkElement)control).VerticalAlignment = VerticalAlignment.Center;
        if (control is ToggleSwitch toggle)
            AutomationProperties.SetName(toggle, title);
        return new Border
        {
            MinHeight = 46,
            Padding = new Thickness(14, 8, 14, 8),
            Child = Split(RowLabel(iconGlyph, title, description), control, 12)
        };
    }

    private static Button ActionSettingRow(string iconGlyph, string title, TextBlock summary, Func<Task> action, string? description = null)
    {
        var right = Row(summary, SecondaryIcon(Icons.ChevronRight, 11));
        right.Spacing = 8;
        right.VerticalAlignment = VerticalAlignment.Center;
        var button = new Button
        {
            Style = Resource<Style>("NetchSettingRowButton"),
            Margin = new Thickness(3, 2, 3, 2),
            Content = Split(RowLabel(iconGlyph, title, description), right, 12)
        };
        AutomationProperties.SetName(button, title);
        async Task ExecuteAsync()
        {
            button.IsEnabled = false;
            try { await action(); }
            catch (Exception e)
            {
                Log.Warning(e, "{Action} failed", title);
                if (button.XamlRoot is { } root)
                    await ShowAsync(root, T("Operation failed", "操作失败"), Text(e.Message));
            }
            finally { button.IsEnabled = true; }
        }

        button.Click += (_, _) => ExecuteAsync().Forget();
        return button;
    }

    private static TextBlock SummaryText(string text, bool mono = false)
    {
        var block = Text(text, 12.5, secondary: true);
        block.MaxWidth = 220;
        if (mono)
            block.FontFamily = new FontFamily("Consolas");
        return block;
    }

    private TextBox NumericBox(string accessibleName, int initial,
        Func<string, (bool Valid, int Value, string? Error)> validate,
        Func<int> read, Action<int> write)
    {
        var box = Input(accessibleName, initial.ToString(), search: true);
        box.PlaceholderText = "";
        box.Width = 84;
        box.MinWidth = 0;
        box.FontFamily = new FontFamily("Consolas");
        var saving = false;

        async Task CommitAsync()
        {
            if (saving || !box.IsEnabled)
                return;
            var (valid, value, error) = validate(box.Text.Trim());
            if (!valid)
            {
                ReportSettingError(error ?? T("Setting could not be changed", "无法更改设置"));
                return;
            }
            SetErrorOpen(false);
            var previous = read();
            if (value == previous)
            {
                box.Text = previous.ToString();
                return;
            }
            saving = true;
            box.IsEnabled = false;
            try
            {
                await SaveSettingAsync(() => write(value), () => write(previous));
            }
            finally
            {
                box.Text = read().ToString();
                box.IsEnabled = true;
                saving = false;
            }
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                CommitAsync().Forget();
            }
        };
        box.LostFocus += (_, _) => CommitAsync().Forget();
        return box;
    }

    private static (bool Valid, int Value, string? Error) NonNegativeIntValidator(string raw) =>
        int.TryParse(raw, out var value) && value >= 0
            ? (true, value, null)
            : (false, 0, T("Enter nonnegative integers.", "请输入非负整数。"));

    private void BindSelection<T>(ComboBox choice, Func<int, T> select, Func<T> read, Action<T> write,
        Action? saved = null, Func<bool>? canChange = null)
    {
        var committedIndex = choice.SelectedIndex;
        async Task CommitSelectionAsync()
        {
            var index = choice.SelectedIndex;
            if (!choice.IsEnabled || index < 0 || index == committedIndex)
                return;
            var previous = read();
            choice.IsEnabled = false;
            try
            {
                if (await SaveSettingAsync(() => write(select(index)), () => write(previous)))
                {
                    committedIndex = index;
                    saved?.Invoke();
                }
                else
                    choice.SelectedIndex = committedIndex;
            }
            finally { choice.IsEnabled = canChange?.Invoke() ?? true; }
        }

        choice.SelectionChanged += (_, _) => CommitSelectionAsync().Forget();
    }

    private ToggleSwitch SettingToggle(bool value, Action<bool> write, Action<bool>? saved = null) =>
        SettingToggle(value, enabled => enabled, write, saved);

    private ToggleSwitch SettingToggle<T>(T value, Func<bool, T> select, Action<T> write, Action<T>? saved = null)
    {
        bool IsOn() => EqualityComparer<T>.Default.Equals(value, select(true));
        var toggle = CompactToggle(new ToggleSwitch { IsOn = IsOn() });
        toggle.Margin = new Thickness(0, 0, 2, 0);
        async Task CommitToggleAsync()
        {
            if (!toggle.IsEnabled)
                return;
            var next = select(toggle.IsOn);
            var previous = value;
            toggle.IsEnabled = false;
            try
            {
                if (await SaveSettingAsync(() => write(next), () => write(previous)))
                {
                    value = next;
                    saved?.Invoke(next);
                }
                else
                    toggle.IsOn = IsOn();
            }
            finally { toggle.IsEnabled = true; }
        }

        toggle.Toggled += (_, _) => CommitToggleAsync().Forget();
        return toggle;
    }

    private async Task<bool> SaveSettingAsync(Action apply, Action restore)
    {
        SetErrorOpen(false);
        try
        {
            await Configuration.ApplyChangeAsync(apply, restore);
            return true;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Could not save settings");
            ReportSettingError(e.Message);
            return false;
        }
    }

    private void ReportSettingError(string message) => SetErrorOpen(true, message);

    private void SetErrorOpen(bool open, string? message = null)
    {
        if (message != null)
            _settingsError.Message = message;
        _settingsError.IsOpen = open;
        _settingsError.Margin = open ? new Thickness(0, 8, 0, 0) : new Thickness(0);
    }

    private static ComboBoxItem? FindPresetItem(ComboBox box, string? value) =>
        box.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is string tag && EndpointPresetHelper.SameValue(tag, value));

    private static string RebuildPresetItems(ComboBox box, IReadOnlyList<string> presets, IReadOnlyList<string> customItems, string? selection)
    {
        var options = EndpointPresetHelper.BuildOptions(presets, customItems, selection);
        // Detach selected visual content before clearing items so WinUI never hits stale parent errors.
        box.SelectedIndex = -1;
        box.Items.Clear();

        foreach (var option in options)
        {
            var item = new ComboBoxItem { Tag = option };
            if (EndpointPresetHelper.IsCustomValue(customItems, presets, option))
            {
                var textBlock = Text(option);
                textBlock.FontFamily = new FontFamily("Consolas");
                item.Content = Split(textBlock, Pill(T("Custom", "自定义")), 8);
                item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            }
            else
            {
                item.Content = option;
                item.FontFamily = new FontFamily("Consolas");
            }
            box.Items.Add(item);
        }

        box.Items.Add(new ComboBoxItem
        {
            Tag = AddCustomSentinel,
            Content = IconContent(Icons.Add, T("Add custom…", "添加自定义…"), iconSize: 12, spacing: 6),
            Foreground = Resource<Brush>("AccentTextFillColorPrimaryBrush"),
            FontFamily = FontFamily.XamlAutoFontFamily,
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = Resource<Brush>("CardStrokeColorDefaultBrush"),
            Margin = new Thickness(0, 2, 0, 0)
        });

        var selected = FindPresetItem(box, selection?.Trim())
            ?? box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is string);
        box.SelectedItem = selected;
        return selected?.Tag as string ?? string.Empty;
    }

    private (UIElement Control, Func<string> GetValue, Func<List<string>> GetCustomItems, Func<string?> CommitPendingInput) CustomizableChoice(
        string label,
        IReadOnlyList<string> presets,
        IEnumerable<string> customItems,
        string? initialValue,
        string placeholder,
        Func<string, (bool Valid, string Normalized, string? Error)> validate)
    {
        var workingCustom = customItems.ToList();
        var initialTrimmed = (initialValue ?? string.Empty).Trim();
        if (initialTrimmed.Length > 0 &&
            !presets.Any(p => EndpointPresetHelper.SameValue(p.Trim(), initialTrimmed)))
        {
            var (valid, normalized, _) = validate(initialTrimmed);
            if (valid && normalized.Length > 0)
            {
                initialTrimmed = normalized;
                EndpointPresetHelper.RecordCustomValue(workingCustom, presets, normalized);
            }
        }

        var box = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontFamily = new FontFamily("Consolas")
        };
        AutomationProperties.SetName(box, label);

        var deleteBtn = IconButton(Icons.Delete, T("Remove custom entry", "删除自定义项"));
        deleteBtn.VerticalAlignment = VerticalAlignment.Center;
        deleteBtn.Margin = new Thickness(6, 0, 0, 0);
        var selectRow = Split(box, deleteBtn, 0);

        var inlineInput = new TextBox
        {
            PlaceholderText = placeholder,
            FontFamily = new FontFamily("Consolas"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(inlineInput, T("Add custom…", "添加自定义…"));

        var inlineError = new TextBlock
        {
            FontSize = 12,
            Style = Resource<Style>("NetchErrorText"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        var selectedValue = string.Empty;
        var syncing = false;

        void RefreshDeleteButton()
        {
            deleteBtn.Visibility = EndpointPresetHelper.IsCustomValue(workingCustom, presets, selectedValue)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        void RebuildItems(string? targetSelection)
        {
            syncing = true;
            try
            {
                selectedValue = RebuildPresetItems(box, presets, workingCustom, targetSelection);
                RefreshDeleteButton();
            }
            finally
            {
                syncing = false;
            }
        }

        var inlineRow = new Grid
        {
            ColumnSpacing = 6,
            Visibility = Visibility.Collapsed
        };

        void EnterInlineMode()
        {
            inlineInput.Text = string.Empty;
            inlineError.Visibility = Visibility.Collapsed;
            selectRow.Visibility = Visibility.Collapsed;
            inlineRow.Visibility = Visibility.Visible;
            _ = DispatcherQueue.TryEnqueue(() => inlineInput.Focus(FocusState.Programmatic));
        }

        void CancelInline()
        {
            inlineInput.Text = string.Empty;
            inlineError.Visibility = Visibility.Collapsed;
            inlineRow.Visibility = Visibility.Collapsed;
            selectRow.Visibility = Visibility.Visible;
        }

        string? TryCommitInline()
        {
            var (valid, normalized, error) = validate(inlineInput.Text.Trim());
            if (!valid || string.IsNullOrWhiteSpace(normalized))
            {
                var message = error ?? T("Setting could not be changed", "无法更改设置");
                inlineError.Text = message;
                inlineError.Visibility = Visibility.Visible;
                return message;
            }

            EndpointPresetHelper.RecordCustomValue(workingCustom, presets, normalized);
            inlineInput.Text = string.Empty;
            inlineError.Visibility = Visibility.Collapsed;
            inlineRow.Visibility = Visibility.Collapsed;
            selectRow.Visibility = Visibility.Visible;
            RebuildItems(normalized);
            return null;
        }

        string? CommitPendingInput()
        {
            if (inlineRow.Visibility != Visibility.Visible)
                return null;

            if (string.IsNullOrWhiteSpace(inlineInput.Text))
            {
                CancelInline();
                return null;
            }

            return TryCommitInline();
        }

        var confirmBtn = Button(T("Add", "添加"), () => TryCommitInline(), accent: true);
        confirmBtn.VerticalAlignment = VerticalAlignment.Center;
        var cancelBtn = Button(T("Cancel", "取消"), CancelInline);
        cancelBtn.VerticalAlignment = VerticalAlignment.Center;

        inlineRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inlineRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inlineRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inlineRow.Children.Add(inlineInput);
        Grid.SetColumn(confirmBtn, 1);
        Grid.SetColumn(cancelBtn, 2);
        inlineRow.Children.Add(confirmBtn);
        inlineRow.Children.Add(cancelBtn);

        inlineInput.TextChanged += (_, _) => inlineError.Visibility = Visibility.Collapsed;
        inlineInput.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                TryCommitInline();
            }
            else if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                CancelInline();
            }
        };

        box.SelectionChanged += (_, _) =>
        {
            if (syncing)
                return;

            if (box.SelectedItem is ComboBoxItem { Tag: var tag })
            {
                if (ReferenceEquals(tag, AddCustomSentinel))
                {
                    syncing = true;
                    try { box.SelectedItem = FindPresetItem(box, selectedValue); }
                    finally { syncing = false; }
                    EnterInlineMode();
                }
                else if (tag is string value)
                {
                    selectedValue = value;
                    RefreshDeleteButton();
                }
            }
        };

        deleteBtn.Click += (_, _) =>
        {
            if (!EndpointPresetHelper.RemoveCustomValue(workingCustom, presets, selectedValue))
                return;
            RebuildItems(presets.FirstOrDefault());
        };

        RebuildItems(initialTrimmed);

        var header = new TextBlock { Text = label };
        var container = new StackPanel
        {
            Spacing = 4,
            Children = { header, selectRow, inlineRow, inlineError }
        };

        return (container, () => selectedValue, () => workingCustom.ToList(), CommitPendingInput);
    }

    private async Task EditProbeAsync()
    {
        var s = Global.Settings;
        var stunPresets = Socks5ServerTestUtils.GetStunPresetEndpoints();
        var modes = Enum.GetValues<DelayTestMode>();
        var methodLabel = T("Default test method", "默认测速方式");
        var method = Choice(methodLabel, modes.Select(mode => Format.ProbeModeLabel(mode, descriptive: true)),
            Math.Max(0, Array.IndexOf(modes, s.DelayTestMode)));
        method.Header = methodLabel;
        method.HorizontalAlignment = HorizontalAlignment.Stretch;
        DelayTestMode SelectedMode() => modes[Math.Max(0, method.SelectedIndex)];
        bool NeedsUrl() => SelectedMode() is DelayTestMode.Hybrid or DelayTestMode.UrlTest;

        static (bool Valid, string Normalized, string? Error) ValidateTestUrl(string raw)
        {
            if (DelayTestHelper.ParseTestUrl(raw) != null)
                return (true, raw, null);
            return (false, string.Empty, T("Enter a valid HTTP or HTTPS test URL.", "请输入有效的 HTTP 或 HTTPS 测速 URL。"));
        }

        static (bool Valid, string Normalized, string? Error) ValidateStun(string raw)
        {
            if (EndpointPresetHelper.TryParseStunEndpoint(raw, out var host, out var port))
                return (true, EndpointPresetHelper.FormatStunEndpoint(host, port), null);
            return (false, string.Empty, T("Enter a valid STUN server (host or host:port).", "请输入有效的 STUN 服务器（主机或 主机:端口）。"));
        }

        var urlChoice = CustomizableChoice(
            T("Test URL", "测速 URL"),
            Constants.DelayTestUrlPresets,
            s.CustomDelayTestUrls,
            s.DelayTestUrl,
            "https://example.com/generate_204",
            ValidateTestUrl);
        var timeout = Input(T("Timeout (ms)", "超时时间（毫秒）"), s.DelayTestTimeout.ToString());
        var steady = new CheckBox
        {
            Content = T("Measure steady-state RTT (second request on same tunnel)", "测稳态延迟（同一隧道发第二次请求）"),
            IsChecked = s.DelayTestSteadySecondRequest
        };
        var interval = Input(T("Auto test interval (s, 0 = manual only)", "自动测速间隔（秒，0 为仅手动）"), s.DetectionTick.ToString());
        var stunChoice = CustomizableChoice(
            T("STUN server", "STUN 服务器"),
            stunPresets,
            s.CustomStunServers,
            EndpointPresetHelper.FormatStunEndpoint(s.STUN_Server, s.STUN_Server_Port),
            "stun.example.com:3478",
            ValidateStun);

        void SyncMethodVisibility()
        {
            var vis = NeedsUrl() ? Visibility.Visible : Visibility.Collapsed;
            urlChoice.Control.Visibility = vis;
            steady.Visibility = vis;
        }
        method.SelectionChanged += (_, _) => SyncMethodVisibility();
        SyncMethodVisibility();

        var editor = Stack(method, urlChoice.Control, timeout, steady, interval, stunChoice.Control);
        editor.Width = XamlRoot?.Size.Width > 0 ? Math.Min(440, Math.Max(320, XamlRoot.Size.Width - 110)) : 440;

        if (await ShowAsync(XamlRoot, T("Latency test · STUN", "测速方式 · STUN"),
            editor, T("Save", "保存"), () =>
        {
            if (NeedsUrl())
            {
                if (urlChoice.CommitPendingInput() is { } urlErr)
                    return urlErr;
                if (ValidateTestUrl(urlChoice.GetValue()).Error is { } error)
                    return error;
            }
            if (!int.TryParse(timeout.Text.Trim(), out var timeoutMs) ||
                timeoutMs < Constants.MinDelayTestTimeout || timeoutMs > Constants.MaxDelayTestTimeout)
                return TF("Enter a timeout between {0} and {1} ms.", "请输入 {0} 至 {1} 毫秒之间的超时时间。",
                    Constants.MinDelayTestTimeout, Constants.MaxDelayTestTimeout);
            if (!int.TryParse(interval.Text.Trim(), out var tickSeconds) ||
                (tickSeconds != 0 && (tickSeconds < 10 || tickSeconds > 86400)))
                return T("Enter 0 for manual testing, or an interval between 10 and 86400 seconds.", "请输入 0（仅手动）或 10 至 86400 秒之间的间隔。");
            if (stunChoice.CommitPendingInput() is { } stunErr)
                return stunErr;
            return ValidateStun(stunChoice.GetValue()).Error;
        }, contentMaxWidth: 520))
        {
            var nextMode = SelectedMode();
            var needsUrl = NeedsUrl();
            var nextUrl = needsUrl ? urlChoice.GetValue() : s.DelayTestUrl;
            var nextCustomUrls = urlChoice.GetCustomItems();
            if (needsUrl)
                EndpointPresetHelper.RecordCustomValue(nextCustomUrls, Constants.DelayTestUrlPresets, nextUrl);

            var nextTimeout = int.Parse(timeout.Text.Trim());
            var nextSteady = steady.IsChecked == true;
            var nextTick = int.Parse(interval.Text.Trim());
            EndpointPresetHelper.TryParseStunEndpoint(stunChoice.GetValue(), out var nextStun, out var nextStunPort);
            var formattedStun = EndpointPresetHelper.FormatStunEndpoint(nextStun, nextStunPort);
            var nextCustomStuns = stunChoice.GetCustomItems();
            EndpointPresetHelper.RecordCustomValue(nextCustomStuns, stunPresets, formattedStun);

            var previous = (
                s.DelayTestMode,
                s.ServerTCPing,
                s.DelayTestUrl,
                CustomDelayTestUrls: s.CustomDelayTestUrls.ToList(),
                s.DelayTestTimeout,
                s.DelayTestSteadySecondRequest,
                s.DetectionTick,
                s.DelayTestConfigVersion,
                s.STUN_Server,
                s.STUN_Server_Port,
                CustomStunServers: s.CustomStunServers.ToList());

            if (await SaveSettingAsync(
                () =>
                {
                    s.DelayTestMode = nextMode;
                    s.ServerTCPing = nextMode != DelayTestMode.ICMPing;
                    s.DelayTestUrl = nextUrl;
                    s.CustomDelayTestUrls = nextCustomUrls;
                    s.DelayTestTimeout = nextTimeout;
                    s.DelayTestSteadySecondRequest = nextSteady;
                    s.DetectionTick = nextTick;
                    s.DelayTestConfigVersion = 1;
                    s.STUN_Server = nextStun;
                    s.STUN_Server_Port = nextStunPort;
                    s.CustomStunServers = nextCustomStuns;
                },
                () =>
                {
                    s.DelayTestMode = previous.DelayTestMode;
                    s.ServerTCPing = previous.ServerTCPing;
                    s.DelayTestUrl = previous.DelayTestUrl;
                    s.CustomDelayTestUrls = previous.CustomDelayTestUrls;
                    s.DelayTestTimeout = previous.DelayTestTimeout;
                    s.DelayTestSteadySecondRequest = previous.DelayTestSteadySecondRequest;
                    s.DetectionTick = previous.DetectionTick;
                    s.DelayTestConfigVersion = previous.DelayTestConfigVersion;
                    s.STUN_Server = previous.STUN_Server;
                    s.STUN_Server_Port = previous.STUN_Server_Port;
                    s.CustomStunServers = previous.CustomStunServers;
                }))
            {
                DelayTestHelper.UpdateTick(false);
            }
        }
    }

    private async Task EditWebProxyAsync()
    {
        var settings = Global.Settings;
        var pacPort = Input(T("PAC port", "PAC 端口"), settings.WebProxy.PacPort.ToString());
        var defaultBypass = Input(T("Default bypass list (semicolon-separated)", "默认绕过列表（分号分隔）"), settings.WebProxy.DefaultBypass, multiline: true);
        defaultBypass.MinHeight = 76;

        if (await ShowAsync(XamlRoot, T("Web proxy · PAC", "网页代理 · PAC"),
            Stack(pacPort, defaultBypass), T("Save", "保存"), () =>
        {
            if (!ushort.TryParse(pacPort.Text.Trim(), out var portValue) || portValue == 0)
                return T("Enter a port between 1 and 65535.", "请输入 1 至 65535 之间的端口。");
            return null;
        }))
        {
            var nextPort = ushort.Parse(pacPort.Text.Trim());
            var nextBypass = string.IsNullOrWhiteSpace(defaultBypass.Text)
                ? WebProxyConfig.DefaultBypassValue
                : defaultBypass.Text.Trim();
            var previous = (settings.WebProxy.PacPort, settings.WebProxy.DefaultBypass);
            await SaveSettingAsync(
                () => (settings.WebProxy.PacPort, settings.WebProxy.DefaultBypass) = (nextPort, nextBypass),
                () => (settings.WebProxy.PacPort, settings.WebProxy.DefaultBypass) = previous);
        }
    }

    private async Task EditDnsAsync()
    {
        var settings = Global.Settings;

        static (bool Valid, string Normalized, string? Error) ValidateDnsEndpoint(string raw)
        {
            if (DnsEndpoint.TryParse(raw, out var ep))
                return (true, ep.Normalized, null);
            return (false, string.Empty, T(
                "Enter a valid upstream DNS endpoint (udp://, tcp://, tls://, or https://).",
                "请输入有效的上游 DNS 地址（支持 udp://、tcp://、tls://、https://）。"));
        }

        static (bool Valid, string Normalized, string? Error) ValidateOutboundEndpoint(string raw)
        {
            if (DnsEndpoint.NormalizeOutbound(raw) is { } endpoint)
                return (true, endpoint, null);

            return (false, string.Empty, T(
                "Enter a DNS IP with an optional port and UDP, TCP, TLS, or HTTPS transport, such as tls://1.1.1.1:853.",
                "请输入 DNS IP，可指定端口，支持 UDP、TCP、TLS 或 HTTPS，例如 tls://1.1.1.1:853。"));
        }

        var chinaChoice = CustomizableChoice(
            T("AioDNS domestic upstream", "AioDNS 国内上游"),
            Constants.AioDnsChinaPresets,
            settings.AioDNS.CustomChinaDns,
            settings.AioDNS.ChinaDNS,
            "udp:// / tls:// / https://",
            ValidateDnsEndpoint);
        var otherChoice = CustomizableChoice(
            T("AioDNS international upstream", "AioDNS 国外上游"),
            Constants.AioDnsOtherPresets,
            settings.AioDNS.CustomOtherDns,
            settings.AioDNS.OtherDNS,
            "udp:// / tls:// / https://",
            ValidateDnsEndpoint);
        var outboundChoice = CustomizableChoice(
            T("Outbound DNS", "出站 DNS"),
            Constants.OutboundDnsPresets,
            settings.CustomOutboundDns,
            settings.OutboundDNS,
            "223.5.5.5",
            ValidateOutboundEndpoint);

        var editor = Stack(chinaChoice.Control, otherChoice.Control, outboundChoice.Control);
        editor.Width = XamlRoot?.Size.Width > 0 ? Math.Min(440, Math.Max(320, XamlRoot.Size.Width - 110)) : 440;

        if (await ShowAsync(XamlRoot, "DNS", editor, T("Save", "保存"), () =>
        {
            if (chinaChoice.CommitPendingInput() is { } chinaErr)
                return chinaErr;
            if (otherChoice.CommitPendingInput() is { } otherErr)
                return otherErr;
            if (outboundChoice.CommitPendingInput() is { } outboundErr)
                return outboundErr;
            if (!DnsEndpoint.TryParse(chinaChoice.GetValue(), out _) ||
                !DnsEndpoint.TryParse(otherChoice.GetValue(), out _) ||
                DnsEndpoint.NormalizeOutbound(outboundChoice.GetValue()) is null)
            {
                return T("Enter valid upstream DNS endpoints (udp://, tcp://, tls://, or https://) and an outbound DNS endpoint.",
                    "请输入有效的上游 DNS 地址（支持 udp://、tcp://、tls://、https://）和出站 DNS 地址。");
            }
            return null;
        }, contentMaxWidth: 520))
        {
            if (!DnsEndpoint.TryParse(chinaChoice.GetValue(), out var chinaEndpoint) ||
                !DnsEndpoint.TryParse(otherChoice.GetValue(), out var otherEndpoint) ||
                DnsEndpoint.NormalizeOutbound(outboundChoice.GetValue()) is not { } nextOutbound)
                return;

            var nextChina = chinaEndpoint.Normalized;
            var nextOther = otherEndpoint.Normalized;

            var nextCustomChina = chinaChoice.GetCustomItems();
            var nextCustomOther = otherChoice.GetCustomItems();
            var nextCustomOutbound = outboundChoice.GetCustomItems();
            EndpointPresetHelper.RecordCustomValue(nextCustomChina, Constants.AioDnsChinaPresets, nextChina);
            EndpointPresetHelper.RecordCustomValue(nextCustomOther, Constants.AioDnsOtherPresets, nextOther);
            EndpointPresetHelper.RecordCustomValue(nextCustomOutbound, Constants.OutboundDnsPresets, nextOutbound);

            var previous = (
                China: settings.AioDNS.ChinaDNS,
                Other: settings.AioDNS.OtherDNS,
                Outbound: settings.OutboundDNS,
                CustomChina: settings.AioDNS.CustomChinaDns.ToList(),
                CustomOther: settings.AioDNS.CustomOtherDns.ToList(),
                CustomOutbound: settings.CustomOutboundDns.ToList());

            if (await SaveSettingAsync(
                () =>
                {
                    settings.AioDNS.ChinaDNS = nextChina;
                    settings.AioDNS.OtherDNS = nextOther;
                    settings.OutboundDNS = nextOutbound;
                    settings.AioDNS.CustomChinaDns = nextCustomChina;
                    settings.AioDNS.CustomOtherDns = nextCustomOther;
                    settings.CustomOutboundDns = nextCustomOutbound;
                },
                () =>
                {
                    settings.AioDNS.ChinaDNS = previous.China;
                    settings.AioDNS.OtherDNS = previous.Other;
                    settings.OutboundDNS = previous.Outbound;
                    settings.AioDNS.CustomChinaDns = previous.CustomChina;
                    settings.AioDNS.CustomOtherDns = previous.CustomOther;
                    settings.CustomOutboundDns = previous.CustomOutbound;
                }) &&
                !EndpointPresetHelper.SameValue(previous.Outbound, settings.OutboundDNS))
            {
                DnsUtils.ClearCache();
            }
        }
    }

    private async Task<bool> EditKcpAsync()
    {
        var kcp = Global.Settings.V2RayConfig.KcpItem;
        var congestion = new CheckBox { Content = T("KCP congestion control", "KCP 拥塞控制"), IsChecked = kcp.Congestion };
        var fields = new (string Label, int Value, int Max, Action<int> Set)[]
        {
            ("KCP MTU", kcp.Mtu, ushort.MaxValue, n => kcp.Mtu = n),
            ("KCP TTI (ms)", kcp.Tti, NodeKcpOptions.MaxTti, n => kcp.Tti = n),
            ("KCP uplink", kcp.UplinkCapacity, int.MaxValue, n => kcp.UplinkCapacity = n),
            ("KCP downlink", kcp.DownlinkCapacity, int.MaxValue, n => kcp.DownlinkCapacity = n),
            (T("KCP read buffer", "KCP 读取缓冲区") + " (MiB)", kcp.ReadBufferSize, NodeKcpOptions.MaxBufferMiB, n => kcp.ReadBufferSize = n),
            (T("KCP write buffer", "KCP 写入缓冲区") + " (MiB)", kcp.WriteBufferSize, NodeKcpOptions.MaxBufferMiB, n => kcp.WriteBufferSize = n)
        };
        var previousCongestion = kcp.Congestion;
        var editor = Stack(congestion);
        var boxes = fields.Select(field => Input(field.Label, field.Value.ToString())).ToArray();
        foreach (var box in boxes)
            editor.Children.Add(box);
        var values = new int[boxes.Length];
        if (!await ShowAsync(XamlRoot, T("KCP parameters", "KCP 参数"), editor, T("Save", "保存"), () =>
        {
            for (var i = 0; i < boxes.Length; i++)
            {
                if (!int.TryParse(boxes[i].Text, out values[i]) || values[i] < 0)
                    return T("Enter nonnegative integers.", "请输入非负整数。");
                if (values[i] > fields[i].Max)
                    return TF("Invalid value for {0}.", "{0}的值无效。", $"{fields[i].Label} (0–{fields[i].Max})");
            }
            return null;
        }))
            return false;

        var nextCongestion = congestion.IsChecked == true;
        return await SaveSettingAsync(() =>
        {
            for (var i = 0; i < fields.Length; i++)
                fields[i].Set(values[i]);
            kcp.Congestion = nextCongestion;
        }, () =>
        {
            foreach (var field in fields)
                field.Set(field.Value);
            kcp.Congestion = previousCongestion;
        });
    }

    private async Task ClearNetworkAsync()
    {
        var title = T("Flush DNS · Firewall rules", "清理 DNS · 防火墙规则");
        if (!Session.Current.IsIdle)
            throw new InvalidOperationException(T("Disconnect before maintenance.", "请先断开连接，再执行维护操作。"));
        if (!await ShowAsync(XamlRoot, title, Text(T("Flush the DNS cache and remove Netch firewall rules?", "清理 DNS 缓存并移除 Netch 防火墙规则？")), T("Run", "执行")))
            return;
        await Task.Run(() =>
        {
            NativeMethods.RefreshDNSCache();
            DnsUtils.ClearCache();
            Firewall.RemoveNetchFwRules();
        });
        await ShowAsync(XamlRoot, title, Text(T("Maintenance completed.", "维护已完成。")));
    }

    private async Task ResetSystemProxyAsync()
    {
        var title = T("Reset system proxy", "重置系统代理");
        if (!Session.Current.IsIdle)
            throw new InvalidOperationException(T("Disconnect before maintenance.", "请先断开连接，再执行维护操作。"));
        if (!await ShowAsync(XamlRoot, title, Text(T("Clear Windows system proxy and PAC settings?", "清除 Windows 系统代理与 PAC 自动配置设置？")), T("Reset", "重置")))
            return;
        await Task.Run(() =>
        {
            WinInetSystemProxyService.Instance.SetDirect();
            SystemProxyStateStore.ClearState();
        });
        await ShowAsync(XamlRoot, title, Text(T("Maintenance completed.", "维护已完成。")));
    }

    private async Task UninstallAsync()
    {
        var title = T("Uninstall NF driver service", "卸载 NF 驱动服务");
        if (!Session.Current.IsIdle || Session.Current.IsBusy)
            throw new InvalidOperationException(T("Disconnect before maintenance.", "请先断开连接，再执行维护操作。"));
        if (!await ShowAsync(XamlRoot, title, Text(T("If the netfilter2 driver is running, it will be stopped before its service is uninstalled. Continue?", "如果 netfilter2 驱动正在运行，将先停止驱动，再卸载驱动服务。是否继续？")), T("Uninstall", "卸载")))
            return;
        if (!Session.Current.IsIdle || Session.Current.IsBusy)
            throw new InvalidOperationException(T("Disconnect before maintenance.", "请先断开连接，再执行维护操作。"));
        await MainController.UninstallNFDriverAsync();
        await ShowAsync(XamlRoot, title, Text(T("Service removed.", "服务已卸载。")));
    }

    private async Task CheckWinDivertAsync()
    {
        var title = T("WinDivert diagnostics", "WinDivert 诊断");
        var protectionNotice = Session.Current.ProtectionNotice;
        var (env, snapshot) = await Task.Run(() =>
        {
            var report = EnvironmentChecker.Inspect(Global.NetchDir);
            var diag = ProcessDriverDiagnostics.Inspect(report, protectionNotice);
            return (report, diag);
        });

        var findings = ProcessDriverDiagnostics.GetWinDivertFindings(snapshot);
        var body = BuildWinDivertDiagnosticsDialogBody(snapshot, findings);
        var copyPayload = ProcessDriverDiagnostics.BuildFullDiagnosticsText(env, snapshot);
        if (await ShowAsync(XamlRoot, title, body, T("Copy diagnostics", "复制诊断信息"),
                contentMaxWidth: 520, defaultCancel: true))
        {
            Copy(copyPayload);
        }
    }

    private StackPanel BuildWinDivertDiagnosticsDialogBody(
        ProcessDriverDiagnosticsSnapshot snapshot,
        IReadOnlyList<string> findings)
    {
        string headlineText;
        string headlineStyle;
        if (snapshot.IsWinDivertSessionActive)
        {
            headlineText = snapshot.ActiveWinDivertPort is ushort port
                ? TF("WinDivert is running (TCP {0}).", "WinDivert 正在运行（TCP {0}）。", port)
                : T("WinDivert is running.", "WinDivert 正在运行。");
            headlineStyle = findings.Count == 0 ? "NetchSuccessText" : "NetchWarningText";
        }
        else if (snapshot.IsRecoveryPending ||
                 snapshot.ProtectionState is WinDivertProtectionState.ActiveConfirmed or WinDivertProtectionState.UnconfirmedPending)
        {
            headlineText = !string.IsNullOrWhiteSpace(snapshot.ProtectionNotice)
                ? snapshot.ProtectionNotice
                : i18N.Translate("Waiting for WinDivert cleanup. Close the target application before retrying.");
            headlineStyle = "NetchWarningText";
        }
        else if (findings.Count == 0)
        {
            headlineText = T("WinDivert is ready.", "WinDivert 组件与环境均已就绪。");
            headlineStyle = "NetchSuccessText";
        }
        else
        {
            headlineText = T("WinDivert is unavailable.", "WinDivert 当前不可用。");
            headlineStyle = "NetchErrorText";
        }

        var headline = Text(headlineText, 14, strong: true);
        headline.Style = Resource<Style>(headlineStyle);
        headline.TextWrapping = TextWrapping.Wrap;
        headline.TextTrimming = TextTrimming.None;

        var filesStack = new StackPanel { Spacing = 5 };
        filesStack.Children.Add(Caption(T("Component files", "组件文件")));
        foreach (var item in snapshot.WinDivertComponents)
        {
            var pathBlock = Text(item.RelativePath, 13);
            pathBlock.FontFamily = new FontFamily("Consolas");
            var (statusLabel, statusStyle) = item.State switch
            {
                ComponentFileState.Valid => (T("Valid", "正常"), "NetchSuccessText"),
                ComponentFileState.Missing => (T("Missing", "缺失"), "NetchErrorText"),
                _ => (string.IsNullOrEmpty(item.Detail) ? T("Invalid", "无效") : $"{T("Invalid", "无效")} · {item.Detail}", "NetchErrorText")
            };
            var statusBlock = Text(statusLabel, 12.5);
            statusBlock.Style = Resource<Style>(statusStyle);
            statusBlock.MaxWidth = 220;
            ToolTipService.SetToolTip(statusBlock, statusLabel);
            filesStack.Children.Add(Split(pathBlock, statusBlock, 10));
        }

        var labelWidth = i18N.LangCode is "zh-CN" or "zh-TW" ? 136 : 150;
        var statusRows = new List<(string Label, string Value)>
        {
            (T("Selected driver", "所选驱动"), ProcessDriverDiagnostics.DriverName(snapshot.SelectedDriver)),
            (T("Active driver", "运行驱动"), ProcessDriverDiagnostics.FormatActiveDriver(snapshot.ActiveDriver, snapshot.ActiveWinDivertPort)),
            (T("NF service (netfilter2)", "NF 服务（netfilter2）"), ProcessDriverDiagnostics.FormatServiceState(snapshot.NfService.State)),
            (T("WinDivert service", "WinDivert 服务"), ProcessDriverDiagnostics.FormatServiceState(snapshot.WinDivertService.State, snapshot.IsWinDivertServiceOwnedRunning))
        };
        if (snapshot.ConflictingWinDivertServices.Count > 0)
        {
            var conflictList = string.Join(", ", snapshot.ConflictingWinDivertServices
                .Select(s => $"{s.Name} ({ProcessDriverDiagnostics.FormatServiceState(s.State)})"));
            statusRows.Add((T("Conflicting filter services", "冲突筛选服务"), conflictList));
        }
        statusRows.Add(("WDSocks", ProcessDriverDiagnostics.FormatWdsocksSummary(snapshot)));
        statusRows.Add((T("Protection", "保护状态"), ProcessDriverDiagnostics.FormatProtectionSummary(snapshot)));
        statusRows.Add((T("BFE service", "BFE 服务"), EnvironmentChecker.FormatBfeStatus(snapshot.IsBfeRunning)));
        statusRows.Add((T("Privileges", "权限"), snapshot.IsElevated ? T("Administrator", "管理员") : T("Standard user", "标准用户")));

        var runtimeStack = new StackPanel { Spacing = 5 };
        runtimeStack.Children.Add(Caption(T("Runtime and services", "运行与服务状态")));
        foreach (var (label, value) in statusRows)
        {
            var keyBlock = Caption(label);
            keyBlock.Width = labelWidth;
            ToolTipService.SetToolTip(keyBlock, label);
            var valBlock = Text(value, 13);
            valBlock.TextWrapping = TextWrapping.Wrap;
            valBlock.TextTrimming = TextTrimming.None;
            runtimeStack.Children.Add(TwoColumns(keyBlock, valBlock, new GridLength(labelWidth)));
        }

        var body = Stack(headline, Card(filesStack, 10), Card(runtimeStack, 10));
        body.Spacing = 10;

        if (findings.Count > 0)
        {
            var findingsStack = new StackPanel { Spacing = 4 };
            findingsStack.Children.Add(Caption(T("Findings", "诊断发现")));
            foreach (var finding in findings)
            {
                var line = Text($"• {finding}", 13);
                line.TextWrapping = TextWrapping.Wrap;
                line.TextTrimming = TextTrimming.None;
                findingsStack.Children.Add(line);
            }

            if (snapshot.HasExternalWinDivertServiceConflict ||
                snapshot.HasExternalWDSocksConflict ||
                snapshot.NfService.State == DriverServiceState.Running)
            {
                var guidance = Caption(T(
                    "Close conflicting applications or switch to NF in Settings → Network. Netch will not terminate or remove third-party drivers.",
                    "请先关闭冲突程序，或在「设置 → 网络」改选 NF。Netch 不会强制终止或删除第三方驱动。"));
                guidance.TextWrapping = TextWrapping.Wrap;
                guidance.TextTrimming = TextTrimming.None;
                guidance.Margin = new Thickness(0, 4, 0, 0);
                findingsStack.Children.Add(guidance);
            }

            body.Children.Add(Card(findingsStack, 10));
        }

        body.Width = XamlRoot?.Size.Width > 0 ? Math.Min(460, Math.Max(300, XamlRoot.Size.Width - 110)) : 460;
        return body;
    }
}
