using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Netch.App.Helpers;
using Netch.App.Services;
using Netch.Controllers;
using Netch.Services;
using Netch.Utils;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Pages;

public sealed partial class AboutPage : Page
{
    private const double StackCardsBreakpoint = 700;

    private readonly StackPanel _diagRows = new() { Spacing = 5.25 };
    private bool? _cardsStacked;

    public AboutPage()
    {
        InitializeComponent();
        var directory = Configuration.DataDirectoryFullName;
        RefreshDiagnostics();

        var diag = Stack(Text(T("Runtime information", "运行信息"), strong: true), _diagRows);
        diag.Spacing = 7;
        diag.Children.Add(Row(
            Button(T("Copy diagnostics", "复制诊断信息"), () => Copy(BuildCopyPayload()), glyph: Icons.Copy),
            Button(T("Open directory", "打开目录"), () => Utils.Utils.Open(directory), glyph: Icons.FolderOpen)));

        var names = Caption("sing-box · Mihomo · Xray-core · tun2socks · WinTUN · pcap2socks · NetFilter SDK · WinDivert · Serilog · Windows App SDK");
        names.TextWrapping = TextWrapping.Wrap;
        var credits = Stack(Text(T("Open-source acknowledgments", "开源致谢"), strong: true), names,
            Row(Caption("GPL-3.0"), Link(T("View license", "查看许可证"), UpdateChecker.ProjectUrl + "/blob/v2/LICENSE")));
        var logo = Center(new Image
        {
            Width = 80,
            Height = 80,
            Source = new BitmapImage(new Uri("ms-appx:///Assets/Netch.png"))
        });
        var versionText = Text("v" + UpdateChecker.Version, 13);
        versionText.Style = Resource<Style>("NetchAccentText");
        versionText.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
        var version = new Border
        {
            Style = Resource<Style>("NetchPill"),
            Padding = new Thickness(7, 2, 7, 2),
            Child = versionText,
            VerticalAlignment = VerticalAlignment.Center
        };
        var check = new HyperlinkButton { Content = T("Check for updates", "检查更新"), Padding = new Thickness(2, 0, 2, 0), Height = 30, MinHeight = 0 };
        check.Click += (_, _) => App.MainWindow?.Navigate("Downloads", "check");
        var links = Center(Row(Link("GitHub", UpdateChecker.ProjectUrl), Link(T("Website", "官网"), "https://netchx.github.io/"),
            Link(T("Telegram group", "Telegram 群组"), "https://t.me/netch_group"),
            Link(T("Report an issue", "问题反馈"), UpdateChecker.ProjectUrl + "/issues"),
            Link(T("FAQ", "常见问题"), "https://netchx.github.io/guide/faq.html")));
        links.Margin = new Thickness(0, 7, 0, 0);
        var heading = Stack(logo, Center(Text("Netch", 26, true)),
            Center(Row(version, Caption(RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant() + " · " +
#if DEBUG
                "Debug"), check)),
#else
                "Release"), check)),
#endif
            Center(Text(T("Open-source Windows process proxy and game accelerator", "开源的 Windows 进程代理与游戏加速工具"), 14.15, secondary: true)),
            links);
        heading.Margin = new Thickness(0, 9, 0, 9);
        var reopen = Button(T("Reopen welcome wizard", "重新打开首次向导"), App.OpenWizard);
        reopen.Height = 30;
        reopen.MinHeight = 0;
        reopen.Padding = new Thickness(7, 4, 7, 4);
        var footer = Center(Row(reopen, Caption("·  © Netch contributors")));

        var diagCard = Card(diag, 14);
        var creditsCard = Card(credits, 14);
        var cards = new Grid { ColumnSpacing = 12, RowSpacing = 11 };
        cards.Children.Add(diagCard);
        cards.Children.Add(creditsCard);
        ApplyCardsLayout(cards, diagCard, creditsCard, stacked: false);
        cards.SizeChanged += (_, e) => ApplyCardsLayout(cards, diagCard, creditsCard, e.NewSize.Width > 0 && e.NewSize.Width < StackCardsBreakpoint);

        var content = Stack(heading, cards);
        content.Spacing = 11;
        var layout = Body(Scroll(content, rightGutter: 0), footer);
        layout.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        layout.RowDefinitions[1].Height = GridLength.Auto;
        Content = Ui.Page(layout);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => Session.Current.PropertyChanged += OnSessionPropertyChanged;

    private void OnUnloaded(object sender, RoutedEventArgs e) => Session.Current.PropertyChanged -= OnSessionPropertyChanged;

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Session.State) or nameof(Session.IsBusy) or nameof(Session.ProtectionNotice))
            RefreshDiagnostics();
    }

    private void ApplyCardsLayout(Grid cards, FrameworkElement diagCard, FrameworkElement creditsCard, bool stacked)
    {
        if (_cardsStacked == stacked)
            return;

        _cardsStacked = stacked;
        cards.ColumnDefinitions.Clear();
        cards.RowDefinitions.Clear();
        if (stacked)
        {
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            cards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(diagCard, 0);
            Grid.SetRow(diagCard, 0);
            Grid.SetColumn(creditsCard, 0);
            Grid.SetRow(creditsCard, 1);
        }
        else
        {
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cards.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(diagCard, 0);
            Grid.SetRow(diagCard, 0);
            Grid.SetColumn(creditsCard, 1);
            Grid.SetRow(creditsCard, 0);
        }
    }

    private void RefreshDiagnostics()
    {
        var env = EnvironmentChecker.Inspect(Global.NetchDir);
        var snapshot = ProcessDriverDiagnostics.Inspect(env, Session.Current.ProtectionNotice);
        var deployment = UpdateChecker.IsSelfContained
            ? T("Self-contained", "自带框架")
            : T("Framework-dependent", "系统框架");
        var osText = env.IsArm64Emulated
            ? $"{RuntimeInformation.OSDescription} (ARM64)"
            : RuntimeInformation.OSDescription;
        var directory = Configuration.DataDirectoryFullName;
        var envSummary = ProcessDriverDiagnostics.SummarizeEnvironment(env, snapshot);
        var envDetail = EnvironmentChecker.FormatDiagnostics(env);

        var data = new (string Key, string Value, string? Tooltip)[]
        {
            (T("System", "系统"), osText, null),
            (T("Runtime", "运行时"), $"{RuntimeInformation.FrameworkDescription} ({deployment})", null),
            (T("Privileges", "权限"), snapshot.IsElevated ? T("Administrator", "管理员") : T("Standard user", "标准用户"), null),
            (T("Process driver", "进程驱动"), ProcessDriverDiagnostics.FormatProcessDriverSummary(snapshot), ProcessDriverDiagnostics.FormatProcessDriverTooltip(snapshot)),
            (T("Driver services", "驱动服务"), ProcessDriverDiagnostics.FormatDriverServicesSummary(snapshot), ProcessDriverDiagnostics.FormatDriverServicesTooltip(snapshot)),
            ("WDSocks", ProcessDriverDiagnostics.FormatWdsocksSummary(snapshot), ProcessDriverDiagnostics.FormatWdsocksDetail(snapshot)),
            (T("Protection", "保护状态"), ProcessDriverDiagnostics.FormatProtectionSummary(snapshot), ProcessDriverDiagnostics.FormatProtectionDetail(snapshot)),
            (T("Environment", "运行环境"), envSummary, envDetail),
            (T("Data directory", "数据目录"), directory, null)
        };

        var labelWidth = i18N.LangCode is "zh-CN" or "zh-TW" ? 80 : 108;
        _diagRows.Children.Clear();
        foreach (var (label, value, tooltip) in data)
        {
            var field = Caption(label);
            field.Width = labelWidth;
            ToolTipService.SetToolTip(field, label);
            var detail = Text(value);
            ToolTipService.SetToolTip(detail, tooltip ?? value);
            _diagRows.Children.Add(TwoColumns(field, detail, new GridLength(labelWidth)));
        }
    }

    private static string BuildCopyPayload()
    {
        var env = EnvironmentChecker.Inspect(Global.NetchDir);
        var snapshot = ProcessDriverDiagnostics.Inspect(env, Session.Current.ProtectionNotice);
        return ProcessDriverDiagnostics.BuildFullDiagnosticsText(env, snapshot);
    }

    private static TElement Center<TElement>(TElement element) where TElement : FrameworkElement
    {
        element.HorizontalAlignment = HorizontalAlignment.Center;
        return element;
    }

    private static Button Link(string label, string url)
    {
        var link = Button(label, () => Utils.Utils.Open(url));
        link.Height = 30;
        link.MinHeight = 0;
        link.Padding = new Thickness(12, 4, 12, 4);
        return link;
    }
}
