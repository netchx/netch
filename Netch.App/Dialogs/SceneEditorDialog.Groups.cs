using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Netch.App.Helpers;
using Netch.App.ViewModels;
using Netch.Models;
using Netch.Services;
using Netch.Utils;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Dialogs;

public sealed partial class SceneEditorDialog
{
    private string? _draggedId;

    private void RefreshRoutes()
    {
        var groups = ViewModel.Groups;
        var count = ViewModel.Draft.GetEffectiveModeIds().Count;
        RouteCount.Text = TF("{0} routes  ·  {1} modes", "{0} 条线路  ·  {1} 个模式", groups.Count, count);
        PriorityButton.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        RefreshValidation();
        SetButtonContent(TestButton, ShowingProbes ? T("Hide results", "收起结果") : i18N.Translate("Test route"), Icons.Probe);
        TestButton.IsEnabled = ShowingProbes || ViewModel.CanSave;
        UndoBar.Visibility = ViewModel.CanUndo ? Visibility.Visible : Visibility.Collapsed;
        RouteEditorHost.Children.Clear();
        foreach (var group in groups)
            RouteEditorHost.Children.Add(RouteCard(group));
    }

    private void RefreshValidation()
    {
        IsPrimaryButtonEnabled = ViewModel.CanSave;
        Warning.Text = ViewModel.Warning;
        Warning.Visibility = Warning.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private string NodeName(string? id) =>
        ViewModel.FindNode(id)?.Name ?? T("Missing node", "节点缺失");

    private string PathLabel(RouteTarget target) => target.IsDirect ? i18N.Translate("Direct") :
        string.IsNullOrEmpty(target.PreProxyServerId) ? NodeName(target.ServerId) :
        $"{NodeName(target.PreProxyServerId)} → {NodeName(target.ServerId)}";

    private string GroupName(SceneRouteGroup group)
    {
        var draft = ViewModel.Draft;
        if (group.Binding == null && string.IsNullOrEmpty(draft.ServerId))
            return i18N.Translate(ViewModel.Nodes.Count == 0 ? "No nodes yet. Import nodes on the Nodes page first." : "Select a node");
        var id = group.Binding == null ? null : group.ModeIds.First();
        var tcp = draft.ResolveRoute(id, false);
        var udp = draft.ResolveRoute(id, true);
        return tcp == udp ? PathLabel(tcp) : $"TCP   {PathLabel(tcp)}\nUDP   {PathLabel(udp)}";
    }

    private Border RouteCard(SceneRouteGroup group)
    {
        var isDefault = group.Binding == null;
        var label = GroupName(group);
        var route = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (var line in label.Split('\n'))
            route.Children.Add(Text(line, 14, strong: true));
        if (isDefault && ViewModel.Draft.DnsRoute is { } dns && dns != ViewModel.Draft.ResolveRoute(null, true))
            route.Children.Add(Caption($"DNS   {PathLabel(dns)}"));
        var glyph = new Border
        {
            Style = Resource<Style>("NetchPill"), Width = 29, Height = 29, Padding = new Thickness(0),
            Background = Resource<Brush>(isDefault ? "NetchUpdateFill" : "NetchSuccessFill"),
            Child = new FontIcon { Glyph = isDefault ? Icons.Link : Icons.NetworkPort, FontSize = 16,
                Style = isDefault ? (Style)Resources["RouteAccentIcon"] : Resource<Style>("NetchSuccessIcon") }
        };
        FrameworkElement name = isDefault ? Split(route, Pill(T("Default", "默认"), "NetchAccentText"), 8) : route;
        name.HorizontalAlignment = HorizontalAlignment.Left;
        var lineContent = TwoColumns(glyph, name, GridLength.Auto, 9);
        var heading = new Button
        {
            Style = (Style)Resources["RouteChoiceButton"],
            Padding = new Thickness(12, 10, 8, 8),
            Content = Split(lineContent, new FontIcon { Glyph = Icons.Edit, FontSize = 14, Style = Resource<Style>("NetchSecondaryIcon") })
        };
        var editLabel = (isDefault ? T("Default route", "默认线路") : T("Edit route", "编辑线路")) + " · " + label;
        AutomationProperties.SetName(heading, editLabel);
        ToolTipService.SetToolTip(heading, editLabel);
        heading.Click += (_, _) => EditRoute(group);

        var add = Ui.IconButton(Icons.Add, T("Add or move modes", "添加或移入模式") + " · " + label,
            () => AssignModes(group), style: (Style)Resources["RouteAddMode"], iconSize: 16);
        var modes = new StackPanel { Margin = new Thickness(12, 8, 12, 12), Spacing = 6 };
        foreach (var id in group.ModeIds)
            modes.Children.Add(ModeRow(id, group));
        if (group.ModeIds.Count == 0)
        {
            var select = Ui.Button(i18N.Translate("Select modes"), () => AssignModes(group));
            select.Style = (Style)Resources["AccentLink"];
            modes.Children.Add(select);
        }

        var body = new StackPanel { Children = { Split(heading, add, 4), modes } };
        if (ShowingProbes && BuildProbeRow(group) is { } results)
        {
            body.Children.Add(new Border { Style = (Style)Resources["RouteDivider"] });
            body.Children.Add(new Border { Padding = new Thickness(12, 8, 12, 9), Child = results });
        }
        var card = Card(body, 0);
        card.AllowDrop = true;
        var edge = card.BorderBrush;
        bool CanMove() => _draggedId is { } id && !group.ModeIds.Contains(id, StringComparer.OrdinalIgnoreCase)
            && ViewModel.ProcessIds.Contains(id);
        card.DragOver += (_, e) =>
        {
            if (!CanMove()) return;
            e.AcceptedOperation = DataPackageOperation.Move;
            card.BorderBrush = Resource<Brush>("AccentTextFillColorPrimaryBrush");
            e.Handled = true;
        };
        card.DragLeave += (_, _) => card.BorderBrush = edge;
        card.Drop += (_, e) =>
        {
            card.BorderBrush = edge;
            if (!CanMove() || _draggedId is not { } id) return;
            e.AcceptedOperation = DataPackageOperation.Move;
            e.Handled = true;
            _draggedId = null;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_acceptPage == null && ViewModel.Groups.Contains(group)) MoveTo(id, group);
            });
        };
        return card;
    }

    private Button ModeRow(string id, SceneRouteGroup group)
    {
        var option = ViewModel.FindMode(id);
        var name = option?.Name ?? Path.GetFileNameWithoutExtension(id);
        var process = option?.IsProcess == true;
        var label = Text(name, 13);
        if (option == null) label.Style = Resource<Style>("NetchWarningText");
        var content = TwoColumns(GlyphIcon(option?.Glyph ?? Icons.Warning, 15), label, GridLength.Auto, 12);
        var row = new Button
        {
            Style = (Style)Resources["RouteModeRow"],
            Content = Split(content, GlyphIcon(process ? "\uE70D" : Icons.Lock, 12), 12),
            CanDrag = process
        };
        var hint = option == null ? T("Missing mode", "模式缺失") : process
            ? T("Click or drag to move", "点击或拖动以切换线路") : T("Follows the default route", "固定跟随默认线路");
        AutomationProperties.SetName(row, $"{name} · {hint}");
        ToolTipService.SetToolTip(row, $"{option?.FullTooltip ?? id}\n{hint}");
        var menu = new MenuFlyout();
        if (process)
        {
            row.DragStarting += (_, e) =>
            {
                _draggedId = id;
                e.Data.RequestedOperation = DataPackageOperation.Move;
                e.Data.SetData("Netch.SceneMode", id);
            };
            row.DropCompleted += (_, _) => _draggedId = null;
            foreach (var target in ViewModel.Groups)
            {
                var text = target.Binding == null ? T("Follow default", "跟随默认") : GroupName(target).Replace("\n", " · ");
                var item = MenuItem(text, target == group ? Icons.CheckMark : Icons.Switch, () => MoveTo(id, target));
                item.IsEnabled = target != group;
                menu.Items.Add(item);
            }
            menu.Items.Add(MenuItem(T("Set a separate route", "单独设置线路"), Icons.Add, () => EditRoute(null, id)));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        if (option != null)
            menu.Items.Add(MenuItem(i18N.Translate("Open mode settings"), Icons.Edit, () =>
            {
                ModeToOpen = option.Mode;
                Hide();
            }));
        menu.Items.Add(MenuItem(i18N.Translate("Remove mode"), Icons.Delete, () =>
        {
            var draft = SceneEditorViewModel.Copy(ViewModel.Draft);
            draft.SetModeIds(draft.GetEffectiveModeIds().Where(m => !StringComparer.OrdinalIgnoreCase.Equals(m, id)));
            draft.ModeRoutes.Remove(id);
            Change(draft, T("Mode removed", "已移除模式"));
        }, destructive: true));
        row.Flyout = menu;
        return row;
    }

    private void Change(Scene draft, string message)
    {
        ApplyDraft(draft, message);
        ShowHome();
    }

    private void MoveTo(string id, SceneRouteGroup group)
    {
        var draft = SceneEditorViewModel.Copy(ViewModel.Draft);
        SceneRouteGroups.Assign(draft, [id], group.Binding, ViewModel.ProcessIds);
        Change(draft, TF("Moved {0}", "已移动 {0}", ViewModel.FindMode(id)?.Name ?? id));
    }
}

// Keep probe results side by side until they run out of room.
internal sealed class ProbeWrapPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, false);
    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, true);
        return finalSize;
    }

    private Size Layout(double width, bool arrange)
    {
        const double gap = 6;
        double x = 0, y = 0, height = 0, used = 0;
        foreach (var child in Children)
        {
            if (!arrange) child.Measure(new Size(width, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                x = 0;
                y += height + gap;
                height = 0;
            }
            if (arrange) child.Arrange(new Rect(x, y, size.Width, size.Height));
            used = Math.Max(used, x + size.Width);
            height = Math.Max(height, size.Height);
            x += size.Width + gap;
        }
        return new Size(used, y + height);
    }
}
