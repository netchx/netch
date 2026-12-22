using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Netch.App.ViewModels;
using Netch.Models.Modes;
using Netch.Services;
using Netch.Utils;
using Windows.System;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Dialogs;

public sealed partial class SceneEditorDialog
{
    private bool _syncingSelection;
    private IReadOnlyList<Mode> _selectedModes = [];

    private void InitializePickers()
    {
        Resources["ContentDialogMaxWidth"] = 652d;
        ModeSearch.TextChanged += (_, _) => FilterModes();
        NodeSearch.TextChanged += (_, _) => FilterNodes();
        AutomationProperties.SetName(AdvancedButton, i18N.Translate("Routing and front proxy"));
        NoModes.Text = i18N.Translate(ViewModel.Modes.Count == 0 ? "No modes found" : "No matching modes");
        NoNodes.Text = i18N.Translate(ViewModel.Nodes.Count == 0
            ? "No nodes yet. Import nodes on the Nodes page first." : "No matching nodes");
    }

    private void RefreshPickers()
    {
        FilterModes();
        FilterNodes();
        RefreshSelection();
    }

    // Filtering changes only the visible rows. The draft retains hidden selections and their priority.
    private void FilterModes()
    {
        var query = ModeSearch.Text.Trim();
        var modes = ViewModel.Modes.Where(m => m.Matches(query)).ToArray();
        _syncingSelection = true;
        ModeList.ItemsSource = modes;
        foreach (var mode in ViewModel.SelectedModes.Where(m => m.Matches(query)))
            ModeList.SelectedItems.Add(mode);
        _syncingSelection = false;
        NoModes.Visibility = modes.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterNodes()
    {
        var groups = ViewModel.GetGroupedNodes(NodeSearch.Text);
        var node = ViewModel.FindNode(ViewModel.Draft.ServerId);
        _syncingSelection = true;
        var view = new CollectionViewSource { IsSourceGrouped = true, Source = groups }.View;
        // A grouped collection view defaults to its first item, even before the user picks an exit.
        view.MoveCurrentToPosition(-1);
        NodeList.ItemsSource = view;
        NodeList.SelectedItem = node != null && groups.Any(g => g.Contains(node)) ? node : null;
        _syncingSelection = false;
        NoNodes.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ModeList_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_syncingSelection || !Picking) return;
        var modes = ViewModel.SelectedModes.Except(args.RemovedItems.Cast<ModeOption>())
            .Concat(args.AddedItems.Cast<ModeOption>()).ToArray();
        // Range selection and Ctrl+A can include mutually exclusive modes in the same event.
        if (modes.Length > 0 && !ModeComposer.ValidateSelection(modes.Select(m => m.Mode).ToArray(), out var error))
        {
            FilterModes();
            ShowSaveError(error ?? i18N.Translate("Incompatible"));
            return;
        }
        ViewModel.SetSelection(modes, ViewModel.FindNode(ViewModel.Draft.ServerId));
        RefreshSelection();
    }

    private void NodeList_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_syncingSelection || !Picking) return;
        var node = NodeList.SelectedItem as NodeOption;
        if (node != null && node.Server.Id == ViewModel.Draft.PreProxyServerId)
        {
            FilterNodes();
            ShowSaveError(T("Choose different front and exit nodes.", "前置代理和出口节点不能相同。"));
            return;
        }
        ViewModel.SetSelection(ViewModel.SelectedModes, node);
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        ClearError();
        RefreshValidation();
        var draft = ViewModel.Draft;
        _selectedModes = ViewModel.SelectedModes.Select(m => m.Mode).ToArray();
        ModeCount.Text = TF("{0} selected", "已选 {0} 项", _selectedModes.Count);
        ToolTipService.SetToolTip(ModeCount, string.Join(", ", ViewModel.SelectedModes.Select(m => m.Name)));
        if (ModeList.ItemsPanelRoot is { } panel)
            foreach (var row in panel.Children.OfType<ListViewItem>())
                if (row.Content is ModeOption option)
                    UpdateModeRow(row, option);

        var node = ViewModel.FindNode(draft.ServerId);
        SelectedNode.Text = node?.Name ?? "";
        ToolTipService.SetToolTip(SelectedNode, node?.Label);
        RoutingLink.Visibility = ViewModel.CanSave ? Visibility.Visible : Visibility.Collapsed;
        if (!ViewModel.CanSave) return;
        var groups = ViewModel.Groups;
        var summary = groups.Count > 1
            ? TF("{0} routes  ·  {1} modes", "{0} 条线路  ·  {1} 个模式", groups.Count, _selectedModes.Count)
            : draft.HasSceneRoutes ? GroupName(groups[0]).Replace("\n", " · ") : i18N.Translate("All modes use the default route");
        if (draft.DnsRoute != null)
            summary += $" · DNS {PathLabel(draft.DnsRoute)}";
        RouteSummary.Text = summary;
        ToolTipService.SetToolTip(RouteSummary, summary);
    }

    private void ModeList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is ModeOption option)
            UpdateModeRow(args.ItemContainer, option);
    }

    private void UpdateModeRow(SelectorItem row, ModeOption option)
    {
        row.IsEnabled = ModeComposer.CanAddMode(_selectedModes, option.Mode, out var reason);
        ToolTipService.SetToolTip(row, reason ?? option.FullTooltip);
        AutomationProperties.SetName(row, $"{option.Name} · {reason ?? option.TypeName}");
    }

    private void Search_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Enter or VirtualKey.Down)) return;
        args.Handled = true;
        var list = ReferenceEquals(sender, ModeSearch) ? ModeList : NodeList;
        list.Focus(FocusState.Keyboard);
    }
}
