using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Netch.Models;
using Netch.Utils;
using static Netch.App.Helpers.Ui;

namespace Netch.App.Dialogs;

internal sealed class SubscriptionUserAgentPicker
{
    private readonly ComboBox _choice = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _preview = Caption("");
    private readonly TextBox _custom = Input(T("Custom User-Agent", "自定义 User-Agent"));
    private readonly TextBox? _favoriteName;
    private readonly List<NamedUserAgent> _options = [];
    private readonly bool _global;

    public FrameworkElement View { get; }

    public SubscriptionUserAgentPicker(string? value, bool global = false, bool compact = false)
    {
        _global = global;
        var label = global ? T("Default User-Agent", "默认 User-Agent") : "User-Agent";
        _choice.Header = label;
        AutomationProperties.SetName(_choice, label);
        _custom.PlaceholderText = "MyClient/1.0";
        _preview.TextWrapping = TextWrapping.Wrap;
        _preview.IsTextSelectionEnabled = true;
        if (compact)
        {
            View = TwoColumns(_choice, _custom, new GridLength(1, GridUnitType.Star));
        }
        else
        {
            var panel = Stack(_choice, _preview, _custom);
            if (!global)
            {
                _favoriteName = Input(T("Favorite name (leave blank for this subscription only)", "常用名称（留空仅用于本条订阅）"));
                panel.Children.Add(_favoriteName);
            }
            View = panel;
        }
        _choice.SelectionChanged += (_, _) => UpdateFields();
        SetOptions(Global.Settings.CustomSubscriptionUserAgents);
        Select(value);
    }

    private NamedUserAgent? Selected => _options.ElementAtOrDefault(_choice.SelectedIndex);

    public static SubscriptionUserAgentPicker ForWizard(SubscriptionUserAgentPicker? previous)
    {
        var picker = new SubscriptionUserAgentPicker(previous?.Value, compact: true);
        if (previous != null && previous.Selected == null)
        {
            picker._choice.SelectedIndex = picker._options.Count;
            picker._custom.Text = previous._custom.Text;
        }
        return picker;
    }

    public void SetEnabled(bool enabled) => _choice.IsEnabled = _custom.IsEnabled = enabled;

    public string Value => Selected?.Value ?? _custom.Text.Trim();

    public NamedUserAgent? NewFavorite => Selected == null && !string.IsNullOrWhiteSpace(_favoriteName?.Text)
        ? new(_favoriteName.Text.Trim(), Value) : null;

    public static string DefaultName()
    {
        var settings = Global.Settings;
        var value = SubscriptionUserAgents.Resolve(null, settings.SubscriptionUserAgent);
        return SubscriptionUserAgents.Presets.Concat(settings.CustomSubscriptionUserAgents)
            .FirstOrDefault(item => item.Value == value)?.Name ?? T("Custom", "自定义");
    }

    public void RefreshFavorites(IEnumerable<NamedUserAgent> favorites)
    {
        var selected = Selected;
        SetOptions(favorites);
        if (selected == null)
            _choice.SelectedIndex = _options.Count;
        else
            Select(selected.Value);
    }

    private void SetOptions(IEnumerable<NamedUserAgent> favorites)
    {
        _options.Clear();
        if (!_global)
            _options.Add(new(TF("Follow global ({0})", "跟随全局（当前：{0}）", DefaultName()), ""));
        _options.AddRange(SubscriptionUserAgents.Presets);
        _options.AddRange(favorites);
        _choice.ItemsSource = _options.Select(item => item.Name).Append(T("Custom", "自定义")).ToArray();
    }

    public void Select(string? value)
    {
        var index = string.IsNullOrWhiteSpace(value) ? 0 : _options.FindIndex(item => item.Value == value);
        _custom.Text = index < 0 ? value ?? "" : "";
        _choice.SelectedIndex = index < 0 ? _options.Count : index;
        UpdateFields();
    }

    private void UpdateFields()
    {
        var custom = Selected == null;
        if (View is Grid)
            Grid.SetColumnSpan(_choice, custom ? 1 : 2);
        _custom.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (_favoriteName != null)
            _favoriteName.Visibility = _custom.Visibility;
        _preview.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        _preview.Text = custom ? "" : SubscriptionUserAgents.Resolve(Value, Global.Settings.SubscriptionUserAgent);
    }

    public string? Validate()
    {
        if (Selected?.Value == "")
            return null;
        if (!SubscriptionUserAgents.IsValid(Value))
            return InvalidUserAgent;
        return NewFavorite is { } entry ? ValidateFavorite(entry, Global.Settings.CustomSubscriptionUserAgents) : null;
    }

    private static string InvalidUserAgent => T("Enter a valid single-line User-Agent, such as MyClient/1.0.",
        "请输入有效的单行 User-Agent，例如 MyClient/1.0。");

    public static string? ValidateFavorite(NamedUserAgent entry, IEnumerable<NamedUserAgent> others)
    {
        if (!SubscriptionUserAgents.IsValid(entry.Value))
            return InvalidUserAgent;
        var entries = SubscriptionUserAgents.Presets.Concat(others);
        if (entry.Name.Length == 0 || entry.Name.Equals(T("Custom", "自定义"), StringComparison.OrdinalIgnoreCase) ||
            entries.Any(item => item.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)))
            return T("Enter a unique name.", "请输入不重复的名称。");
        if (entries.Any(item => item.Value == entry.Value))
            return T("This User-Agent is already in the list.", "此 User-Agent 已在列表中。");
        return null;
    }
}
