using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Controls.Primitives;
using Netch.App.Helpers;
using Netch.App.ViewModels;
using Netch.Models;
using Netch.Models.Modes.ProcessMode;
using Netch.Services;
using Netch.Utils;
using Windows.System;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Dialogs;

public sealed partial class SceneEditorDialog
{
    private void AssignModes(SceneRouteGroup group)
    {
        var selection = group.ModeIds.ToList();
        var body = Stack(Text(GroupName(group), 15, true),
            ModePicker(selection, group.Binding == null, group.ModeIds));
        Page(T("Assign modes", "分配模式"), body, () =>
        {
            var draft = SceneEditorViewModel.Copy(ViewModel.Draft);
            AssignSelection(draft, selection, group.ModeIds, group.Binding);
            ApplyDraft(draft, T("Modes updated", "已更新模式分配"));
            return true;
        });
    }

    // Moving an existing mode never removes and re-appends its ID. Only new modes join the end.
    private void AssignSelection(Scene draft, List<string> selection, IReadOnlyList<string> previously,
        ModeRouteBinding? binding)
    {
        draft.SetModeIds(draft.GetEffectiveModeIds().Concat(selection));
        SceneRouteGroups.Assign(draft, previously.Except(selection, StringComparer.OrdinalIgnoreCase), null, ViewModel.ProcessIds);
        SceneRouteGroups.Assign(draft, selection, binding, ViewModel.ProcessIds);
    }

    private StackPanel ModePicker(List<string> selection, bool isDefault, IReadOnlyList<string> existing)
    {
        var search = Input(T("Search modes, groups, or programs…", "搜索模式、分组或程序…"), search: true);
        var list = new StackPanel { Spacing = 6 };
        var scroll = Scroll(list);
        scroll.MaxHeight = 254;
        var options = ViewModel.SelectedModes.Concat(ViewModel.Modes.Except(ViewModel.SelectedModes))
            .Where(m => isDefault || m.IsProcess).ToArray();
        var count = Caption("");
        var items = new List<(ModeOption Option, Border Row, CheckBox Check, TextBlock Label, string Location)>();
        foreach (var option in options)
        {
            var group = ViewModel.Groups.FirstOrDefault(g => g.ModeIds.Contains(option.Id, StringComparer.OrdinalIgnoreCase));
            var location = group == null ? option.TypeName : group.Binding == null ? T("Default", "默认") : GroupName(group).Replace("\n", " · ");
            var label = Caption(location);
            label.MaxWidth = 150;
            var check = new CheckBox
            {
                IsChecked = selection.Contains(option.Id, StringComparer.OrdinalIgnoreCase),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                MinHeight = 44, Padding = new Thickness(14, 0, 12, 0),
                Content = Split(Text(option.Name, 13), label, 14)
            };
            AutomationProperties.SetName(check, $"{option.Name} · {location}");
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true) selection.Add(option.Id);
                else selection.RemoveAll(id => string.Equals(id, option.Id, StringComparison.OrdinalIgnoreCase));
                RefreshSelection();
            };
            var row = Card(check, 0);
            row.Padding = new Thickness(12, 0, 0, 0);
            items.Add((option, row, check, label, location));
            list.Children.Add(row);
        }

        void RefreshSelection()
        {
            var current = ViewModel.SelectedModes.Concat(items.Where(i => i.Check.IsChecked == true)
                .Select(i => i.Option)).Distinct().Select(o => o.Mode).ToArray();
            count.Text = TF("{0} selected", "已选 {0} 项", selection.Count);
            foreach (var (option, _, check, label, location) in items)
            {
                var valid = ModeComposer.CanAddMode(current, option.Mode, out var reason);
                check.IsEnabled = valid && !(isDefault && existing.Contains(option.Id, StringComparer.OrdinalIgnoreCase));
                label.Text = valid ? location : T("Incompatible", "不可组合");
                ToolTipService.SetToolTip(check, reason ?? option.FullTooltip);
            }
        }

        var empty = Caption(T("No matching modes", "没有匹配的模式"));
        list.Children.Add(empty);
        void Filter()
        {
            var query = search.Text.Trim();
            foreach (var item in items)
                item.Row.Visibility = item.Option.Matches(query) ? Visibility.Visible : Visibility.Collapsed;
            empty.Visibility = items.Any(i => i.Row.Visibility == Visibility.Visible) ? Visibility.Collapsed : Visibility.Visible;
        }
        search.TextChanged += (_, _) => Filter();
        search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            items.FirstOrDefault(i => i.Check.IsEnabled && i.Row.Visibility == Visibility.Visible).Check?.Focus(FocusState.Keyboard);
        };
        RefreshSelection();
        Filter();
        var header = isDefault ? T("Add or move modes here", "添加或移入模式") :
            T("Unchecked modes follow the default", "取消勾选将跟随默认线路");
        return Stack(Split(Caption(header), count), search, scroll);
    }

    private void EditRoute(SceneRouteGroup? group, string? single = null)
    {
        bool main = group is { Binding: null };
        bool creating = group == null;
        var draft = SceneEditorViewModel.Copy(ViewModel.Draft);
        var selection = group?.ModeIds.ToList() ?? (single == null ? [] : new List<string> { single });
        var editor = new StackPanel { Spacing = 9 };
        var body = new StackPanel { Spacing = 12 };
        if (selection.Count > 0)
        {
            var names = string.Join(", ", selection.Select(id => ViewModel.FindMode(id)?.Name ?? id));
            var applied = Caption(TF("Used by {0}", "应用于　{0}", names));
            ToolTipService.SetToolTip(applied, names);
            body.Children.Add(applied);
        }
        body.Children.Add(editor);
        var binding = group?.Binding;
        if (creating && single != null)
            binding = SceneRouteGroups.NormalizeBinding(draft.ModeRoutes.GetValueOrDefault(single));
        var route = _routes.Edit(editor, draft, main, binding, selection);
        if (creating && single == null)
            body.Children.Add(ModePicker(selection, false, []));
        if (!main && !creating)
        {
            var remove = Ui.Button(T("Remove route and follow default", "移除线路，组内模式改为跟随默认"), () =>
            {
                var reset = SceneEditorViewModel.Copy(ViewModel.Draft);
                SceneRouteGroups.Assign(reset, selection, null, ViewModel.ProcessIds);
                Change(reset, T("Using default route", "已改为跟随默认线路"));
            });
            remove.Style = Resource<Style>("NetchDangerButton");
            body.Children.Add(remove);
        }
        var title = main ? T("Default route", "默认线路") : creating ? T("New route", "新建线路") : T("Edit route", "编辑线路");
        Page(title, body, () =>
        {
            if (!main && selection.Count == 0)
            {
                ShowSaveError(T("Choose at least one process mode.", "请选择至少一个进程模式。"));
                return false;
            }
            ModeRouteBinding? result;
            try { result = route(); }
            catch (MessageException ex) { ShowSaveError(ex.Message); return false; }
            if (!main) AssignSelection(draft, selection, group?.ModeIds ?? [], result);
            var merged = !main && result != null && ViewModel.Groups.Any(g => g != group && g.Binding == result);
            ApplyDraft(draft, merged ? T("Identical routes merged", "相同的独立线路已合并") : T("Route updated", "已更新线路"));
            return true;
        }, creating ? T("Create", "创建") : null);
    }
}

internal sealed class SceneRouteEditorView(SceneEditorViewModel viewModel, SceneEditorDialog dialog)
{
    private readonly SceneEditorViewModel _viewModel = viewModel;
    private readonly SceneEditorDialog _dialog = dialog;
    private Style DialogStyle(string key) => (Style)_dialog.Resources[key];

    internal Func<ModeRouteBinding?> Edit(StackPanel panel, Scene draft, bool main, ModeRouteBinding? binding,
        IReadOnlyList<string> selection)
    {
        RouteTarget? common = main
            ? string.IsNullOrEmpty(draft.ServerId) ? null : new(draft.ServerId, draft.PreProxyServerId)
            : binding?.Default;
        RouteTarget? tcp = main ? draft.TcpRoute : binding?.Tcp;
        RouteTarget? udp = main ? draft.UdpRoute : binding?.Udp;
        var separate = tcp != null || udp != null;
        var unifiedSeed = common;
        var dns = draft.DnsRoute;
        var dnsEnabled = main && (dns != null || _viewModel.SelectedModes.Any(o => o.Mode is Redirector r &&
            (r.FilterDNS ?? Global.Settings.Redirector.FilterDNS) && (r.DNSProxy ?? Global.Settings.Redirector.DNSProxy)));

        RouteTarget? Resolve(bool datagram)
        {
            if (separate && (datagram ? udp : tcp) is { } target) return target;
            if (main || !separate && common != null) return common;
            if (string.IsNullOrEmpty(draft.ServerId)) return null;
            return draft.ResolveRoute(null, datagram);
        }

        UIElement Toggle(string text, bool value, Action<bool> set)
        {
            var control = CompactToggle(new ToggleSwitch { IsOn = value });
            AutomationProperties.SetName(control, text);
            control.Toggled += (_, _) => { set(control.IsOn); Redraw(); };
            return Split(Text(text, 13), control);
        }

        void Redraw() => panel.DispatcherQueue.TryEnqueue(Draw);

        void Draw()
        {
            panel.Children.Clear();
            if (main || !separate)
                panel.Children.Add(Selectors(main ? T("Default", "默认") : "", common, !main, false,
                    t => { common = t; Redraw(); }));
            panel.Children.Add(Toggle(T("Separate TCP and UDP", "分别设置 TCP 和 UDP"), separate, on =>
            {
                if (!main && on && (common != unifiedSeed || tcp == null && udp == null))
                {
                    tcp = udp = common;
                }
                else if (!main && !on) unifiedSeed = common = tcp ?? udp;
                separate = on;
            }));
            if (separate)
            {
                panel.Children.Add(Selectors("TCP", tcp, true, true, t => { tcp = t; Redraw(); }));
                panel.Children.Add(Selectors("UDP", udp, true, true, t => { udp = t; Redraw(); }));
            }
            if (dnsEnabled)
            {
                panel.Children.Add(Toggle(T("Custom DNS route", "单独设置 DNS"), dns != null,
                    on => dns = on ? Resolve(true) ?? RouteTarget.Direct : null));
                if (dns != null) panel.Children.Add(Selectors("DNS", dns, true, false, t => { dns = t; Redraw(); }));
            }
            var paths = new Dictionary<RouteTarget, List<string>>();
            void Add(string protocol, RouteTarget? path)
            {
                if (path == null) return;
                if (!paths.TryGetValue(path, out var labels)) paths.Add(path, labels = []);
                labels.Add(protocol);
            }
            Add("TCP", Resolve(false));
            Add("UDP", Resolve(true));
            if (dnsEnabled) Add("DNS", dns ?? Resolve(true));
            if (paths.Count > 0)
            {
                var preview = new StackPanel { Spacing = 5 };
                foreach (var (target, protocols) in paths)
                {
                    var prefix = paths.Count == 1 ? "" : string.Join("/", protocols) + "    ";
                    var label = prefix + T("Local", "本机") + " → ";
                    if (!target.IsDirect)
                    {
                        if (!string.IsNullOrEmpty(target.PreProxyServerId)) label += Node(target.PreProxyServerId) + " → ";
                        label += Node(target.ServerId) + " → ";
                    }
                    label += target.IsDirect ? T("Target (direct)", "目标（直连）") : T("Target", "目标");
                    var text = Text(label, 12);
                    text.TextWrapping = TextWrapping.Wrap;
                    preview.Children.Add(text);
                }
                panel.Children.Add(Card(preview, 10));
            }
            var disabled = selection.Select(id => _viewModel.FindMode(id)?.Mode).OfType<Redirector>().Where(m => !(m.FilterTCP ?? Global.Settings.Redirector.FilterTCP) ||
                    !(m.FilterUDP ?? Global.Settings.Redirector.FilterUDP)).Select(m => m.i18NRemark);
            if (!main && disabled.Any())
            {
                var note = Caption(TF("Disabled protocols remain direct for {0}.", "{0} 中已关闭代理的协议仍将直连。", string.Join(", ", disabled)));
                note.TextWrapping = TextWrapping.Wrap;
                panel.Children.Add(note);
            }
        }

        Draw();
        return () =>
        {
            if (((main || !separate) && common == null) || (!main && separate && tcp == null && udp == null))
                throw new MessageException(T("Select an exit node.", "请选择出口节点。"));
            foreach (var target in new[] { main || !separate ? common : null, separate ? tcp : null, separate ? udp : null, main ? dns : null })
            {
                if (target == null || target.IsDirect) continue;
                if (target.PreProxyServerId == target.ServerId)
                    throw new MessageException(T("Choose different front and exit nodes.", "前置代理和出口节点不能相同。"));
                if (_viewModel.FindNode(target.ServerId) == null || !string.IsNullOrEmpty(target.PreProxyServerId) && _viewModel.FindNode(target.PreProxyServerId) == null)
                    throw new MessageException(T("Replace the missing node.", "请更换已失效的节点。"));
            }
            if (!main)
                return separate && tcp != udp ? new(Tcp: tcp, Udp: udp) : new(separate ? tcp : common);
            draft.ServerId = common!.ServerId;
            draft.PreProxyServerId = common.PreProxyServerId;
            draft.TcpRoute = separate ? tcp : null;
            draft.UdpRoute = separate ? udp : null;
            draft.DnsRoute = dns;
            return null;
        };
    }

    private string Node(string? id) => _viewModel.FindNode(id)?.Name ?? T("Missing node", "节点缺失");

    private Grid Selectors(string protocol, RouteTarget? value, bool allowDirect, bool inherit, Action<RouteTarget?> update)
    {
        var front = value?.PreProxyServerId;
        var exit = value == null ? inherit ? T("Follow default", "跟随默认") : i18N.Translate("Select a node")
            : value.IsDirect ? i18N.Translate("Direct") : Node(value.ServerId);
        var preLabel = T("Front proxy", "前置代理");
        var exitLabel = T("Exit node", "出口节点");
        var pre = new List<NodePickerChoice> { new(T("None", "无"), string.IsNullOrEmpty(front),
            () => { if (value != null) update(value with { PreProxyServerId = null }); }) };
        var choices = new List<NodePickerChoice>();
        if (inherit) choices.Add(new(T("Follow default", "跟随默认"), value == null, () => update(null)));
        if (allowDirect) choices.Add(new(i18N.Translate("Direct"), value?.IsDirect == true, () => update(RouteTarget.Direct)));

        StackPanel Field(string title, string text, IReadOnlyList<NodePickerChoice> options, string? current, Action<NodeOption> pick)
        {
            var button = new Button
            {
                Content = Split(Text(text, 13), GlyphIcon("\uE70D", 10)), Height = 35,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(9, 0, 9, 0), Flyout = BuildNodeFlyout(title, options, current, pick)
            };
            AutomationProperties.SetName(button, $"{protocol} {title} · {text}");
            ToolTipService.SetToolTip(button, _viewModel.FindNode(current)?.Label ?? text);
            var result = Stack(Caption(title), button);
            result.Spacing = 3;
            return result;
        }

        var first = Field(preLabel, string.IsNullOrEmpty(front) ? T("None", "无") : Node(front), pre, front,
            n => { if (value != null) update(value with { PreProxyServerId = n.Server.Id }); });
        first.IsHitTestVisible = value is { IsDirect: false };
        ((Button)first.Children[1]).IsEnabled = first.IsHitTestVisible;
        var last = Field(exitLabel, exit, choices, value?.ServerId, n =>
            update(new RouteTarget(n.Server.Id, front)));
        var grid = TwoColumns(first, last, new GridLength(1, GridUnitType.Star), 8);
        if (protocol.Length == 0) return grid;
        return TwoColumns(Caption(protocol), grid, new GridLength(45), 4);
    }

    private Flyout BuildNodeFlyout(string title, IReadOnlyList<NodePickerChoice> choices, string? currentNodeId,
        Action<NodeOption> onPick)
    {
        var flyout = new Flyout
        {
            FlyoutPresenterStyle = DialogStyle("PickerFlyoutPresenterStyle"),
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft
        };
        var root = new Grid { Width = 404, RowSpacing = 6 };
        flyout.Content = root;
        AutomationProperties.SetName(root, title);
        var row = 0;

        if (choices.Count > 0)
        {
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var optionsPanel = new StackPanel { Spacing = 1 };
            foreach (var choice in choices)
            {
                var captured = choice;
                var content = new Grid { ColumnSpacing = 8 };
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                content.Children.Add(new TextBlock
                {
                    Text = captured.Text,
                    FontSize = 13,
                    Style = DialogStyle("RoutePrimaryText")
                });
                if (captured.Selected)
                {
                    var check = new FontIcon
                    {
                        Glyph = Icons.CheckMark,
                        FontSize = 11,
                        Style = DialogStyle("RouteAccentIcon")
                    };
                    Grid.SetColumn(check, 1);
                    content.Children.Add(check);
                }

                var option = new Button
                {
                    Style = DialogStyle(captured.Selected ? "RouteChoiceButtonSelected" : "RouteChoiceButton"),
                    Content = content
                };
                AutomationProperties.SetName(option, captured.Selected
                    ? Ui.TF("{0}, selected", "{0}，已选中", captured.Text)
                    : captured.Text);
                option.Click += (_, _) =>
                {
                    flyout.Hide();
                    captured.OnSelect();
                };
                optionsPanel.Children.Add(option);
            }
            optionsPanel.Children.Add(new Border
            {
                Style = DialogStyle("RouteDivider"),
                Margin = new Thickness(2, 5, 2, 1)
            });
            Grid.SetRow(optionsPanel, row);
            root.Children.Add(optionsPanel);
            row++;
        }

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var search = new TextBox
        {
            PlaceholderText = Ui.T("Search nodes, protocols, or subscriptions…", "搜索节点、协议或订阅…"),
            FontSize = 13
        };
        AutomationProperties.SetName(search, Ui.T("Search nodes", "搜索节点"));
        Grid.SetRow(search, row);
        root.Children.Add(search);
        row++;

        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var listHost = new Grid();
        var list = new ListView
        {
            MaxHeight = choices.Count > 0 ? 176 : 260,
            Padding = new Thickness(0, 0, 16, 0),
            IsItemClickEnabled = true,
            SelectionMode = ListViewSelectionMode.Single,
            ItemContainerStyle = Ui.Resource<Style>("NetchCompactRow"),
            ItemTemplate = (DataTemplate)_dialog.Resources["NodePickerItemTemplate"]
        };
        list.GroupStyle.Add(new GroupStyle
        {
            HeaderContainerStyle = DialogStyle("PickerGroupHeaderContainerStyle"),
            HeaderTemplate = (DataTemplate)_dialog.Resources["PickerGroupHeaderTemplate"],
            HidesIfEmpty = true
        });
        var groups = new CollectionViewSource { IsSourceGrouped = true };
        var empty = new TextBlock
        {
            Text = Ui.T("No matching nodes", "没有匹配的节点"),
            FontSize = 12,
            Style = DialogStyle("RouteSecondaryText"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 24, 0, 24),
            Visibility = Visibility.Collapsed
        };
        listHost.Children.Add(list);
        listHost.Children.Add(empty);
        Grid.SetRow(listHost, row);
        root.Children.Add(listHost);

        void Refresh()
        {
            var source = _viewModel.GetGroupedNodes(search.Text);
            groups.Source = source;
            groups.View.MoveCurrentToPosition(-1);
            list.ItemsSource = groups.View;
            var current = _viewModel.FindNode(currentNodeId);
            list.SelectedItem = current != null && source.Any(group => group.Contains(current)) ? current : null;
            empty.Visibility = source.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        search.TextChanged += (_, _) => Refresh();
        search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Down)
            {
                list.Focus(FocusState.Keyboard);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Enter)
            {
                var first = _viewModel.GetGroupedNodes(search.Text).SelectMany(group => group).FirstOrDefault();
                if (first != null)
                {
                    flyout.Hide();
                    onPick(first);
                }
                e.Handled = true;
            }
        };
        list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is NodeOption option)
            {
                flyout.Hide();
                onPick(option);
            }
        };
        flyout.Opening += (_, _) =>
        {
            root.RequestedTheme = _dialog.ActualTheme;
            if (search.Text.Length > 0)
                search.Text = string.Empty;
            else
                Refresh();
        };
        flyout.Opened += (_, _) =>
        {
            search.Focus(FocusState.Programmatic);
            if (list.SelectedItem is NodeOption selected)
                list.ScrollIntoView(selected);
        };
        return flyout;
    }

    private sealed record NodePickerChoice(string Text, bool Selected, Action OnSelect);
}
