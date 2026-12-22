using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Netch.App.Helpers;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.ProcessMode;
using Netch.Services;
using Netch.Utils;

namespace Netch.App.ViewModels;

public sealed partial class SceneEditorViewModel : ObservableObject
{
    private readonly Dictionary<string, ModeOption> _modes;
    private readonly Dictionary<string, NodeOption> _nodes;
    private Scene? _undo;

    public SceneEditorViewModel(Scene? scene)
    {
        IsNew = scene == null;
        Title = i18N.Translate(scene == null ? "New scene" : "Edit scene");
        Draft = scene == null ? new Scene() : Copy(scene);
        SceneName = Draft.Name;
        Icon = SceneIcon.NormalizeKey(Draft.Icon);
        Modes = Global.Modes.Select(m => new ModeOption(m))
            .OrderBy(m => Format.ModeGroupOrder(m.GroupKey)).ThenBy(m => m.GroupName).ToList();
        Nodes = Global.Settings.Server.Select(n => new NodeOption(n)).ToList();
        _modes = new(StringComparer.OrdinalIgnoreCase);
        foreach (var option in Modes)
            _modes.TryAdd(option.Id, option);
        _nodes = new(StringComparer.Ordinal);
        foreach (var option in Nodes)
            _nodes.TryAdd(option.Server.Id, option);
        ProcessIds = Modes.Where(m => m.IsProcess).Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Refresh();
    }

    public string Title { get; }
    public bool IsNew { get; }
    public Scene Draft { get; private set; }
    public IReadOnlyList<ModeOption> Modes { get; }
    public IReadOnlyList<NodeOption> Nodes { get; }
    public IReadOnlyList<ModeOption> SelectedModes { get; private set; } = [];
    public IReadOnlySet<string> ProcessIds { get; }
    public IReadOnlyList<SceneRouteGroup> Groups { get; private set; } = [];
    public IReadOnlyList<SceneIconOption> Icons { get; } = SceneIcon.Presets
        .Select(p => new SceneIconOption(p.Key, p.Glyph, i18N.Translate(p.LabelKey))).ToArray();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IconGlyph))]
    public partial string Icon { get; set; }

    [ObservableProperty]
    public partial string SceneName { get; set; }

    public string IconGlyph => SceneIcon.ToGlyph(Icon);
    public bool CanSave { get; private set; }
    public bool CanUndo => _undo != null;
    public string Warning { get; private set; } = "";
    public string NamePlaceholder => SelectedModes.Count switch
    {
        0 => i18N.Translate(IsNew ? "Scene name (optional)" : "Name"),
        1 => SelectedModes[0].Name,
        2 => $"{SelectedModes[0].Name} + {SelectedModes[1].Name}",
        _ => $"{SelectedModes[0].Name} + {SelectedModes[1].Name} +{SelectedModes.Count - 2}"
    };

    public NodeOption? FindNode(string? id) => string.IsNullOrEmpty(id) ? null : _nodes.GetValueOrDefault(id);
    public ModeOption? FindMode(string id) => _modes.GetValueOrDefault(id);

    public static Scene Copy(Scene scene)
    {
        var draft = new Scene { Id = scene.Id };
        draft.ApplyEdits(scene);
        return draft;
    }

    public void Apply(Scene edited)
    {
        _undo = Draft;
        Draft = edited;
        Refresh();
    }

    // A direct selection supersedes any previous undo from the advanced editor.
    public void SetSelection(IReadOnlyList<ModeOption> modes, NodeOption? node)
    {
        _undo = null;
        Draft.SetModeIds(modes.Select(m => m.Id));
        foreach (var removed in SelectedModes.Except(modes))
            Draft.ModeRoutes.Remove(removed.Id);
        Draft.ServerId = node?.Server.Id ?? "";
        Refresh();
    }

    public void Undo()
    {
        if (_undo == null) return;
        Draft = _undo;
        _undo = null;
        Refresh();
    }

    private void Refresh()
    {
        var ids = Draft.GetEffectiveModeIds();
        SelectedModes = ids.Select(FindMode).OfType<ModeOption>().ToArray();
        Groups = SceneRouteGroups.Build(Draft, ProcessIds);
        OnPropertyChanged(nameof(NamePlaceholder));
        var modes = SelectedModes.Select(m => m.Mode).ToArray();
        CanSave = false;
        Warning = "";
        if (ids.Count != modes.Length)
            Warning = Ui.T("Remove missing modes before saving.", "请先移除已失效的模式。");
        else if (Draft.GetReferencedServerIds(Groups.Select(g => g.Binding)).Any(id => FindNode(id) == null))
            Warning = Ui.T("Choose a replacement for the missing node.", "线路中有已失效的节点，请重新选择。");
        else if (modes.Length == 0)
            return;
        else if (ModeComposer.ValidateSelection(modes, out var error))
        {
            CanSave = FindNode(Draft.ServerId) != null;
            Warning = string.Join(Environment.NewLine, ModeComposer.Compose(modes, Draft.HasSceneRoutes || Groups.Count > 1).Warnings);
        }
        else
            Warning = error ?? "";
    }

    public Action<Scene> CaptureEdits()
    {
        var snapshot = Copy(Draft);
        snapshot.Icon = SceneIcon.NormalizeKey(Icon);
        snapshot.Name = string.IsNullOrWhiteSpace(SceneName) ? NamePlaceholder : SceneName.Trim();
        return scene => scene.ApplyEdits(snapshot);
    }

    public IReadOnlyList<NodeOptionGroup> GetGroupedNodes(string? query = null)
    {
        var filter = query?.Trim() ?? string.Empty;
        var filtered = Nodes.Where(n => n.Matches(filter)).ToArray();
        if (filtered.Length == 0)
            return [];

        var groups = new List<NodeOptionGroup>();
        var subGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bySubscription = filtered.Where(n => n.IsSubscription)
            .ToLookup(n => n.GroupKey, StringComparer.OrdinalIgnoreCase);
        foreach (var sub in Global.Settings.Subscription)
        {
            var remark = NodeGroupHelper.NormalizeGroup(sub.Remark);
            if (NodeGroupHelper.IsManualGroup(remark) || !subGroups.Add(remark))
                continue;

            if (bySubscription.Contains(remark))
                groups.Add(new NodeOptionGroup(remark, remark, bySubscription[remark]));
        }

        foreach (var imported in filtered
                     .Where(n => !NodeGroupHelper.IsManualGroup(n.GroupKey) && (!n.IsSubscription || !subGroups.Contains(n.GroupKey)))
                     .GroupBy(n => n.GroupKey, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            groups.Add(new NodeOptionGroup(imported.Key, imported.Key, imported));
        }

        var manual = filtered.Where(n => NodeGroupHelper.IsManualGroup(n.GroupKey)).ToArray();
        if (manual.Length > 0)
            groups.Add(new NodeOptionGroup(Constants.DefaultGroup, Ui.T("Added manually", "手动添加"), manual));

        return groups;
    }
}

public sealed class NodeOptionGroup : List<NodeOption>
{
    public NodeOptionGroup(string key, string name, IEnumerable<NodeOption> items) : base(items)
    {
        Key = key;
        Name = name;
    }

    public string Key { get; }
    public string Name { get; }
    public string CountText => Count.ToString();
    public override string ToString() => $"{Name} ({Count})";
}

public sealed class ModeOption
{
    public ModeOption(Mode mode)
    {
        Mode = mode;
        GroupKey = ModeService.Instance.GetGroup(mode);
        GroupName = Format.ModeGroupName(GroupKey);
        Name = mode.i18NRemark;
        TypeName = Format.ModeTypeName(mode.Type);
        var rules = mode switch
        {
            Redirector process => string.Join(' ', process.Handle.Concat(process.Bypass)),
            Models.Modes.WebProxyMode.WebProxyMode web => $"{web.Strategy} {web.PacPreset} {string.Join(' ', web.Handle.Concat(web.Bypass))}",
            _ => string.Empty
        };
        SearchIndex = $"{Name} {GroupName} {GroupKey} {TypeName} {rules}";
    }

    public Mode Mode { get; }
    public string Id => SceneService.GetModeId(Mode);

    public string GroupKey { get; }

    public string GroupName { get; }

    public string Name { get; }

    public string TypeName { get; }

    private string SearchIndex { get; }

    public bool IsProcess => Mode.Type == ModeType.ProcessMode;

    public bool IsWebProxy => Mode.Type == ModeType.WebProxyMode;

    public bool IsTun => Mode.Type == ModeType.TunMode;

    public bool IsShare => Mode.Type == ModeType.ShareMode;

    public string Glyph => IsProcess ? Icons.Game : IsShare ? Icons.Share : IsTun ? Icons.NetworkPort : Icons.Globe;

    public string FullTooltip => $"{GroupName} · {Name}";

    public bool Matches(string query) =>
        string.IsNullOrEmpty(query) || SearchIndex.Contains(query, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"{Format.ModeTypeLongName(Mode.Type)} · {Name}";
}

public sealed class NodeOption
{
    public NodeOption(Server server)
    {
        Server = server;
        Name = Format.NodeName(server);
        Protocol = ServerHelper.GetDisplayName(server.ConfigType);
        IsSubscription = server.IsSub && !NodeGroupHelper.IsManualGroup(server.Group);
        GroupKey = NodeGroupHelper.NormalizeGroup(server.Group);
        GroupName = NodeGroupHelper.IsManualGroup(GroupKey)
            ? Ui.T("Added manually", "手动添加")
            : GroupKey;
        Label = $"{Name} · {Protocol} · {GroupName}";
        SearchIndex = $"{Name} {server.Address} {Protocol} {GroupName}";
    }

    public Server Server { get; }

    public bool IsSubscription { get; }

    public string Name { get; }

    public string Protocol { get; }

    public string GroupKey { get; }

    public string GroupName { get; }

    public string Label { get; }

    public string DelayText => Format.Delay(Server.Delay);

    public string PendingDelayText => Server.Delay == DelayStatus.Testing ? "…" : "—";

    private string SearchIndex { get; }

    public Visibility FastDelay => Server.Delay is >= 0 and < 200 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SlowDelay => Server.Delay >= 200 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility Timeout => DelayStatus.IsFailure(Server.Delay) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PendingDelay => Server.Delay is DelayStatus.Untested or DelayStatus.Testing ? Visibility.Visible : Visibility.Collapsed;

    public bool Matches(string query) =>
        string.IsNullOrEmpty(query) || SearchIndex.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>Used by the combo box text search.</summary>
    public override string ToString() => Name;
}

public sealed record SceneIconOption(string Key, string Glyph, string Label);
