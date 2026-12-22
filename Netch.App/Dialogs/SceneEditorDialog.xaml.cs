using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Netch.App.Helpers;
using Netch.App.ViewModels;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Services;
using Netch.Utils;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Dialogs;

public sealed partial class SceneEditorDialog : ContentDialog
{
    private Func<bool>? _acceptPage;
    private readonly SceneRouteEditorView _routes;
    private bool _advanced;
    private bool Picking => ViewModel.IsNew && !_advanced;

    public SceneEditorDialog(Scene? scene, bool changeNode = false)
    {
        ViewModel = new SceneEditorViewModel(scene);
        InitializeComponent();
        if (ViewModel.IsNew)
            InitializePickers();
        _routes = new SceneRouteEditorView(ViewModel, this);
        AutomationProperties.SetName(this, ViewModel.Title);
        var options = T("Hotkey and tray", "热键和托盘");
        AutomationProperties.SetName(SettingsButton, options);
        ToolTipService.SetToolTip(SettingsButton, options);
        SetButtonContent(PriorityButton, T("Priority", "优先级"), Icons.Sort);
        SetButtonContent(NewRouteButton, T("New route", "新建线路"), Icons.Add);
        UndoButton.Content = T("Undo", "撤销");
        Closing += (_, args) =>
        {
            if (args.Result == ContentDialogResult.None && (_acceptPage != null || _advanced) && ModeToOpen == null && !App.IsExiting)
            {
                args.Cancel = true;
                GoBack();
            }
        };
        Closed += (_, _) => ClearProbes();
        ShowHome();
        if (changeNode)
            Opened += (_, _) => EditRoute(ViewModel.Groups[0]);
    }

    public SceneEditorViewModel ViewModel { get; }
    public Mode? ModeToOpen { get; private set; }

    internal void ShowSaveError(string message)
    {
        SaveError.Message = message;
        SaveError.Visibility = Visibility.Visible;
        SaveError.IsOpen = true;
    }

    private void ClearError()
    {
        SaveError.IsOpen = false;
        SaveError.Visibility = Visibility.Collapsed;
    }

    // The dialog's primary button confirms a subpage locally. Only the home page saves the scene.
    internal bool AcceptSubpage()
    {
        if (_acceptPage == null)
            return false;
        ClearError();
        if (_acceptPage())
            ShowHome();
        return true;
    }

    private void Page(string title, UIElement content, Func<bool> accept, string? confirm = null)
    {
        ClearError();
        ClearProbes();
        _acceptPage = accept;
        DialogBody.Width = 422;
        PageTitle.Text = title;
        Home.Visibility = TestButton.Visibility = SettingsButton.Visibility = Visibility.Collapsed;
        Details.Children.Clear();
        Details.Children.Add(content);
        Details.Visibility = BackButton.Visibility = Visibility.Visible;
        PrimaryButtonText = confirm ?? i18N.Translate("Done");
        CloseButtonText = i18N.Translate("Cancel");
        IsPrimaryButtonEnabled = true;
        BackButton.Focus(FocusState.Programmatic);
    }

    private void ShowHome()
    {
        _acceptPage = null;
        ClearError();
        Details.Children.Clear();
        Details.Visibility = Visibility.Collapsed;
        BackButton.Visibility = _advanced ? Visibility.Visible : Visibility.Collapsed;
        Home.Visibility = SettingsButton.Visibility = Visibility.Visible;
        DialogBody.Width = Picking ? 602 : 422;
        PageTitle.Text = _advanced ? i18N.Translate("Routing and front proxy") : ViewModel.Title;
        PrimaryButtonText = i18N.Translate(ViewModel.IsNew ? "Create" : "Save");
        CloseButtonText = i18N.Translate(_advanced ? "Back" : "Cancel");
        Pickers.Visibility = Picking ? Visibility.Visible : Visibility.Collapsed;
        TestButton.Visibility = RouteHeader.Visibility = RouteEditorHost.Visibility = NewRouteRow.Visibility =
            Picking ? Visibility.Collapsed : Visibility.Visible;
        if (Picking)
        {
            UndoBar.Visibility = Visibility.Collapsed;
            RefreshPickers();
        }
        else
        {
            RoutingLink.Visibility = Visibility.Collapsed;
            RefreshRoutes();
        }
    }

    private void ApplyDraft(Scene draft, string feedback)
    {
        ClearProbes();
        ViewModel.Apply(draft);
        Feedback.Text = feedback;
    }

    private void Undo_Click(object sender, RoutedEventArgs args)
    {
        ClearProbes();
        ClearError();
        ViewModel.Undo();
        RefreshRoutes();
    }

    private void Advanced_Click(object sender, RoutedEventArgs args)
    {
        _advanced = true;
        ShowHome();
        BackButton.Focus(FocusState.Programmatic);
    }

    private void GoBack()
    {
        if (_acceptPage == null)
        {
            ClearProbes();
            _advanced = false;
        }
        ShowHome();
    }

    private void Back_Click(object sender, RoutedEventArgs args) => GoBack();
    private void NewRoute_Click(object sender, RoutedEventArgs args) => EditRoute(null);

    private void Options_Click(object sender, RoutedEventArgs args)
    {
        var draft = SceneEditorViewModel.Copy(ViewModel.Draft);
        var hotkey = Input(i18N.Translate("Global hotkey"));
        hotkey.IsReadOnly = true;
        hotkey.PlaceholderText = i18N.Translate("Press a key combination");
        hotkey.Text = FormatHotkey(draft.Hotkey ?? "");
        hotkey.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is VirtualKey.Tab or VirtualKey.Enter or VirtualKey.Escape)
                return;
            e.Handled = true;
            if (e.Key is VirtualKey.Back or VirtualKey.Delete)
                draft.Hotkey = null;
            else if (!Hotkey.IsModifier(e.Key))
            {
                var modifiers = HotkeyModifiers.None;
                if (IsDown(VirtualKey.Control)) modifiers |= HotkeyModifiers.Control;
                if (IsDown(VirtualKey.Shift)) modifiers |= HotkeyModifiers.Shift;
                if (e.KeyStatus.IsMenuKeyDown || IsDown(VirtualKey.Menu)) modifiers |= HotkeyModifiers.Alt;
                if (IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows)) modifiers |= HotkeyModifiers.Windows;
                if (modifiers != HotkeyModifiers.None)
                    draft.Hotkey = new Hotkey(modifiers, e.Key).ToString();
            }
            hotkey.Text = FormatHotkey(draft.Hotkey ?? "");
        };
        var label = i18N.Translate("Pin to the tray flyout");
        var pin = CompactToggle(new ToggleSwitch { IsOn = draft.PinnedToTray });
        AutomationProperties.SetName(pin, label);
        Page(T("Scene options", "场景选项"), Stack(hotkey, Split(Text(label), pin)), () =>
        {
            draft.PinnedToTray = pin.IsOn;
            ApplyDraft(draft, T("Scene options updated", "已更新场景选项"));
            return true;
        });
    }

    private void Priority_Click(object sender, RoutedEventArgs args)
    {
        var draft = SceneEditorViewModel.Copy(ViewModel.Draft);
        var order = draft.GetEffectiveModeIds().ToList();
        var list = new StackPanel { Spacing = 6 };
        void Draw()
        {
            list.Children.Clear();
            foreach (var id in order)
            {
                var index = order.IndexOf(id);
                var name = ViewModel.FindMode(id)?.Name ?? id;
                Button Move(int step, string icon, string title)
                {
                    var button = Ui.IconButton(icon, title + " " + name, () =>
                    {
                        (order[index], order[index + step]) = (order[index + step], order[index]);
                        Draw();
                    }, style: Resource<Style>("NetchInlineButton"));
                    button.IsEnabled = index + step >= 0 && index + step < order.Count;
                    return button;
                }
                var row = Card(Split(Text($"{index+1}.   {name}"), Row(
                    Move(-1, Icons.ArrowUp, T("Move up", "上移")), Move(1, Icons.ArrowDown, T("Move down", "下移")))), 0);
                row.MinHeight = 46;
                row.Padding = new Thickness(12, 0, 6, 0);
                list.Children.Add(row);
            }
        }
        Draw();
        Page(T("Mode priority", "模式优先级"), Stack(Caption(T("First applicable mode wins.", "按从上到下的顺序匹配，换线不影响优先级。")), list), () =>
        {
            draft.SetModeIds(order);
            ApplyDraft(draft, T("Priority updated", "已调整优先级"));
            return true;
        });
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (ActualTheme == ElementTheme.Dark && !new AccessibilitySettings().HighContrast &&
            GetTemplateChild("SmokeLayerBackground") is Rectangle smoke)
            smoke.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(128, 0, 0, 0));
        if (GetTemplateChild("ContentScrollViewer") is ScrollViewer { Content: Grid body })
            body.Padding = new Thickness(24, 23, 24, 21);
        if (GetTemplateChild("CommandSpace") is Grid footer)
            footer.Padding = new Thickness(24, 15, 24, 15);
        if (GetTemplateChild("PrimaryButton") is Button primary)
            primary.Height = 34;
    }

    private string FormatHotkey(string hotkey) => string.Join(" + ", hotkey.Split('+', StringSplitOptions.TrimEntries));

    private void Flyout_Opening(object sender, object e)
    {
        if (sender is Flyout { Content: FrameworkElement content })
            content.RequestedTheme = ActualTheme;
    }

    private void IconGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SceneIconOption option)
            ViewModel.Icon = option.Key;
        IconFlyout.Hide();
    }

    private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
}
